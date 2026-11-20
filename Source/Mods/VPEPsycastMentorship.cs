using System;
using System.Reflection;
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

            // PsyMentorSpotUtil.spotByMentor / reservedSpots: static, never saved. The simulation (the mentoring
            // job drivers) picks a mentor's spot through them: a remembered entry is returned as is, a missing one
            // is chosen with Rand among the spots not reserved by another mentor. A join point reloads every peer's
            // game but keeps statics, so the peers that were already playing kept their reservations while the
            // joining client had none: it consumed Rand (and could pick another spot) where the others did not.
            // Cleared after every load, like the other static caches here.
            var util = AccessTools.TypeByName("VPEPsycastMentorship.PsyMentorSpotUtil");
            spotCollections = new[]
            {
                AccessTools.DeclaredField(util, "spotByMentor"),
                AccessTools.DeclaredField(util, "reservedSpots"),
            };
            if (Array.Exists(spotCollections, f => f == null))
                Log.Warning("MPCompat :: VPE Psycast Mentorship - could not find PsyMentorSpotUtil.spotByMentor/reservedSpots, spot reservations survive a join point");
            else
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(GameComponentUtility), nameof(GameComponentUtility.FinalizeInit)),
                    postfix: new HarmonyMethod(typeof(VPEPsycastMentorship), nameof(ClearSpots)));

            // Patch_PawnGizmos.Postfix: the "DEV finish step" gizmo (god mode only) sets the step's xp to the
            // requirement and grants the reward from the clicking peer only. Its closure (b__2) captures the
            // Entry, which has no sync worker: redirect to a synced method keyed by the student.
            try
            {
                var lambda = MpMethodUtil.GetLambda(AccessTools.TypeByName("VPEPsycastMentorship.Patch_PawnGizmos"),
                    "Postfix", MethodType.Normal, null, 2);
                entryField = AccessTools.DeclaredField(lambda.DeclaringType, "e");
                var entryType = AccessTools.Inner(gameType, "Entry");
                var stepType = AccessTools.Inner(gameType, "Step");
                gameInstance = AccessTools.DeclaredField(gameType, "I");
                getEntry = AccessTools.DeclaredMethod(gameType, "Get");
                grantStepReward = AccessTools.DeclaredMethod(gameType, "GrantStepReward");
                currentStep = AccessTools.DeclaredProperty(entryType, "Current").GetGetMethod();
                studentField = AccessTools.DeclaredField(entryType, "student");
                xpGained = AccessTools.DeclaredField(stepType, "xpGained");
                xpRequired = AccessTools.DeclaredField(stepType, "xpRequired");
                MP.RegisterSyncMethod(typeof(VPEPsycastMentorship), nameof(SyncedDevFinishStep)).SetDebugOnly();
                MpCompat.harmony.Patch(lambda, prefix: new HarmonyMethod(typeof(VPEPsycastMentorship), nameof(PreDevFinishStep)));
            }
            catch (Exception e)
            {
                Log.Warning($"MPCompat :: VPE Psycast Mentorship - could not patch the DEV finish step gizmo, it stays unsynced: {e.Message}");
            }
        }

        private static FieldInfo[] spotCollections;
        private static FieldInfo entryField, gameInstance, studentField, xpGained, xpRequired;
        private static MethodInfo getEntry, grantStepReward, currentStep;

        private static void ClearSpots()
        {
            foreach (var field in spotCollections)
                field.FieldType.GetMethod("Clear")?.Invoke(field.GetValue(null), null);
        }

        private static bool PreDevFinishStep(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            if (studentField.GetValue(entryField.GetValue(__instance)) is Pawn student)
                SyncedDevFinishStep(student);
            return false;
        }

        private static void SyncedDevFinishStep(Pawn student)
        {
            var game = gameInstance.GetValue(null);
            var entry = game == null || student == null ? null : getEntry.Invoke(game, new object[] { student });
            var step = entry == null ? null : currentStep.Invoke(entry, null);
            if (step == null)
                return;

            xpGained.SetValue(step, xpRequired.GetValue(step));
            grantStepReward.Invoke(game, new[] { entry });
        }
    }
}
