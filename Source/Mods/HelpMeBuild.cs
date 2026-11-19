using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Help me build by Andromeda</summary>
/// <remarks>
/// Adds a single "Make ingredients" gizmo to blueprints (<c>GizmoPatchBlueprint</c>) and frames
/// (<c>GizmoPatchBuilding</c>) whose <c>Command_Action.action</c> calls <c>Utils.MakeBills</c>
/// directly, adding or bumping the repeat count of a production bill on the nearest matching
/// workbench - straight game-state mutation out of the gizmo click, with no sync of its own.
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
            MpCompat.RegisterLambdaDelegate(blueprintType, "Postfix", 0)[0].SetContext(SyncContext.MapSelected);
        else
            Log.Warning("MPCompat :: Help me build - could not find GizmoPatchBlueprint, skipping");

        var buildingType = AccessTools.TypeByName("HelpMeBuild.GizmoPatchBuilding");
        if (buildingType != null)
            MpCompat.RegisterLambdaDelegate(buildingType, "Postfix", 0)[0].SetContext(SyncContext.MapSelected);
        else
            Log.Warning("MPCompat :: Help me build - could not find GizmoPatchBuilding, skipping");
    }
}
