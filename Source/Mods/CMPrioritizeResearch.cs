using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;
using Verse.AI;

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
                // The build shipped for 1.6 is a rewrite: one transpiler on
                // FloatMenuOptionProvider_WorkGivers.GetWorkGiverOption that nulls out the
                // JobDefOf.Research comparison, so the "prioritize" float-menu option appears for
                // research too. Nothing else - no gizmo postfix, no job manipulation, no state of
                // its own - and the option it unlocks goes through
                // Pawn_JobTracker.TryTakeOrderedJobPrioritizedWork, which Multiplayer already
                // syncs. So on that build there is nothing to do and nothing to warn about.
                if (AccessTools.TypeByName("GetWorkGiverOption_Transpiler_Patch_Final") == null)
                    Log.Warning("MPCompat :: CMPrioritizeResearch - could not find type Global+Patch_PriorityWork_GetGizmos, skipping");

                return;
            }

            MpCompat.RegisterLambdaDelegate(type, "Postfix", 0);

            // The "Prioritize Research" float-menu option (Patch_Research_GetSingleOption_Prefix) calls
            // pawn.jobs.ClearQueuedJobs and ResearchJobEnforcer.SetTarget on the clicking peer only; just
            // the TryTakeOrderedJobPrioritizedWork between them is synced. The enforcer's MapComponentTick
            // re-issues the Research job whenever the pawn is on another job, so only that peer does, and
            // the unsynced queue clear changes the pawn's job queue ticks before the order arrives. The
            // whole lambda body is replaced by one synced method in the interface.
            enforcerType = AccessTools.TypeByName("Global+ResearchJobEnforcer");
            setTargetMethod = AccessTools.DeclaredMethod(enforcerType, "SetTarget");
            var optionType = AccessTools.TypeByName("Global+Patch_Research_GetSingleOption_Prefix");
            var lambda = optionType == null ? null : MpMethodUtil.GetLambda(optionType, "Prefix", lambdaOrdinal: 0);
            if (setTargetMethod == null || lambda == null)
            {
                Log.Warning("MPCompat :: CMPrioritizeResearch - could not find ResearchJobEnforcer.SetTarget or the Prioritize Research option lambda");
                return;
            }

            lambdaPawn = AccessTools.FieldRefAccess<Pawn>(lambda.DeclaringType, "pawn");
            lambdaBench = AccessTools.FieldRefAccess<Thing>(lambda.DeclaringType, "bench");
            lambdaWorkGiver = AccessTools.FieldRefAccess<WorkGiverDef>(lambda.DeclaringType, "workGiver");
            lambdaContext = AccessTools.FieldRefAccess<FloatMenuContext>(lambda.DeclaringType, "context");
            MP.RegisterSyncMethod(typeof(CMPrioritizeResearch), nameof(SyncedPrioritizeResearch));
            MpCompat.harmony.Patch(lambda, prefix: new HarmonyMethod(typeof(CMPrioritizeResearch), nameof(PreOptionLambda)));
        }

        private static System.Reflection.MethodInfo setTargetMethod;
        private static AccessTools.FieldRef<object, Pawn> lambdaPawn;
        private static AccessTools.FieldRef<object, Thing> lambdaBench;
        private static AccessTools.FieldRef<object, WorkGiverDef> lambdaWorkGiver;
        private static AccessTools.FieldRef<object, FloatMenuContext> lambdaContext;

        private static System.Type enforcerType;

        private static bool PreOptionLambda(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            SyncedPrioritizeResearch(lambdaPawn(__instance), lambdaBench(__instance), lambdaWorkGiver(__instance), lambdaContext(__instance).ClickedCell);
            return false;
        }

        // Mirrors the lambda body: queue clear, the prioritised Research job, then the enforcer target.
        private static void SyncedPrioritizeResearch(Pawn pawn, Thing bench, WorkGiverDef workGiver, IntVec3 cell)
        {
            if (pawn?.Map == null || bench == null || workGiver == null)
                return;

            var job = JobMaker.MakeJob(JobDefOf.Research, bench);
            job.playerForced = true;
            job.count = 5134;
            pawn.jobs.ClearQueuedJobs();
            pawn.jobs.TryTakeOrderedJobPrioritizedWork(job, workGiver.Worker, cell);

            var enforcer = pawn.Map.components.Find(c => enforcerType.IsInstanceOfType(c));
            if (enforcer == null)
                return;

            setTargetMethod.Invoke(enforcer, [pawn, bench]);
        }
    }
}
