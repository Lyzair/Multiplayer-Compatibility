using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;
using Verse.AI;

namespace Multiplayer.Compat;

/// <summary>Nice Inventory Tab by Andromeda</summary>
/// <remarks>
/// Replacement gear/inventory tab. Every button in it (<c>CommandUtility</c>, plus the paper-doll
/// float menus in <c>ApparelGridSlot</c>/<c>EquippedItem</c>) mutates a pawn's apparel, equipment or
/// inventory container straight out of the click handler, with no sync layer of its own - matching
/// the community reports of drop/wear/force-toggle desyncs against this mod.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3609897594"/>
[MpCompatFor("andromeda.niceinventorytab")]
public class NiceInventoryTab
{
    public NiceInventoryTab(ModContentPack mod)
    {
        // CommandWear builds a Wear job and starts it directly with Pawn_JobTracker.StartJob, which
        // is not itself a sync command - only TryTakeOrderedJob is. CommandWearFromInventory and
        // CommandRemoveToInventory already go through TryTakeOrderedJob further down and so are
        // already synced; CommandWear is the one gap in the job-based paths.
        TrySyncMethod("NiceInventoryTab.CommandUtility:CommandWear");

        // CommandDrop routes apparel/equipment drops through a job (synced via TryTakeOrderedJob),
        // but anything else - carried food and other loose inventory items - falls through to
        // pawn.inventory.innerContainer.TryDrop called directly from the tab, matching the reported
        // "dropping food causes a desync".
        TrySyncMethod("NiceInventoryTab.CommandUtility:CommandDrop");

        // CommandRemoveToInventory / CommandWearFromInventory call pawn.jobs.StopAll(...) straight from the
        // click, before the synced TryTakeOrderedJob. StopAll is not a sync command, so the clicking client
        // ends the pawn's current job a tick (or more) before the order reaches the others and the pawn
        // then picks a new job through the think tree on that peer only. Syncing the whole command runs
        // StopAll, the nested wear-together removals and the job order on every peer in the same tick.
        TrySyncMethod("NiceInventoryTab.CommandUtility:CommandRemoveToInventory");
        TrySyncMethod("NiceInventoryTab.CommandUtility:CommandWearFromInventory");

        // Both swap a weapon between equipment and the inventory container with no job at all -
        // pawn.equipment.AddEquipment/TryTransferEquipmentToContainer called straight from the
        // sidearm float menu.
        TrySyncMethod("NiceInventoryTab.CommandUtility:CommandEquipWeaponFromInventory");
        TrySyncMethod("NiceInventoryTab.CommandUtility:CommandMoveWeaponToInventory");

        // The force-wear toggle (paper doll float menu in both ApparelGridSlot and EquippedItem)
        // calls vanilla's OutfitForcedHandler.SetForced directly. MP core syncs
        // OutfitForcedHandler.Reset but not SetForced, so this mod's own force-toggle menu option
        // never leaves the clicking client - matching the reported "changing if armor/clothing is
        // forced or not doesn't get synced".
        var setForced = AccessTools.Method(typeof(OutfitForcedHandler), nameof(OutfitForcedHandler.SetForced));
        if (setForced != null)
            MP.RegisterSyncMethod(setForced);
        else
            Log.Warning("MPCompat :: Nice Inventory Tab - could not find OutfitForcedHandler:SetForced, skipping");

        // Dialog_OptimizeEquipment ("Equipment master"): its Wear button runs the private CommandWear(),
        // which starts a playerForced Wear job per chosen item and a RemoveApparel job per worn item it
        // replaces, each straight through Pawn_JobTracker.StartJob, then winds jobsGivenThisTick back by
        // reflection. None of that goes through TryTakeOrderedJob, so only the clicking client's pawn
        // changes clothes. The selection (Solve) is computed locally; its result is sent instead.
        var dialogType = AccessTools.TypeByName("NiceInventoryTab.Dialog_OptimizeEquipment");
        var commandWear = dialogType == null ? null : AccessTools.DeclaredMethod(dialogType, "CommandWear", System.Type.EmptyTypes);
        if (commandWear == null)
        {
            Log.Warning("MPCompat :: Nice Inventory Tab - could not find Dialog_OptimizeEquipment:CommandWear, the equipment optimizer will not be synced");
            return;
        }

        optimizerPawn = AccessTools.FieldRefAccess<Pawn>(dialogType, "pawn");
        optimizerFinalApparel = AccessTools.FieldRefAccess<List<Apparel>>(dialogType, "FinalApparel");
        MP.RegisterSyncMethod(typeof(NiceInventoryTab), nameof(SyncedApplyOptimizedApparel));
        MpCompat.harmony.Patch(commandWear, prefix: new HarmonyMethod(typeof(NiceInventoryTab), nameof(PreOptimizerCommandWear)));
    }

    private static AccessTools.FieldRef<object, Pawn> optimizerPawn;
    private static AccessTools.FieldRef<object, List<Apparel>> optimizerFinalApparel;

    // Same selection as the original CommandWear(): wear every chosen item that is not worn yet, is spawned
    // and reachable, then take off every worn item that is not in the final set - in the same order.
    private static bool PreOptimizerCommandWear(object __instance)
    {
        if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
            return true;

        var pawn = optimizerPawn(__instance);
        if (pawn?.apparel == null)
            return false;

        var worn = pawn.apparel.WornApparel.ToHashSet();
        var final = (optimizerFinalApparel(__instance) ?? new List<Apparel>()).ToHashSet();
        var toWear = new List<Thing>();
        var toDrop = new List<Thing>();
        foreach (var apparel in final)
        {
            if (!worn.Contains(apparel) && apparel != null && apparel.Spawned &&
                pawn.CanReserveAndReach(apparel, PathEndMode.Touch, Danger.Some))
                toWear.Add(apparel);
        }
        foreach (var apparel in worn)
        {
            if (!final.Contains(apparel))
                toDrop.Add(apparel);
        }

        if (toWear.Count > 0 || toDrop.Count > 0)
            SyncedApplyOptimizedApparel(pawn, toWear, toDrop);
        return false;
    }

    private static void SyncedApplyOptimizedApparel(Pawn pawn, List<Thing> toWear, List<Thing> toDrop)
    {
        if (pawn?.jobs == null || pawn.apparel == null)
            return;

        foreach (var thing in toWear)
        {
            if (thing is Apparel { Spawned: true })
                StartForcedJob(pawn, JobMaker.MakeJob(JobDefOf.Wear, thing));
        }
        foreach (var thing in toDrop)
        {
            if (thing is Apparel apparel && pawn.apparel.Contains(apparel))
                StartForcedJob(pawn, JobMaker.MakeJob(JobDefOf.RemoveApparel, thing));
        }
    }

    // Mirrors the mod's CommandWear(Thing)/CommandDrop(Thing) + DecreateJobCounter.
    private static void StartForcedJob(Pawn pawn, Job job)
    {
        job.playerForced = true;
        pawn.jobs.StartJob(job, JobCondition.InterruptForced, null, resumeCurJobAfterwards: true, cancelBusyStances: true,
            null, null, fromQueue: false, canReturnCurJobToPool: false, keepCarryingThingOverride: null,
            continueSleeping: false, addToJobsThisTick: true, preToilReservationsCanFail: false);
        pawn.jobs.jobsGivenThisTick--;
    }

    private static void TrySyncMethod(string methodName)
    {
        var method = AccessTools.Method(methodName);

        if (method == null)
        {
            Log.Warning($"MPCompat :: Nice Inventory Tab - could not find {methodName}, skipping");
            return;
        }

        MP.RegisterSyncMethod(method);
    }
}
