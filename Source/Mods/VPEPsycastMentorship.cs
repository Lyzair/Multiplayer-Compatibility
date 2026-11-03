using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // VPE Psycast Mentorship - Learn Psycasts From Others (jaeger972.vpe.psycastmentorship)
    // <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3606227017"/>
    //
    // Root cause: Patch_PawnGizmos adds a "break mentorship" gizmo whose action calls
    // VPEPMGame.Break(Pawn) directly, mutating the shared GameComponent's mentor/student
    // bookkeeping with no sync.
    //
    // Not covered: Window_MentorManage.Assign(Pawn, Pawn, AbilityDef) is the other half of
    // the same bookkeeping (assigning a mentor to a student) and has the same problem, but the
    // "Assign" method name that the decompiled source shows could not be confirmed as a
    // standalone string in the shipped VPEPsycastMentorship.dll (only compound identifiers
    // like AssignedSpotFor/CompAssignableToPawn are present) - left out per the verify-every-
    // reflection-string rule rather than shipped on an unconfirmed name.
    [MpCompatFor("jaeger972.vpe.psycastmentorship")]
    public class VPEPsycastMentorship
    {
        public VPEPsycastMentorship(ModContentPack mod)
        {
            var gameType = AccessTools.TypeByName("VPEPsycastMentorship.VPEPMGame");
            MP.RegisterSyncMethod(AccessTools.Method(gameType, "Break"));

            // Building_PsyMentorSpot.GetGizmos: the hide/show marker toggle flips the saved
            // `invisible` field and regenerates the map mesh. Display only, but saved state that
            // would differ per client. isActive (0), toggleAction (1).
            MpCompat.RegisterLambdaMethod("VPEPsycastMentorship.Building_PsyMentorSpot", "GetGizmos", 1);
        }
    }
}
