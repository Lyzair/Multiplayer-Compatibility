using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>[Og] Recruit Guest by Oganesson</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3719628649"/>
    // The "ask to join" job (Og_AskToJoin.JobDriver_Og_AskToJoin) opens a Dialog_NodeTree from
    // a toil initAction, i.e. in simulation, so the dialog appears on every peer. Its DiaOption
    // actions call Og_AskToJoin.Misc.RecruitPawn(recruiter, recruitee, cost, keepInv) unsynced:
    // the recruit, silver payment and gear transfer happened on the clicking peer only.
    // Fix: sync RecruitPawn. Each peer keeps its own copy of the dialog, so a second peer may
    // pick an option too; the guard prefix drops a call whose recruitee was already recruited
    // (or is gone), which also keeps the second, stale-priced payment from being taken.
    // The cost Rand is Rand.PushState(thingIDNumber)-seeded (Misc.GetFixedRandomFactor), and the
    // float menu only issues TryTakeOrderedJob (synced by MP).
    [MpCompatFor("og.recruit.guest")]
    public class OgRecruitGuest
    {
        public OgRecruitGuest(ModContentPack mod)
        {
            var method = AccessTools.DeclaredMethod("Og_AskToJoin.Misc:RecruitPawn");
            if (method == null)
            {
                Log.Warning("MPCompat :: Recruit Guest - could not find Og_AskToJoin.Misc:RecruitPawn");
                return;
            }

            MP.RegisterSyncMethod(method);
            MpCompat.harmony.Patch(method, prefix: new HarmonyMethod(typeof(OgRecruitGuest), nameof(PreRecruitPawn)));
        }

        // Read-only, so it is harmless that it also runs on the issuing client before MP's intercept.
        private static bool PreRecruitPawn(Pawn recruitee)
            => recruitee != null && !recruitee.Dead && !recruitee.Destroyed && recruitee.Faction != Faction.OfPlayer;
    }
}
