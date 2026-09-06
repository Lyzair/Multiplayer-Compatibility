using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Prioritize Research (MD.PrioritizeResearch)
    //
    // Patch_PriorityWork_GetGizmos.Postfix (a static Harmony postfix on
    // PriorityWork.GetGizmos, in Source/MD_Prioritize_Research/
    // FloatMenuMakerMap_Patches.cs) finds vanilla's "Clear prioritized work" Command_Action
    // and rebinds its `action` to a new lambda that, before calling the original action,
    // directly calls `pawn.jobs.EndCurrentJob(...)` and a custom
    // `ResearchJobEnforcer.StopResearch()` (which itself calls `pawn.jobs.ClearQueuedJobs()`/
    // `EndCurrentJob(...)` again) and `__instance.ClearPrioritizedWorkAndJobQueue()` - none of
    // that is covered by MP's generic patches, and the mod has no MP.RegisterSyncMethod of
    // its own. `ResearchJobEnforcer.stopResearch` isn't Scribe-saved, but the desync is
    // immediate (job state diverges the instant one client clicks it), not just
    // save-corrupting.
    //
    // The replacement lambda closes over the postfix's `__instance`/`originalAction` locals -
    // RegisterLambdaDelegate. It's the only lambda in the postfix - ordinal 0.
    [MpCompatFor("MD.PrioritizeResearch")]
    public class CMPrioritizeResearch
    {
        public CMPrioritizeResearch(ModContentPack mod)
        {
            // Global namespace, nested inside a static "Global" class - no namespace prefix.
            var type = AccessTools.TypeByName("Global+Patch_PriorityWork_GetGizmos");
            if (type == null)
            {
                Log.Warning("MPCompat :: CMPrioritizeResearch - could not find type Global+Patch_PriorityWork_GetGizmos, skipping");
                return;
            }

            MpCompat.RegisterLambdaDelegate(type, "Postfix", 0);
        }
    }
}
