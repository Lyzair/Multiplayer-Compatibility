using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Karma &amp; Reputation by Astryl</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3750130764"/>
    [MpCompatFor("astryl.karmareputation")]
    public class KarmaReputation
    {
        public KarmaReputation(ModContentPack mod)
        {
            // MP syncs PawnBanishUtility.Banish(Pawn, PlanetTile, bool) and Pawn_RoyaltyTracker.SetTitle
            // (title renouncing) by intercepting at the start of the method body. These postfixes then
            // run on the issuing client in interface as well as on every peer at execution, so the issuer
            // applies the karma/reputation change twice (banish: -16 vs -8 for every free colonist).
            // Skip them in interface; they still run once everywhere in synced context.
            PatchingUtilities.PatchCancelInInterface(
                "AstrylMods.KarmaReputation.Patches.Patch_Banish:Postfix",
                "AstrylMods.KarmaReputation.Patches.Patch_Fame_RoyalTitle:Postfix");
        }
    }
}
