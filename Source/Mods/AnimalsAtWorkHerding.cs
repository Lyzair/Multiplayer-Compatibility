using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Animals at Work - Herding Dogs (royaltea.animalsatwork.herding)
    //
    // Root cause: CompChienDeGarde.CompGetGizmosExtra() (in
    // AnimalsAtWork.Herding/CompChienDeGarde.cs -
    // the mod ships no source, this is a decompile) adds two gizmos that mutate Scribe-saved comp
    // state (PostExposeData: AAW_paturage/estPaturage, AAW_rayonPaturage/rayon - both read by the
    // RayonGarde/RayonDissuasion/RayonPatrouille properties that drive guard-dog AI radii, and by
    // PostDrawExtraSelectionOverlays's radius-ring overlay) with zero sync:
    //
    //  - A Command_Toggle ("pasture mode") whose toggleAction lambda flips `estPaturage` directly.
    //  - A Command_Action ("radius") whose action lambda opens a Dialog_Slider; the slider's own
    //    Action<int> callback writes `rayon = num` directly, every drag.
    //
    // Both lambdas capture only `this` (confirmed via ilspycmd -il against the built
    // AnimalsAtWork.Herding.dll, Steam Workshop item 3766198296/Assemblies/
    // AnimalsAtWork.Herding.dll): they compile to plain private instance methods directly on
    // CompChienDeGarde, not a separate display class (the one <>c__DisplayClass37_0 present in
    // the type belongs to the unrelated OuvrirMenu float-menu builder, which closes over a
    // `choisi` local - not touched here). Within CompGetGizmosExtra's lambda group they are
    // <CompGetGizmosExtra>b__34_1 (the toggle, ordinal 1, no params) and
    // <CompGetGizmosExtra>b__34_4 (the slider's int callback, ordinal 4) - the compiler flattens
    // the nested Action<int> callback into a sibling lambda of the same enclosing method, so it's
    // reachable by ordinal exactly like the top-level ones. Ordinal 0 (isActive) is a pure getter,
    // ordinal 2 (the action that merely opens the dialog) and ordinal 3 (the dialog's label
    // formatter, on the parameterless <>c cache class) touch no saved state - not registered.
    [MpCompatFor("royaltea.animalsatwork.herding")]
    public class AnimalsAtWorkHerding
    {
        public AnimalsAtWorkHerding(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("AnimalsAtWork.Herding.CompChienDeGarde");
            if (type == null)
            {
                Log.Warning("MPCompat :: AnimalsAtWorkHerding - could not find type AnimalsAtWork.Herding.CompChienDeGarde, skipping");
                return;
            }

            // 1 = pasture-mode toggle, 4 = radius slider's Action<int> callback.
            MpCompat.RegisterLambdaMethod(type, "CompGetGizmosExtra", MethodType.Normal, 1, 4);
        }
    }
}
