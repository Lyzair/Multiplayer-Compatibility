using HarmonyLib;
using Multiplayer.API;
using RimWorld;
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
}
