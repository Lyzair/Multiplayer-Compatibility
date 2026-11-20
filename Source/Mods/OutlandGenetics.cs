using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Outland - Genetics (neronix17.outland.genetics)
    // <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2910172297"/>
    //
    // Root cause: Gene_AsexualReproduction.GetGizmos() (in
    // 1.6/Source/OutlandGenetics/Genes/Gene_AsexualReproduction.cs)
    // yields a real, non-dev-gated Command_Action labeled "Outland.BeginPregnancy" whose action is
    // an inline `delegate { ... }` that directly builds a Hediff_Pregnant via HediffMaker.MakeHediff,
    // sets its parents from PregnancyUtility.GetInheritedGeneSet, and adds it straight to
    // pawn.health - all Scribe-saved pawn state mutated with zero sync. Only the clicking client's
    // pawn ends up pregnant; every other client's save diverges.
    //
    // The lambda captures nothing but `this` (i.e. `pawn`, an instance field read through the
    // enclosing Gene) so it compiles to a plain private instance method with no closure class -
    // confirmed via monodis against the built OutlandGenes.dll: GetGizmos's single action lambda
    // is `<GetGizmos>b__0_0()`, taking zero parameters, directly on Gene_AsexualReproduction (no
    // `<>c__DisplayClass` involved). PregnancyUtility.GetInheritedGeneSet/HediffMaker.MakeHediff
    // are deterministic given the same pawn/gene state, so replaying the whole lambda on every
    // client via a synced method is safe - same shape as Drawbridges.cs's Raise/Lower lambdas.
    [MpCompatFor("neronix17.outland.genetics")]
    public class OutlandGenetics
    {
        public OutlandGenetics(ModContentPack mod)
        {
            // Defer past the startup long event, per this project's established ordering-bug
            // lesson (see HairDye.cs/ImprovedWorkbenches.cs/SDBridges.cs) even though this
            // particular type has no static def lookups - AccessTools.TypeByName itself is safe
            // early, but keep the pattern consistent.
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("OutlandGenes.Gene_AsexualReproduction");
            if (type == null)
            {
                Log.Warning("MPCompat :: OutlandGenetics - could not find type OutlandGenes.Gene_AsexualReproduction, skipping");
                return;
            }

            // Ordinal 0 = the sole action lambda in GetGizmos (`<GetGizmos>b__0_0`), confirmed via
            // monodis against the built OutlandGenes.dll.
            MpCompat.RegisterLambdaMethod(type, "GetGizmos", 0);

            // DEV gizmos (DebugSettings.ShowDevGizmos): Hatch Now (0) / Regenerate Child (1) on Comp_HumanoidHatcher,
            // Hatch on Comp_XenotypeHatcher, Unleash Parasite on Hediff_Implanted. Each replaces pawns and hediffs
            // from the clicking peer only; synced for dev mode.
            foreach (var (typeName, method, ordinals) in new[]
                     {
                         ("OutlandGenes.Comp_HumanoidHatcher", "CompGetGizmosExtra", new[] { 0, 1 }),
                         ("OutlandGenes.Comp_XenotypeHatcher", "CompGetGizmosExtra", new[] { 0 }),
                         ("OutlandGenes.Hediff_Implanted", "GetGizmos", new[] { 0 }),
                     })
            {
                if (AccessTools.TypeByName(typeName) is { } devType)
                {
                    foreach (var sync in MpCompat.RegisterLambdaMethod(devType, method, ordinals))
                        sync.SetDebugOnly();
                }
                else
                    Log.Warning($"MPCompat :: OutlandGenetics - could not find type {typeName}, its DEV gizmos stay unsynced");
            }
        }
    }
}
