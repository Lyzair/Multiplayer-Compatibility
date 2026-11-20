using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    // Keyz Allow Utilities (keyz182.KeyzAllowUtilities)
    // <see href="https://github.com/keyz182/KeyzAllowUtils"/>
    //
    // This mod ships its own native MP-compat companion assembly
    // (1.6/Source/KeyzAllowUtilities.Multiplayer, loaded only when RimWorld Multiplayer is
    // active) that already registers HaulUrgentlyActions.DesignateHaulUrgently/
    // CancelHaulUrgently/DesignateHaulUrgentlyBulk and un-syncs Select Similar. But three other
    // Command_Action gizmos added by the same Harmony postfix
    // (Thing_Patches.GetGizmos_Patch, in 1.6/Source/
    // KeyzAllowUtilities/HarmonyPatches/Thing_Patches.cs) mutate Scribe-saved world state
    // directly from inline action lambdas with no equivalent sync registration anywhere in that
    // native companion:
    //
    //  - "Do Not Haul" toggle-on (no des yet) - lambda ordinal 4 - removes any Haul Urgently
    //    designation and adds a KAU_NoHaulDesignation directly via DesignationManager, then
    //    cancels any in-flight haul jobs targeting the thing.
    //  - "Do Not Haul" toggle-off (des present) - lambda ordinal 5 - removes the
    //    KAU_NoHaulDesignation directly via DesignationManager.
    //  - "Claim all doors" - lambda ordinal 6 - loops every unclaimed Building_Door on the map
    //    and calls SetFaction(Faction.OfPlayer) on each, a Scribe-saved field mutation.
    //
    // All three lambdas are compiler-generated instance methods on Thing_Patches's
    // <>c__DisplayClass28_0/_1 (they close over __instance/currentMap/des, captured from the
    // static postfix's parameters and locals - not just `this`, since the enclosing method is
    // static), so each needs RegisterLambdaDelegate rather than RegisterLambdaMethod. Ordinals
    // confirmed via ilspycmd -il against the built 1.6/Assemblies/
    // KeyzAllowUtilities.dll: GetGizmos_Patch's 7 action lambdas are
    // <GetGizmos_Patch>b__0..b__6 in declaration order (multi-select, select-rotting,
    // haul-urgently-on, haul-urgently-off, no-haul-on, no-haul-off, claim-all-doors); the
    // haul-urgently pair (ordinals 2/3) is already covered by the native companion's direct
    // registration of the HaulUrgentlyActions methods they call into, and select/select-rotting
    // (ordinals 0/1) only ever change local selection state, not Scribe-saved data - so only
    // ordinals 4/5/6 need registering here.
    [MpCompatFor("keyz182.KeyzAllowUtilities")]
    public class KeyzAllowUtilities
    {
        public KeyzAllowUtilities(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("KeyzAllowUtilities.HarmonyPatches.Thing_Patches");
            if (type == null)
            {
                Log.Warning("MPCompat :: KeyzAllowUtilities - could not find type KeyzAllowUtilities.HarmonyPatches.Thing_Patches, skipping");
                return;
            }

            // 4 = "Do Not Haul" toggle-on, 5 = toggle-off, 6 = "Claim all doors".
            MpCompat.RegisterLambdaDelegate(type, "GetGizmos_Patch", 4, 5, 6);

            // Finish Off (Designator_FinishOff.DesignateThing) picks the plain or the "strip" designation from
            // Event.current.shift. Multiplayer runs the designator as a command on every peer from the tick, outside any
            // GUI event, where Event.current is null (or a stale last-GUI-event): the choice was lost or per peer
            //. The clicking peer's shift state now travels in the designator's sync
            // worker and DesignateThing reads that value while a synced command runs.
            finishOffType = AccessTools.TypeByName("KeyzAllowUtilities.Designator_FinishOff");
            var finishOffThing = finishOffType == null ? null : AccessTools.DeclaredMethod(finishOffType, "DesignateThing");
            if (finishOffThing == null)
                Log.Warning("MPCompat :: KeyzAllowUtilities - could not find Designator_FinishOff.DesignateThing, the shift (strip) choice stays per peer");
            else
            {
                MP.RegisterSyncWorker<Designator>(SyncFinishOffDesignator, finishOffType, shouldConstruct: true);
                MpCompat.harmony.Patch(finishOffThing, prefix: new HarmonyMethod(typeof(KeyzAllowUtilities), nameof(PreFinishOffDesignateThing)));
            }

            // The plant harvest/cut gizmos end in Plant_Patches.ApplyPlantDesignation, which calls
            // RemoveAllDesignationsOn before AddDesignation. MP syncs AddDesignation per call but not
            // RemoveAllDesignationsOn, so a plant that carried another designation kept it on every
            // other client. The plant set (on screen, selection) is the clicking client's, so the
            // predicate is applied there and the resulting list is applied on every client.
            var plantPatches = AccessTools.TypeByName("KeyzAllowUtilities.HarmonyPatches.Plant_Patches");
            var apply = plantPatches == null ? null : AccessTools.DeclaredMethod(plantPatches, "ApplyPlantDesignation");
            if (apply == null)
            {
                Log.Warning("MPCompat :: KeyzAllowUtilities - could not find Plant_Patches.ApplyPlantDesignation, harvest/cut gizmos may leave other designations on other clients");
                return;
            }

            MP.RegisterSyncMethod(typeof(KeyzAllowUtilities), nameof(SyncedApplyPlantDesignation));
            MpCompat.harmony.Patch(apply, prefix: new HarmonyMethod(typeof(KeyzAllowUtilities), nameof(PreApplyPlantDesignation)));
        }

        private static Type finishOffType;
        private static bool commandShift;

        private static void SyncFinishOffDesignator(SyncWorker sync, ref Designator designator)
        {
            if (sync.isWriting)
                sync.Write(Event.current != null && Event.current.shift);
            else
                commandShift = sync.Read<bool>();
        }

        // Same body as the mod's DesignateThing, with the shift state of the peer that issued the command.
        private static bool PreFinishOffDesignateThing(Designator __instance, Thing t)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand)
                return true;

            var def = DefDatabase<DesignationDef>.GetNamedSilentFail(commandShift ? "KAU_StripFinishOffDesignation" : "KAU_FinishOffDesignation");
            if (def == null)
                return true;

            var manager = __instance.Map.designationManager;
            if (manager.DesignationOn(t, def) == null)
                manager.AddDesignation(new Designation((LocalTargetInfo)t, def));
            t.SetForbidden(false, false);
            return false;
        }

        private static bool PreApplyPlantDesignation(IEnumerable<Plant> plants, Func<Plant, bool> predicate, DesignationDef designation, ref int __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            var targets = plants.Where(p => predicate(p) && p.Map.designationManager.DesignationOn(p, designation) == null).ToList();
            if (targets.Count > 0)
                SyncedApplyPlantDesignation(targets, designation);
            __result = targets.Count;
            return false;
        }

        private static void SyncedApplyPlantDesignation(List<Plant> plants, DesignationDef designation)
        {
            foreach (var plant in plants)
            {
                if (plant is not { Spawned: true })
                    continue;
                var manager = plant.Map.designationManager;
                if (manager.DesignationOn(plant, designation) != null)
                    continue;
                manager.RemoveAllDesignationsOn(plant);
                manager.AddDesignation(new Designation(plant, designation));
            }
        }
    }
}
