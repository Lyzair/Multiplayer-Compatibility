using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Giddy-Up 2 - the installed build ships packageId
    // "MemeGoddess.GiddyUp" in About.xml, NOT "Owlchemist.GiddyUp" - the packageId the
    // existing GiddyUp2.cs (above) targets. MpCompat's mod-lookup joins by exact packageId
    // (after stripping _steam/_copy suffixes only, no synonym mapping), so that patch never
    // activates against this install; it's a coverage mismatch, not a duplicate patch. This
    // class targets the packageId actually installed and covers two more unsynced
    // gizmo-action entry points that GiddyUp2.cs doesn't address.
    //
    // GiddyUpCore.RideAndRoll.Harmony.Pawn_GetGizmos.Postfix (Source/RideAndRoll/Harmony/
    // PawnGizmos.cs) adds a "Leave Rider" Command_Action whose action is
    // `() => PawnEndCurrentJob(__instance)` - PawnEndCurrentJob calls
    // pawn.jobs.EndCurrentJob(JobCondition.InterruptForced) directly. Unlike
    // Pawn_JobTracker.TryTakeOrderedJob (globally synced by MP core), EndCurrentJob is not
    // covered generically. The lambda closes over the postfix's `__instance` local -
    // RegisterLambdaDelegate, ordinal 0 (only lambda in the method).
    //
    // GiddyUp.Harmony.Patch_PawnGetGizmos.Postfix (Source/Core/Harmony/GetGizmos.cs)
    // rebinds the vanilla "Release Animals" Command_Toggle's toggleAction to
    // `() => UpdateAnimalRelease(__instance.pawn, ref __instance.animalsReleased)`.
    // UpdateAnimalRelease flips `animalsReleased` and, when releasing, calls
    // `current.jobs.EndCurrentJob(...)` on every mastered animal - also unsynced. The mod
    // even carries a commented-out `//[SyncMethod]` attribute on UpdateAnimalRelease,
    // suggesting the author intended native MP support here that was never wired up. The
    // lambda closes over `__instance` - RegisterLambdaDelegate, ordinal 0.
    [MpCompatFor("MemeGoddess.GiddyUp")]
    public class GiddyUp2MemeGoddessFork
    {
        public GiddyUp2MemeGoddessFork(ModContentPack mod)
        {
            var rideAndRollType = AccessTools.TypeByName("GiddyUpCore.RideAndRoll.Harmony.Pawn_GetGizmos");
            if (rideAndRollType == null)
                Log.Warning("MPCompat :: GiddyUp2MemeGoddessFork - could not find type GiddyUpCore.RideAndRoll.Harmony.Pawn_GetGizmos, skipping");
            else
                MpCompat.RegisterLambdaDelegate(rideAndRollType, "Postfix", 0);

            var releaseAnimalsType = AccessTools.TypeByName("GiddyUp.Harmony.Patch_PawnGetGizmos");
            if (releaseAnimalsType == null)
                Log.Warning("MPCompat :: GiddyUp2MemeGoddessFork - could not find type GiddyUp.Harmony.Patch_PawnGetGizmos, skipping");
            else
                MpCompat.RegisterLambdaDelegate(releaseAnimalsType, "Postfix", 0);
        }
    }
}
