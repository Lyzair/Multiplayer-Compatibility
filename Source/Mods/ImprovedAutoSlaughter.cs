using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Improved Auto Slaughter (llunak.ImprovedAutoSlaughter)
    //
    // Pawn_Patch.GetGizmos (a static Harmony postfix on Pawn.GetGizmos, in Source/Pawn.cs)
    // yields two Command_Toggles ("Do not auto-slaughter" / "Prioritize auto-slaughter") per
    // eligible animal. Each toggleAction lambda closes over the postfix's own `pawn` local
    // and calls SlaughterComponent.flipPreventAutoSlaughter/flipPreferAutoSlaughter directly
    // (a GameComponent's Scribe-saved per-pawn slaughter override, read by the mod's own
    // auto-slaughter manager) - entirely unsynced, no MP.RegisterSyncMethod anywhere in the
    // mod.
    //
    // Ordinals confirmed via `ilspycmd -il` against the built
    // Assemblies/ImprovedAutoSlaughter.dll - there's
    // a fifth lambda ahead of the two Command_Toggles (a `List.Find` predicate,
    // `c => c.animal == pawn.def`, also closing over the display class), so declaration
    // order is: b__0 = Find predicate (ordinal 0, not a gizmo action), b__1 = isActive#1
    // (ordinal 1), b__2 = toggleAction#1 (ordinal 2), b__3 = isActive#2 (ordinal 3),
    // b__4 = toggleAction#2 (ordinal 4). Both toggleActions close over the shared `pawn`
    // local - RegisterLambdaDelegate.
    [MpCompatFor("llunak.ImprovedAutoSlaughter")]
    public class ImprovedAutoSlaughter
    {
        public ImprovedAutoSlaughter(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("ImprovedAutoSlaughter.Pawn_Patch");
            if (type == null)
            {
                Log.Warning("MPCompat :: ImprovedAutoSlaughter - could not find type ImprovedAutoSlaughter.Pawn_Patch, skipping");
                return;
            }

            MpCompat.RegisterLambdaDelegate(type, "GetGizmos", 2, 4);
        }
    }
}
