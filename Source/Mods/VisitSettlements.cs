using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace Multiplayer.Compat;

/// <summary>Visit Settlements 2 by ninagoblin</summary>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3535955435"/>
[MpCompatFor("ninagoblin.visitsettlements")]
public class VisitSettlements
{
    private static AccessTools.FieldRef<object, Job> interactJobField;
    private static AccessTools.FieldRef<object, object> interactLocalsField;
    private static AccessTools.FieldRef<object, Pawn> interactPawnField;

    private static Type rentBedsType;
    private static AccessTools.FieldRef<object, Pawn> rentInteractingPawnField;
    private static AccessTools.FieldRef<object, Pawn> rentTargetPawnField;
    private static AccessTools.FieldRef<object, int> rentSelectedDaysField;
    private static FastInvokeHandler rentCalculateTotalCost;

    private static AccessTools.FieldRef<object, Pawn> tradeInteractingPawnField;
    private static AccessTools.FieldRef<object, Pawn> tradeTargetPawnField;
    private static AccessTools.FieldRef<object, Dictionary<ThingDef, int>> tradeSelectedField;

    public VisitSettlements(ModContentPack mod)
    {
        // "Enter settlement" caravan gizmo: its action (ordinal 0 of VS_GetCaravanGizmos.Postfix,
        // capturing the settlement and the caravan) queues the long event that generates the
        // settlement map and moves the caravan onto it. Ordinal 1 is that long event itself and
        // runs inside the synced call.
        var gizmoType = AccessTools.TypeByName("VS_GetCaravanGizmos");
        if (gizmoType == null)
            Log.Warning("MPCompat :: Visit Settlements - could not find type VS_GetCaravanGizmos, skipping the enter-settlement gizmo");
        else
            MpCompat.RegisterLambdaDelegate(gizmoType, "Postfix", ["__instance", "caravan"], 0);

        // "Interact with <ally>" float menu option: ordinal 2 of
        // VS_PenalizeForOpening.VS_SettlementInteractionMenu.Postfix starts the job with
        // Pawn_JobTracker.StartJob, which Multiplayer does not sync. Redirect it to a synced call
        // carrying the two pawns.
        SetUpRentBeds();
        SetUpTradeSupplies();

        var menuType = AccessTools.TypeByName("VS_PenalizeForOpening+VS_SettlementInteractionMenu");
        var interactLambda = menuType == null ? null : MpMethodUtil.GetLambda(menuType, "Postfix", lambdaOrdinal: 2);
        if (interactLambda == null)
        {
            Log.Warning("MPCompat :: Visit Settlements - could not find the interact-with-ally float menu action, skipping it");
            return;
        }

        var displayClass = interactLambda.DeclaringType;
        interactJobField = AccessTools.FieldRefAccess<Job>(displayClass, "job");
        var localsField = AccessTools.Field(displayClass, "CS$<>8__locals1");
        interactLocalsField = AccessTools.FieldRefAccess<object, object>(localsField);
        interactPawnField = AccessTools.FieldRefAccess<Pawn>(localsField.FieldType, "pawn");

        MP.RegisterSyncMethod(typeof(VisitSettlements), nameof(SyncedInteractWithAlly));
        MpCompat.harmony.Patch(interactLambda,
            prefix: new HarmonyMethod(typeof(VisitSettlements), nameof(PreInteractWithAlly)));
    }

    private static bool PreInteractWithAlly(object __instance)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface)
            return true;

        var job = interactJobField(__instance);
        var pawn = interactPawnField(interactLocalsField(__instance));
        SyncedInteractWithAlly(pawn, job?.targetA.Pawn);
        return false;
    }

    private static void SyncedInteractWithAlly(Pawn pawn, Pawn ally)
    {
        if (pawn?.jobs == null || ally == null)
            return;

        var jobDef = DefDatabase<JobDef>.GetNamedSilentFail("InteractWithAlly");
        if (jobDef == null)
            return;

        pawn.jobs.StartJob(JobMaker.MakeJob(jobDef, ally), JobCondition.InterruptForced, cancelBusyStances: true);
    }

    // Bed-rent dialog: "Rent beds" calls TryRentBeds and each rented room's "Cancel" calls
    // CancelRoomRent(roomId); both move silver and change bed ownership. The dialog is only open on
    // the clicking client, so the sync worker carries the two pawns and the chosen day count and
    // rebuilds an equivalent dialog on the others.
    private static void SetUpRentBeds()
    {
        rentBedsType = AccessTools.TypeByName("VS_Dialog_RentBeds");
        if (rentBedsType == null)
        {
            Log.Warning("MPCompat :: Visit Settlements - could not find type VS_Dialog_RentBeds, skipping bed renting");
            return;
        }

        rentInteractingPawnField = AccessTools.FieldRefAccess<Pawn>(rentBedsType, "interactingPawn");
        rentTargetPawnField = AccessTools.FieldRefAccess<Pawn>(rentBedsType, "targetPawn");
        rentSelectedDaysField = AccessTools.FieldRefAccess<int>(rentBedsType, "selectedDays");
        rentCalculateTotalCost = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(rentBedsType, "CalculateTotalCost"));

        MP.RegisterSyncWorker<Window>(SyncRentBedsDialog, rentBedsType, shouldConstruct: false);
        MP.RegisterSyncMethod(rentBedsType, "TryRentBeds");
        MP.RegisterSyncMethod(rentBedsType, "CancelRoomRent");
    }

    private static void SyncRentBedsDialog(SyncWorker sync, ref Window dialog)
    {
        if (sync.isWriting)
        {
            sync.Write(rentInteractingPawnField(dialog));
            sync.Write(rentTargetPawnField(dialog));
            sync.Write(rentSelectedDaysField(dialog));
            return;
        }

        var interacting = sync.Read<Pawn>();
        var target = sync.Read<Pawn>();
        var days = sync.Read<int>();

        dialog = Find.WindowStack.Windows.FirstOrDefault(w => w.GetType() == rentBedsType
                                                              && rentInteractingPawnField(w) == interacting
                                                              && rentTargetPawnField(w) == target)
                 ?? (Window)Activator.CreateInstance(rentBedsType, interacting, target);
        rentSelectedDaysField(dialog) = days;
        rentCalculateTotalCost(dialog);
    }

    // Supply-trade dialog: the "Complete transaction" button's whole effect (silver out of the
    // interacting pawn's inventory, silver to the settlement pawn, the bought items into the
    // interacting pawn's inventory) is inline in DoWindowContents. Its one Widgets.ButtonText call
    // is swapped for a wrapper that, in a multiplayer session, sends the selection to a synced
    // method doing the same transaction and reports the button as not pressed. With nothing
    // selected or too little silver the wrapper shows the dialog's own rejection message and also reports the
    // button as not pressed, so the unsynced inline transaction never runs in the interface.
    private static void SetUpTradeSupplies()
    {
        var type = AccessTools.TypeByName("VS_Dialog_TradeSupplies");
        var method = type == null ? null : AccessTools.DeclaredMethod(type, "DoWindowContents");
        if (method == null)
        {
            Log.Warning("MPCompat :: Visit Settlements - could not find VS_Dialog_TradeSupplies.DoWindowContents, skipping supply trade");
            return;
        }

        tradeInteractingPawnField = AccessTools.FieldRefAccess<Pawn>(type, "interactingPawn");
        tradeTargetPawnField = AccessTools.FieldRefAccess<Pawn>(type, "targetPawn");
        tradeSelectedField = AccessTools.FieldRefAccess<Dictionary<ThingDef, int>>(type, "selectedQuantities");

        MP.RegisterSyncMethod(typeof(VisitSettlements), nameof(SyncedTradeSupplies));
        MpCompat.harmony.Patch(method,
            transpiler: new HarmonyMethod(typeof(VisitSettlements), nameof(ReplaceTradeButton)));
    }

    private static IEnumerable<CodeInstruction> ReplaceTradeButton(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var target = AccessTools.Method(typeof(Widgets), nameof(Widgets.ButtonText),
            [typeof(Rect), typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(TextAnchor?)]);
        var replacement = AccessTools.Method(typeof(VisitSettlements), nameof(TradeButton));
        var replaced = 0;

        foreach (var ci in instructions)
        {
            if (ci.Calls(target))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                ci.opcode = OpCodes.Call;
                ci.operand = replacement;
                replaced++;
            }

            yield return ci;
        }

        if (replaced != 1)
            Log.Warning($"MPCompat :: Visit Settlements - expected one ButtonText call in {original.DeclaringType?.Name}.{original.Name}, patched {replaced}");
    }

    private static bool TradeButton(Rect rect, string label, bool drawBackground, bool doMouseoverSound, bool active, TextAnchor? overrideTextAnchor, Window dialog)
    {
        var clicked = Widgets.ButtonText(rect, label, drawBackground, doMouseoverSound, active, overrideTextAnchor);
        if (!clicked || !MP.IsInMultiplayer || !MP.InInterface)
            return clicked;

        // In the interface the dialog's own transaction must never run (it is not synced): show the two
        // rejection messages it would show and report the button as not pressed.
        var selected = tradeSelectedField(dialog).Where(pair => pair.Value > 0).ToList();
        if (selected.Count == 0)
        {
            Messages.Message("VS_NoItemsSelected".Translate(), MessageTypeDefOf.RejectInput);
            return false;
        }

        var interacting = tradeInteractingPawnField(dialog);
        var cost = selected.Sum(pair => pair.Value * Mathf.CeilToInt(pair.Key.BaseMarketValue));
        if (interacting?.inventory == null || interacting.inventory.innerContainer.Where(t => t.def == ThingDefOf.Silver).Sum(t => t.stackCount) < cost)
        {
            Messages.Message("VS_NotEnoughSilverReq".Translate(cost), MessageTypeDefOf.RejectInput);
            return false;
        }

        SyncedTradeSupplies(interacting, tradeTargetPawnField(dialog),
            selected.Select(pair => pair.Key).ToList(), selected.Select(pair => pair.Value).ToList());
        dialog.Close();
        return false;
    }

    private static void SyncedTradeSupplies(Pawn interacting, Pawn target, List<ThingDef> defs, List<int> counts)
    {
        if (interacting?.inventory == null || target?.inventory == null || defs == null || counts == null || defs.Count != counts.Count)
            return;

        var cost = 0;
        for (var i = 0; i < defs.Count; i++)
            cost += counts[i] * Mathf.CeilToInt(defs[i].BaseMarketValue);

        var silver = interacting.inventory.innerContainer.Where(t => t.def == ThingDefOf.Silver).ToList();
        if (silver.Sum(t => t.stackCount) < cost)
        {
            Messages.Message("VS_NotEnoughSilverReq".Translate(cost), MessageTypeDefOf.RejectInput);
            return;
        }

        var remaining = cost;
        foreach (var stack in silver)
        {
            var take = Mathf.Min(stack.stackCount, remaining);
            stack.stackCount -= take;
            remaining -= take;
            if (remaining <= 0)
                break;
        }

        interacting.inventory.innerContainer.RemoveAll(t => t.stackCount == 0);

        if (cost > 0)
        {
            var paid = ThingMaker.MakeThing(ThingDefOf.Silver);
            paid.stackCount = cost;
            target.inventory.innerContainer.TryAdd(paid);
        }

        for (var i = 0; i < defs.Count; i++)
        {
            if (counts[i] <= 0)
                continue;

            var thing = ThingMaker.MakeThing(defs[i]);
            thing.stackCount = counts[i];
            interacting.inventory.innerContainer.TryAdd(thing);
        }

        Messages.Message("VS_TransactionCompleted".Translate(cost), MessageTypeDefOf.PositiveEvent);
    }
}
