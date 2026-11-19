using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Help me build by Andromeda</summary>
/// <remarks>
/// Adds a single "Make ingredients" gizmo to blueprints (<c>GizmoPatchBlueprint</c>) and frames
/// (<c>GizmoPatchBuilding</c>) whose <c>Command_Action.action</c> calls <c>Utils.MakeBills</c>
/// directly, adding or bumping the repeat count of a production bill on the nearest matching
/// workbench - straight game-state mutation out of the gizmo click, with no sync of its own.
/// <para>The blueprint gizmo's action passes the static <c>GizmoPatchBlueprint.cachedIngredients</c>, which the gizmo
/// code fills only on the peer that draws the gizmos, when the selected blueprint changes (lastBuildCached). On the
/// other peers the synced action used whatever list that peer last computed - null or another blueprint's - and on the
/// issuer a count from the tick the blueprint was first selected (sync-lint ui-state). In MP the action computes the
/// list from the captured blueprint when it executes, exactly as the gizmo does (the frame gizmo already does so).</para>
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3534699220"/>
[MpCompatFor("andromeda.helpmebuild")]
public class HelpMeBuild
{
    public HelpMeBuild(ModContentPack mod)
    {
        // MapSelected: MakeBills creates a bill, and Better Workbench Management's MakeNewBill postfix
        // copies the pawn restriction of Find.Selector.SingleSelectedThing (a restricted worktable)
        // onto it - without the issuer's selection each peer read its own (sync-lint sim-input).
        // Both Postfix methods build exactly one Command_Action; each compiles to its own single
        // closure (<>c__DisplayClass capturing __instance) with one lambda inside - ordinal 0.
        var blueprintType = AccessTools.TypeByName("HelpMeBuild.GizmoPatchBlueprint");
        if (blueprintType != null)
        {
            MpCompat.RegisterLambdaDelegate(blueprintType, "Postfix", 0)[0].SetContext(SyncContext.MapSelected);

            var lambda = MpMethodUtil.GetLambda(blueprintType, "Postfix", MethodType.Normal, null, 0);
            computeNeededIngredients = AccessTools.DeclaredMethod(blueprintType, "ComputeNeededIngredients");
            makeBills = AccessTools.DeclaredMethod("HelpMeBuild.Utils:MakeBills");
            blueprintField = lambda == null ? null : AccessTools.DeclaredField(lambda.DeclaringType, "__instance");
            if (computeNeededIngredients == null || makeBills == null || blueprintField == null)
                Log.Warning("MPCompat :: Help me build - could not find ComputeNeededIngredients, Utils.MakeBills or the blueprint gizmo closure, the blueprint action keeps using the per-peer ingredient cache");
            else
                MpCompat.harmony.Patch(lambda, prefix: new HarmonyMethod(typeof(HelpMeBuild), nameof(PreBlueprintAction)));
        }
        else
            Log.Warning("MPCompat :: Help me build - could not find GizmoPatchBlueprint, skipping");

        var buildingType = AccessTools.TypeByName("HelpMeBuild.GizmoPatchBuilding");
        if (buildingType != null)
            MpCompat.RegisterLambdaDelegate(buildingType, "Postfix", 0)[0].SetContext(SyncContext.MapSelected);
        else
            Log.Warning("MPCompat :: Help me build - could not find GizmoPatchBuilding, skipping");
    }

    private static MethodInfo computeNeededIngredients;
    private static MethodInfo makeBills;
    private static FieldInfo blueprintField;

    private static bool PreBlueprintAction(object __instance)
    {
        // In the interface Multiplayer's sync delegate prefix sends the call; only its execution is replaced.
        if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand)
            return true;

        if (blueprintField.GetValue(__instance) is not Blueprint_Build blueprint || blueprint.Destroyed || blueprint.Map == null)
            return false;

        var ingredients = computeNeededIngredients.Invoke(null, new object[] { blueprint, blueprint.TotalMaterialCost() });
        if (ingredients is IList<(ThingDef, int)> { Count: > 0 })
            makeBills.Invoke(null, new object[] { blueprint.Map, ingredients, blueprint.Position });
        return false;
    }
}
