using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Big and Small - Combined Framework (RedMattis.BetterPrerequisites)
    //
    // Four unsynced-gizmo-action instances found in the same 2026-08-30 sweep, all in
    // 1.6/Base/Source/BigSmallFramework. Ordinals confirmed via `ilspycmd -il` against the
    // built 1.6/Base/Assemblies/BigAndSmall.dll (not guessed
    // from source order) - class names in the compiled assembly differ from the source
    // filenames in a couple of cases (DraftedJobsUtils.cs compiles to class
    // BigAndSmall.DraftGizmos).
    //
    // 1. Comp_CanCancelHediff.CompGetGizmos (Genes/PowerPools/Comp_CanCancelHediff.cs) - a
    //    "Stop something" Command_Action whose action is `delegate { Pawn?.health?.
    //    RemoveHediff(parent); }` - removes the hediff directly (Scribe-saved health state).
    //    IL: Comp_CanCancelHediff::'<CompGetGizmos>b__5_0' - an instance method directly on
    //    the type (no display class, captures only `this`) - RegisterLambdaMethod, ordinal 0.
    // 2. Comp_DrainsResource.CompGetGizmos (Genes/PowerPools/Comp_DrainsResource.cs) - same
    //    "Stop something" shape, action is `delegate { parent.Severity = 0; }`. IL:
    //    Comp_DrainsResource::'<CompGetGizmos>b__7_0' - same shape, RegisterLambdaMethod,
    //    ordinal 0.
    // 3. AutoPregnancy.GetGizmos ("Gender and Reproduction/AutoPregnancy.cs") - a Command_Action
    //    bound directly to the real named method `ToggleAutoPregnancy` (no lambda wrapper),
    //    which flips `autoPregDisabled` (Scribe-saved) controlling whether the gene's
    //    auto-pregnancy hediff gets added - RegisterSyncMethod directly, like SDBridges.
    // 4. DraftGizmos (source file Auto-Combat/DraftedJobsUtils.cs) - five drafted-pawn
    //    auto-combat Command_ToggleWithRClick gizmos, each built by its own static factory
    //    method taking a captured `pawn` local. Every toggleAction calls a real method on
    //    DraftedActionHolder.GetData(pawn) (a per-pawn Scribe-saved DraftedActionData) that
    //    directly controls drafted-pawn AI behaviour (auto-hunt/take-cover/melee-charge/
    //    full-AI-control/auto-cast-all). IL confirms each toggleAction lambda shares a
    //    display class with the gizmo's non-mutating `isActive` lambda (both close over
    //    `pawn`) - RegisterLambdaDelegate. AddHuntGizmo additionally builds a captured
    //    `rightClickAction` lambda pair (context-menu vs. toggle-all-abilities) that also
    //    closes over `pawn` and lands in the *same* display class ahead of isActive/
    //    toggleAction, shifting its toggleAction to ordinal 3 instead of 1:
    //      - AddToggleAllAbilitiesButton: b__0=isActive, b__1=toggleAction (ToggleAutoForAll)
    //      - AddChargeGizmo:              b__0=isActive, b__1=toggleAction (ToggleMeleeCharge)
    //      - AddCoverGizmo:               b__0=isActive, b__1=toggleAction (ToggleCoverMode)
    //      - AddHuntGizmo:                b__0/b__1=rightClickAction pair, b__2=isActive,
    //                                      b__3=toggleAction (ToggleHuntMode)
    //      - AddAIControlGizmo:           b__0=isActive, b__1=toggleAction (ToggleFullAIControl)
    //
    // Not fixed this pass: the same DraftGizmos file's ShowHuntContextMenu (a right-click
    // FloatMenu) calls ToggleCoverMode/ToggleMeleeCharge/ToggleAutoForAll directly from
    // FloatMenuOption delegates - the same "one layer down" shape documented for Empire's
    // WorldObjectComp_SettlementPrisoners, out of this pass's Command_Action/Command_Toggle
    // scope.
    [MpCompatFor("RedMattis.BetterPrerequisites")]
    public class BigSmallFramework
    {
        public BigSmallFramework(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            PatchCancelHediffGizmos();
            PatchAutoPregnancy();
            PatchDraftGizmos();
        }

        private static void PatchCancelHediffGizmos()
        {
            var cancelHediffType = AccessTools.TypeByName("BigAndSmall.Comp_CanCancelHediff");
            if (cancelHediffType == null)
                Log.Warning("MPCompat :: BigSmallFramework - could not find type BigAndSmall.Comp_CanCancelHediff, skipping");
            else
                MpCompat.RegisterLambdaMethod(cancelHediffType, "CompGetGizmos", 0);

            var drainsResourceType = AccessTools.TypeByName("BigAndSmall.Comp_DrainsResource");
            if (drainsResourceType == null)
                Log.Warning("MPCompat :: BigSmallFramework - could not find type BigAndSmall.Comp_DrainsResource, skipping");
            else
                MpCompat.RegisterLambdaMethod(drainsResourceType, "CompGetGizmos", 0);
        }

        private static void PatchAutoPregnancy()
        {
            var type = AccessTools.TypeByName("BigAndSmall.AutoPregnancy");
            if (type == null)
            {
                Log.Warning("MPCompat :: BigSmallFramework - could not find type BigAndSmall.AutoPregnancy, skipping");
                return;
            }

            MP.RegisterSyncMethod(type, "ToggleAutoPregnancy");
        }

        private static void PatchDraftGizmos()
        {
            var type = AccessTools.TypeByName("BigAndSmall.DraftGizmos");
            if (type == null)
            {
                Log.Warning("MPCompat :: BigSmallFramework - could not find type BigAndSmall.DraftGizmos, skipping");
                return;
            }

            MpCompat.RegisterLambdaDelegate(type, "AddToggleAllAbilitiesButton", 1);
            MpCompat.RegisterLambdaDelegate(type, "AddChargeGizmo", 1);
            MpCompat.RegisterLambdaDelegate(type, "AddCoverGizmo", 1);
            MpCompat.RegisterLambdaDelegate(type, "AddHuntGizmo", 3);
            MpCompat.RegisterLambdaDelegate(type, "AddAIControlGizmo", 1);
        }
    }
}
