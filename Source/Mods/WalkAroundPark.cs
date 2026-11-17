using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Walk Around Park by Sugarcube</summary>
/// <remarks>
/// Fixes for wall-clock driven caches feeding simulation, and for the two park zone
/// gizmo buttons that mutated saved state without syncing.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3775681844"/>
[MpCompatFor("sugarcube.walkaroundpark")]
public class WalkAroundPark
{
    #region Fields

    private static Type parkManagerType;
    private static FastInvokeHandler parkByIdMethod;
    private static FieldInfo hazardousWeatherCommandField;
    private static Command_Action placeholderHazardousWeatherCommand;

    #endregion

    #region Main patch

    public WalkAroundPark(ModContentPack mod) => LongEventHandler.ExecuteWhenFinished(LatePatch);

    private static void LatePatch()
    {
        MpCompatPatchLoader.LoadPatch<WalkAroundPark>();

        var parkType = AccessTools.TypeByName("WalkAroundPark.Park");
        parkManagerType = AccessTools.TypeByName("WalkAroundPark.ParkManager");

        if (parkType == null || parkManagerType == null)
        {
            Log.Warning("MPCompat :: Could not find WalkAroundPark.Park or WalkAroundPark.ParkManager, skipping the park zone patches.");
            return;
        }

        var parkById = AccessTools.DeclaredMethod(parkManagerType, "ParkById", new[] { typeof(int) });
        if (parkById == null)
        {
            Log.Warning("MPCompat :: Could not find WalkAroundPark.ParkManager:ParkById, skipping the park zone patches.");
            return;
        }

        parkByIdMethod = MethodInvoker.GetHandler(parkById);

        // Park zone gizmos. GetGizmos is an iterator, and all three of its buttons are
        // closures on a single display class, so the ordinals are stable within one build
        // but not across rebuilds - the mapping as of mod version 1.7.2 is:
        //   0 - "Allow hazardous weather visits" toggle. Flips Park:allowHazardousWeatherVisits,
        //       which is saved in Park:ExposeData and read back during simulation through
        //       Park:WeatherVisitsAllowedNow, so it decides whether pawns keep visiting.
        //   1 - "Rename park". Only opens Dialog_RenamePark; the rename itself lands on
        //       Zone:RenamableLabel, which MP already syncs for every IRenameable, so this
        //       one must NOT be synced or the dialog would open on every client.
        //   2 - "Delete park". Park overrides Zone:Delete and does not call the base method,
        //       so MP's sync on Zone:Delete never runs for a park - the override routes
        //       straight to ParkManager:RemovePark instead. Park:GetGizmos also never yields
        //       base.GetGizmos(), so vanilla's synced delete command is never offered either.
        //       Syncing this lambda covers it; Park:Delete itself has no other caller.
        // Only "<>4__this" is synced: the display class also captures the Command_Action for
        // the weather toggle, which has no serializer. See FillInPlaceholderGizmoReference for
        // how the reconstructed closure survives that field being left null.
        MpCompat.RegisterLambdaDelegate(parkType, "GetGizmos", new[] { "<>4__this" }, 0, 2);
    }

    #endregion

    #region Deterministic caches

    // Park quality, park attendance notes and the per-park recreation building list are all
    // cached behind a pair of conditions: a game tick interval (deterministic) and a real time
    // interval (not). Two clients on the same tick refresh at different wall-clock moments, so
    // one can be holding a stale ParkEvaluation while the other has just recomputed one.
    //
    // That evaluation is not cosmetic: ParkEvaluation:Quality feeds RecreationGainFactor, which
    // JobDriver_VisitPark applies to joy gain every tick and accumulates into the visit memory,
    // and ParkEvaluation:IsOperational gates JoyGiver_VisitPark and ParkRouteFinder. A park that
    // is operational on one client and not on another sends its colonists somewhere else.
    //
    // Returning a constant instead of the real time neutralises the wall-clock half of every one
    // of those conditions while leaving the tick half untouched: the caches keep refreshing on
    // the tick interval (and on the explicit invalidations, which set the stored timestamp to a
    // large negative value), just at the same moment on every client.
    private static float ConstantRealTime() => 0f;

    [MpCompatTranspiler("WalkAroundPark.Park", "Evaluation")]
    [MpCompatTranspiler("WalkAroundPark.Park", "RefreshAttendanceCache")]
    [MpCompatTranspiler("WalkAroundPark.ParkEvaluator", "Evaluate")]
    [MpCompatTranspiler("WalkAroundPark.ParkActivityFinder", "RecreationBuildingsIn")]
    private static IEnumerable<CodeInstruction> ReplaceRealTimeWithConstant(IEnumerable<CodeInstruction> instr, MethodBase original)
        => instr.ReplaceMethod(
            AccessTools.PropertyGetter(typeof(Time), nameof(Time.realtimeSinceStartup)),
            AccessTools.DeclaredMethod(typeof(WalkAroundPark), nameof(ConstantRealTime)),
            original,
            expectedReplacements: 1);

    // The tick half of Park:Evaluation's condition is still refreshed by whoever asks first,
    // and the interface asks too: the park's inspect string, Alert_ParkNotOperational and the
    // gizmo label call Evaluation() every few frames. A peer looking at the park recomputes the
    // evaluation (and may set the saved wasOperational flag) at an interface frame, the other
    // peer at its next simulation call, so the two hold evaluations taken at different ticks -
    // Quality then scales joy gain differently. In MP the interface only reads: the cached
    // evaluation if there is one, otherwise a throwaway evaluation kept in an interface-only
    // table (refreshed every 500 ticks) that the simulation never sees.
    private static FastInvokeHandler evaluateMethod;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, InterfaceEvaluation> interfaceEvaluations = new();

    private class InterfaceEvaluation
    {
        public int tick;
        public object evaluation;
    }

    [MpCompatPrefix("WalkAroundPark.Park", "Evaluation")]
    private static bool InterfaceReadsCachedEvaluation(object __instance, bool force, object ___cachedEvaluation, ref object __result)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface || force)
            return true;

        if (___cachedEvaluation != null)
        {
            __result = ___cachedEvaluation;
            return false;
        }

        evaluateMethod ??= MethodInvoker.GetHandler(AccessTools.DeclaredMethod("WalkAroundPark.ParkEvaluator:Evaluate"));
        var tick = Find.TickManager?.TicksGame ?? 0;
        var entry = interfaceEvaluations.GetValue(__instance, _ => new InterfaceEvaluation { tick = int.MinValue });
        if (entry.evaluation == null || tick > entry.tick + 500 || tick < entry.tick)
        {
            entry.evaluation = evaluateMethod(null, __instance, null);
            entry.tick = tick;
        }

        __result = entry.evaluation;
        return false;
    }

    #endregion

    #region Gizmo closure repair

    // The display class behind Park:GetGizmos holds two fields: the park itself ("<>4__this")
    // and the Command_Action for the hazardous weather toggle, which the toggle body writes an
    // icon to. Only the park is synced, so when the closure is reconstructed to replay the
    // toggle the command field is null and the icon write would throw. Handing it a throwaway
    // command keeps the body running; the real gizmo's icon is recomputed from the flag every
    // time GetGizmos is enumerated anyway, so nothing visible is lost.
    [MpCompatPrefix("WalkAroundPark.Park", "GetGizmos", 0)]
    private static void FillInPlaceholderGizmoReference(object __instance)
    {
        hazardousWeatherCommandField ??= AccessTools.DeclaredField(__instance.GetType(), "hazardousWeatherCommand");
        if (hazardousWeatherCommandField == null)
            return;

        if (hazardousWeatherCommandField.GetValue(__instance) == null)
            hazardousWeatherCommandField.SetValue(__instance, placeholderHazardousWeatherCommand ??= new Command_Action());
    }

    #endregion

    #region Sync workers

    // Park extends Zone, but the mod keeps its parks in its own ParkManager map component
    // rather than handing them to the map's ZoneManager, so MP's Zone sync worker - which
    // resolves an incoming zone out of ZoneManager:AllZones - cannot find one. Resolving
    // through ParkManager:ParkById instead works regardless of whether a park ever ends up
    // registered with the ZoneManager.
    //
    // Note this only covers references MP serializes with the declared type Park, which is
    // what the gizmo closure's "<>4__this" field is. It does not help the designators:
    // Designator_CreateOrExpandPark and Designator_RemoveParkCells derive from Designator_Zone,
    // and MP's generic designator handling transports the selected zone as a Zone, so the park
    // the player had selected arrives as null on the other clients. The visible effect is that
    // expanding an existing park by dragging over it creates a second park elsewhere instead.
    // Fixing that needs the parks registered with the ZoneManager, which is a change for the
    // mod rather than something that can be bolted on from here.
    [MpCompatSyncWorker("WalkAroundPark.Park", isImplicit = true)]
    private static void SyncPark(SyncWorker sync, ref Zone park)
    {
        if (sync.isWriting)
        {
            sync.Write(park?.Map);
            sync.Write(park?.ID ?? -1);
        }
        else
        {
            var map = sync.Read<Map>();
            var id = sync.Read<int>();

            if (map == null || id < 0 || parkByIdMethod == null)
                return;

            for (var i = 0; i < map.components.Count; i++)
            {
                if (!parkManagerType.IsInstanceOfType(map.components[i]))
                    continue;

                park = parkByIdMethod(map.components[i], id) as Zone;
                return;
            }
        }
    }

    #endregion

    #region Not patched

    // Left deliberately unpatched: the mod's settings are read all over the simulation rather
    // than only in its settings window - WalkAroundParkSettings:minimumLandCells and
    // vegetationRequirementFactor decide in ParkEvaluator whether a park is operational at all,
    // qualityAffectsRecreation and visitThoughtFactor scale joy gain and the mood power of the
    // visit memories, parkVisitFrequency scales the joy giver's priority, segmentLengthFactor
    // and dateActivityCount feed the Rand ranges JobDriver_VisitPark rolls its activity
    // durations from, and coupleWalks, socialEncounters, petAnimals, parkPicnics,
    // picnicHungerThreshold, admireArtwork, memorialGarden, useRecreationBuildings and
    // ignoreUnsafeTemperatures each gate a branch that runs during a tick.
    //
    // Mod settings are per client and there is no single entry point to sync here, so until the
    // mod reads them through shared state every player in a session has to be on identical
    // Walk Around Park settings.

    #endregion
}
