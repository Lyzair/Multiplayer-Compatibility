using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Use Bedrolls (Continued) (Memegoddess.UseBedrolls)
    //
    // PickBackUpBedGizmo.Postfix (a static Harmony postfix on Pawn.GetGizmos, in
    // Source/DraftedPickupBedGizmo.cs) adds a "Pick back up bed" Command_Action whose action
    // is `delegate () { ... __instance.jobs.StartJob(pickupJob, JobCondition.InterruptForced); }`.
    // Unlike Pawn_JobTracker.TryTakeOrderedJob (which Multiplayer core registers globally,
    // so any mod calling it is already synced for free), Pawn_JobTracker.StartJob is NOT
    // globally covered - calling it directly from interface code runs it only on the
    // clicking client. No MP.RegisterSyncMethod anywhere in the mod itself either.
    //
    // The lambda closes over the postfix's own `__instance`/`placedBed` locals - compiles as
    // a display-class instance method, not a plain instance method - RegisterLambdaDelegate.
    // It's the only lambda in the postfix - ordinal 0.
    [MpCompatFor("Memegoddess.UseBedrolls")]
    public class UseBedrollsContinued
    {
        public UseBedrollsContinued(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("UseBedrolls.PickBackUpBedGizmo");
            if (type == null)
            {
                Log.Warning("MPCompat :: UseBedrollsContinued - could not find type UseBedrolls.PickBackUpBedGizmo, skipping");
                return;
            }

            MpCompat.RegisterLambdaDelegate(type, "Postfix", 0);

            // The bed owner gizmos' right-click "Cancel" (sync-lint 0.8.24 r2 ui-cache HomeBedComp.Remove, ui-write
            // PlacedBedsMapComponent.placedBeds): TempBedGizmo's delegate drops the traveler's remembered home bed
            // (HomeBedComp.homeBeds/bedOwners) and unclaims his bed, TravelerBedGizmo's removes the carried bedroll from
            // the map's placedBeds - both from the clicking peer's float menu only. Each Postfix creates one closure
            // (traveler / bed + owner): ordinal 0.
            var tempBedGizmo = AccessTools.TypeByName("UseBedrolls.TempBedGizmo");
            if (tempBedGizmo == null)
                Log.Warning("MPCompat :: UseBedrollsContinued - could not find type UseBedrolls.TempBedGizmo, its Cancel stays unsynced");
            else
                MpCompat.RegisterLambdaDelegate(tempBedGizmo, "Postfix", 0);

            var travelerBedGizmo = AccessTools.TypeByName("UseBedrolls.TravelerBedGizmo");
            if (travelerBedGizmo == null)
                Log.Warning("MPCompat :: UseBedrollsContinued - could not find type UseBedrolls.TravelerBedGizmo, its Cancel stays unsynced");
            else
                MpCompat.RegisterLambdaDelegate(travelerBedGizmo, "Postfix", 0);
        }
    }
}
