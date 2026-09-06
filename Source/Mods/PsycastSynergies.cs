using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Psycasts Synergies (astryl.Psycasts)
    //
    // Patch_PawnDefaultFocusGizmo.Postfix (a static Harmony postfix on Pawn.GetGizmos, in
    // Source/CompSchoolFocus.cs) adds a "Stop meditating" Command_Action whose action is
    // `() => ForcedMeditation.Stop(__instance)`. ForcedMeditation.Stop removes the pawn from
    // a static `Active` set, flips `forcedMeditation` (Scribe-saved via
    // GameComponent_PsycastSynergies) which a duty/timetable patch reads to force continuous
    // meditation, and calls `pawn.jobs.EndCurrentJob(...)` directly if currently meditating -
    // none of that is covered by MP's generic patches, and the mod has no
    // MP.RegisterSyncMethod of its own.
    //
    // The lambda closes over the postfix's `__instance` local - RegisterLambdaDelegate,
    // ordinal 0 (only lambda in the method).
    [MpCompatFor("astryl.Psycasts")]
    public class PsycastSynergies
    {
        public PsycastSynergies(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("PsycastSynergies.Patch_PawnDefaultFocusGizmo");
            if (type == null)
            {
                Log.Warning("MPCompat :: PsycastSynergies - could not find type PsycastSynergies.Patch_PawnDefaultFocusGizmo, skipping");
                return;
            }

            MpCompat.RegisterLambdaDelegate(type, "Postfix", 0);
        }
    }
}
