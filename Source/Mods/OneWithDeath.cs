using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    // One with Death (6224y.onewithdeath)
    //
    // Root cause: Building_ObeliskEntrance.GetGizmos() (in
    // OneWithDeath/Building_ObeliskEntrance.cs - the mod ships no
    // source, this is a decompile) adds a "Collapse Link" Command_Action whose action opens a
    // vanilla Dialog_MessageBox.CreateConfirmation with its confirm callback bound directly to the
    // real instance method BeginCollapsing (not a lambda). BeginCollapsing sets `isCollapsing =
    // true` and starts a real-time countdown (reads Find.TickManager.TicksGame, schedules the
    // actual pocket-dimension collapse) - Scribe-relevant simulation state - with no
    // MP.RegisterSyncMethod* anywhere, so clicking through the confirmation only starts the
    // countdown on the clicking client.
    //
    // This is one confirmed instance out of a much larger surface (Building_ControlServitor,
    // Command_BookOfTheDead's Dialog_BookOfTheDead and its many sub-dialogs, Hediff_PawnSoul,
    // Hediff_NecroticLink, Comp_Undead, PawnComp_Necromancer, etc. all add gizmos/dialog buttons
    // too) - this mod is a strong candidate for a deeper follow-up pass, not fully audited here.
    //
    // Ownerless Building_DimensionalCore: the core is meant to be created only by the summon
    // ability, which sets ownerSoulID. One spawned any other way (dev spawn, a generated map, a
    // save with such a core) keeps ownerSoulID null, and TryAutoLink (called from SpawnSetup,
    // also on load), EnsureDimensionOpen (called from GetOtherMap, which other mods call on every
    // MapPortal) and GetGizmos all key WorldComponent_CustomDimensions' dictionaries by it -
    // ArgumentNullException on spawn, on load and on every selection. An ownerless core has no
    // dimension to link, open or manage, so those three are skipped for it.
    //
    // Collapse effects drawn from the shared Rand only on the client viewing the map: during a
    // collapse, Building_ObeliskEntrance.Tick rolls `Find.CurrentMap == Map &&
    // Rand.MTBEventOccurs(2, 60, 1)` for a camera shake, and PocketDimensionMapComponent's
    // MapComponentTick returns early unless `Find.CurrentMap == map`, then rolls MTB events and
    // TriggerCollapseFX (IntRange.RandomInRange, CellFinderLoose random cells). Only the client
    // looking at the map consumes those draws, so the shared stream drifts. The map component's
    // tick does nothing but these effects past that gate, so the whole method is wrapped in
    // push/pop. The obelisk's Tick also runs Collapse() and the effecters later in the same call,
    // so only the MTB roll itself is isolated there (a push/pop around the whole Tick would let
    // the viewing client's extra draw shift Collapse()'s draws within it).
    [MpCompatFor("6224y.onewithdeath")]
    public class OneWithDeath
    {
        private static AccessTools.FieldRef<object, string> ownerSoulIdField;
        private static Func<MapPortal, IEnumerable<Gizmo>> mapPortalGetGizmos;

        public OneWithDeath(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("OneWithDeath.Building_ObeliskEntrance");
            if (type == null)
            {
                Log.Warning("MPCompat :: OneWithDeath - could not find type OneWithDeath.Building_ObeliskEntrance, skipping");
            }
            else
            {
                MP.RegisterSyncMethod(AccessTools.Method(type, "BeginCollapsing"));
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, nameof(Thing.Tick)),
                    transpiler: new HarmonyMethod(typeof(OneWithDeath), nameof(IsolateShakeRoll)));
            }

            PatchingUtilities.PatchPushPopRand("OneWithDeath.PocketDimensionMapComponent:MapComponentTick");

            PatchOwnerlessDimensionalCore();
        }

        private static void PatchOwnerlessDimensionalCore()
        {
            var type = AccessTools.TypeByName("OneWithDeath.Building_DimensionalCore");
            if (type == null)
            {
                Log.Warning("MPCompat :: OneWithDeath - could not find type OneWithDeath.Building_DimensionalCore, skipping");
                return;
            }

            ownerSoulIdField = AccessTools.FieldRefAccess<string>(type, "ownerSoulID");
            // delegateArgs is required: without it Harmony takes the open-instance stub's parameter
            // types from Func<,>'s generic arguments, return type included, and the 2-parameter
            // stub cannot bind to the 1-parameter delegate ("method arguments are incompatible").
            mapPortalGetGizmos = AccessTools.MethodDelegate<Func<MapPortal, IEnumerable<Gizmo>>>(
                AccessTools.Method(typeof(MapPortal), nameof(MapPortal.GetGizmos)), virtualCall: false,
                delegateArgs: [typeof(MapPortal)]);

            var skipIfOwnerless = new HarmonyMethod(typeof(OneWithDeath), nameof(SkipIfOwnerless));
            MpCompat.harmony.Patch(AccessTools.Method(type, "TryAutoLink"), prefix: skipIfOwnerless);
            MpCompat.harmony.Patch(AccessTools.Method(type, "EnsureDimensionOpen"), prefix: skipIfOwnerless);
            MpCompat.harmony.Patch(AccessTools.Method(type, nameof(Thing.GetGizmos)),
                prefix: new HarmonyMethod(typeof(OneWithDeath), nameof(BaseGizmosIfOwnerless)));
        }

        private static readonly MethodInfo MtbEventOccurs = AccessTools.DeclaredMethod(typeof(Rand), nameof(Rand.MTBEventOccurs), [typeof(float), typeof(float), typeof(float)]);

        private static IEnumerable<CodeInstruction> IsolateShakeRoll(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            var replaced = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(MtbEventOccurs))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = AccessTools.DeclaredMethod(typeof(OneWithDeath), nameof(MtbEventOccursIsolated));
                    replaced++;
                }

                yield return ci;
            }

            if (replaced != 1)
                Log.Warning($"MPCompat :: OneWithDeath - expected 1 Rand.MTBEventOccurs call in {original.FullDescription()}, replaced {replaced}");
        }

        private static bool MtbEventOccursIsolated(float mtb, float mtbUnit, float checkDuration)
        {
            Rand.PushState();
            try
            {
                return Rand.MTBEventOccurs(mtb, mtbUnit, checkDuration);
            }
            finally
            {
                Rand.PopState();
            }
        }

        private static bool SkipIfOwnerless(object __instance)
            => ownerSoulIdField(__instance) != null;

        private static bool BaseGizmosIfOwnerless(MapPortal __instance, ref IEnumerable<Gizmo> __result)
        {
            if (ownerSoulIdField(__instance) != null)
                return true;

            __result = mapPortalGetGizmos(__instance);
            return false;
        }
    }
}
