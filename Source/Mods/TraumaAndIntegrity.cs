using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Trauma and Integrity by Ferny</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3760716715"/>
    [MpCompatFor("ferny.traumaandintegrity")]
    public class TraumaAndIntegrity
    {
        public TraumaAndIntegrity(ModContentPack mod)
        {
            // PawnBanishUtility_Banish_Patch.Prefix runs before MP's sync intercept in the synced
            // PawnBanishUtility.Banish. For a betrayer it fires the traitor event (faction change, raid,
            // letter) on the issuer only and returns false, so the banish is never sent. Skip it in
            // interface and let the original run; the banish is synced and the prefix then runs on every
            // peer (TriggerTraitorEvent only uses Verse.Rand and the pawn's own map).
            PatchingUtilities.PatchCancelInInterfaceSetResultToTrue("TraumaAndIntegrity.PawnBanishUtility_Banish_Patch:Prefix");

            // InteractionWorker_RecruitAttempt_DoRecruit_Patch.Prefix runs inside the (simulated) recruit
            // interaction: for a low-integrity recruitee it opens a confirmation dialog on every peer and
            // cancels the recruit; the dialog's accept button then calls DoRecruit unsynced on the clicking
            // peer only. In multiplayer, skip the warning and let the recruit happen on every peer.
            var method = AccessTools.DeclaredMethod("TraumaAndIntegrity.InteractionWorker_RecruitAttempt_DoRecruit_Patch:Prefix");
            if (method == null)
                Log.Error("MPCompat :: Trauma and Integrity - could not find InteractionWorker_RecruitAttempt_DoRecruit_Patch:Prefix");
            else
                MpCompat.harmony.Patch(method, prefix: new HarmonyMethod(typeof(TraumaAndIntegrity), nameof(SkipRecruitWarningInMultiplayer)));
        }

        private static bool SkipRecruitWarningInMultiplayer(ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            __result = true;
            return false;
        }
    }
}
