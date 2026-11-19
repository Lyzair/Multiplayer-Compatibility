using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Conditioned Entities (Tameable Anomalies) by Pyromann</summary>
/// <remarks>
/// The mod's Patch_ITab_Entity prefix replaces ITab_Entity.FillTab and adds a "Condition" radio button.
/// Its buttons write CompHoldingPlatformTarget.containmentMode (already a Multiplayer sync field, watched
/// around FillTab) and the saved CompConditionableEntity.ConditionMode flag, which decides whether wardens
/// condition or study the entity - that flag was set on the clicking peer only (sync-lint ui-write,
/// ISSUES #302). It is watched the same way here. Our prefix is a void one, so it still runs when the
/// mod's bool prefix skips the original, and the postfix always runs.
/// The comp's only gizmo ("-10 Condition") is dev-mode only.
/// The Entities tab's "follow drafted" / "follow fieldwork" columns (PawnColumnWorker_EntityFollowDrafted /
/// _EntityFollowFieldwork) are the mod's own copies of the vanilla animal columns: their SetValue writes
/// Pawn_PlayerSettings.followDrafted / followFieldwork, which the job tracker reads when the master drafts or starts
/// field work. Multiplayer syncs only the vanilla workers' SetValue, so the checkbox changed the clicking peer
/// alone (sync-lint proof ui-state). Both SetValue are synced like the vanilla ones (worker by def, table by tab).
/// </remarks>
[MpCompatFor("pyromann.conditionedentities")]
public class ConditionedEntities
{
    private static ISyncField conditionModeField;
    private static System.Type conditionableCompType;

    public ConditionedEntities(ModContentPack mod)
    {
        conditionableCompType = AccessTools.TypeByName("TameableAnomalies.Components.CompConditionableEntity");
        if (conditionableCompType == null || AccessTools.DeclaredField(conditionableCompType, "ConditionMode") == null)
        {
            Log.Warning("MPCompat :: Conditioned Entities - could not find CompConditionableEntity.ConditionMode, the Condition mode button will desync");
            return;
        }

        conditionModeField = MP.RegisterSyncField(conditionableCompType, "ConditionMode");
        MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(ITab_Entity), nameof(ITab_Entity.FillTab)),
            prefix: new HarmonyMethod(typeof(ConditionedEntities), nameof(PreFillTab)) { priority = Priority.First },
            postfix: new HarmonyMethod(typeof(ConditionedEntities), nameof(PostFillTab)));

        // Entities tab follow columns (see remarks); a missing worker throws here and is logged by the loader.
        MP.RegisterSyncMethod(AccessTools.DeclaredMethod("TameableAnomalies.PawnColumns.PawnColumnWorker_EntityFollowDrafted:SetValue")).CancelIfAnyArgNull();
        MP.RegisterSyncMethod(AccessTools.DeclaredMethod("TameableAnomalies.PawnColumns.PawnColumnWorker_EntityFollowFieldwork:SetValue")).CancelIfAnyArgNull();
    }

    private static void PreFillTab(ITab_Entity __instance, ref bool __state)
    {
        if (!MP.IsInMultiplayer || __instance.SelPawn is not { } pawn)
            return;

        ThingComp comp = null;
        foreach (var c in pawn.AllComps)
        {
            if (conditionableCompType.IsInstanceOfType(c))
            {
                comp = c;
                break;
            }
        }

        if (comp == null)
            return;

        MP.WatchBegin();
        conditionModeField.Watch(comp);
        __state = true;
    }

    private static void PostFillTab(bool __state)
    {
        if (__state)
            MP.WatchEnd();
    }
}
