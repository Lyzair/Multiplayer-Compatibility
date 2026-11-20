using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // RimFeast (forti.rimfeast)
    // <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3771681153"/>
    //
    // Root cause: Building_FeastSpot's gizmos call straight into GameComponent_FeastState -
    // CancelInvite and OrderSlaughter directly from a Command_Action/Command_Target action,
    // and OpenInviteMenu's single float menu lambda spends silver (FeastUtility.TryPaySilver)
    // and calls StartInvite - none of it synced, so one client's invite/cancel/slaughter never
    // reaches the others while local resources and feast state have already changed.
    // 0 - the "accept invite, pay silver, start the feast" option (the only other option in
    // the loop passes a null action and needs no sync).
    [MpCompatFor("forti.rimfeast")]
    public class RimFeast
    {
        public RimFeast(ModContentPack mod)
        {
            var gameCompType = AccessTools.TypeByName("RimFeast.GameComponent_FeastState");
            MP.RegisterSyncMethod(AccessTools.Method(gameCompType, "CancelInvite"));
            MP.RegisterSyncMethod(AccessTools.Method(gameCompType, "OrderSlaughter"));

            var feastSpotType = AccessTools.TypeByName("RimFeast.Building_FeastSpot");
            MpCompat.RegisterLambdaMethod(feastSpotType, "OpenInviteMenu", 0).SetContext(SyncContext.MapSelected);
            // Grand-invite confirmation (pays silver, StartGrandInvite) and the colony-feast menu (StartColonyFeast,
            // which rolls the organiser with Rand) ran on the clicking peer only.
            MpCompat.RegisterLambdaMethod(feastSpotType, "GrandOption", 1).SetContext(SyncContext.MapSelected);
            MP.RegisterSyncMethod(gameCompType, "StartColonyFeast").SetContext(SyncContext.MapSelected);
        }
    }
}
