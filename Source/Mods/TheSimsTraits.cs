using Verse;

namespace Multiplayer.Compat
{
    /// <summary>The Sims Traits by Goji</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3604588393"/>
    [MpCompatFor("goji.thesimstraits")]
    public class TheSimsTraits
    {
        public TheSimsTraits(ModContentPack mod)
        {
            // MP syncs Pawn_JobTracker.TryTakeOrderedJob and the Pawn_DraftController.Drafted setter by
            // intercepting at the start of the method body, so these postfixes run on the issuing client
            // in interface (after the intercept returned early) and again on every peer at execution.
            // Both remove the absent-minded psychic trance hediff (Drafted also ends Goofball giggling),
            // which in interface happens on the issuer only. Skip them there; they still run in synced context.
            PatchingUtilities.PatchCancelInInterface(
                "SimsTraits.Pawn_JobTracker_TryTakeOrderedJob_Patch:Postfix",
                "SimsTraits.Pawn_DraftController_Drafted_Patch:Postfix");
        }
    }
}
