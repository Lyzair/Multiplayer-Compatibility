using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Vanilla Cooking Expanded by Oskar Potocki, Sarg Bjornson</summary>
    /// <see href="https://github.com/Vanilla-Expanded/VanillaCookingExpanded"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2134308519"/>
    [MpCompatFor("VanillaExpanded.VCookE")]
    class VanillaCookingExpanded
    {
        public VanillaCookingExpanded(ModContentPack mod)
            => PatchingUtilities.PatchPushPopRand("VanillaCookingExpanded.VanillaCookingExpanded_GenRecipe_MakeRecipeProducts_Patch:Postfix");
    }
}
