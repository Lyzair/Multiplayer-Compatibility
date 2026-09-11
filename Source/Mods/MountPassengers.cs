using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Mount Passengers (font.mountpassengers)
    // <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3756579512"/>
    //
    // Root cause: every gizmo Patch_Pawn_GetGizmos adds (saddle-up, board, dismount, cancel
    // forced target) calls straight into MountPassengerGameComponent / MountPassengerUtility
    // from its action delegate, mutating the shared boarding state with no sync at all.
    [MpCompatFor("font.mountpassengers")]
    public class MountPassengers
    {
        public MountPassengers(ModContentPack mod)
        {
            var gameCompType = AccessTools.TypeByName("MountPassengers.MountPassengerGameComponent");
            MP.RegisterSyncMethod(AccessTools.Method(gameCompType, "QueueBoarding"));
            MP.RegisterSyncMethod(AccessTools.Method(gameCompType, "DismountPassenger"));
            MP.RegisterSyncMethod(AccessTools.Method(gameCompType, "DismountPassengersForPrimaryRider"));

            var utilityType = AccessTools.TypeByName("MountPassengers.MountPassengerUtility");
            MP.RegisterSyncMethod(AccessTools.Method(utilityType, "CancelForcedCombatTarget"));
        }
    }
}
