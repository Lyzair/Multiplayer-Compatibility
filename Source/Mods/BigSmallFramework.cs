using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    // Big and Small - Combined Framework (RedMattis.BetterPrerequisites)
    //
    // Four unsynced-gizmo-action instances found in the same 2026-08-30 sweep, all in
    // 1.6/Base/Source/BigSmallFramework. Ordinals confirmed via `ilspycmd -il` against the
    // built 1.6/Base/Assemblies/BigAndSmall.dll (not guessed
    // from source order) - class names in the compiled assembly differ from the source
    // filenames in a couple of cases (DraftedJobsUtils.cs compiles to class
    // BigAndSmall.DraftGizmos).
    //
    // 1. Comp_CanCancelHediff.CompGetGizmos (Genes/PowerPools/Comp_CanCancelHediff.cs) - a
    //    "Stop something" Command_Action whose action is `delegate { Pawn?.health?.
    //    RemoveHediff(parent); }` - removes the hediff directly (Scribe-saved health state).
    //    IL: Comp_CanCancelHediff::'<CompGetGizmos>b__5_0' - an instance method directly on
    //    the type (no display class, captures only `this`) - RegisterLambdaMethod, ordinal 0.
    // 2. Comp_DrainsResource.CompGetGizmos (Genes/PowerPools/Comp_DrainsResource.cs) - same
    //    "Stop something" shape, action is `delegate { parent.Severity = 0; }`. IL:
    //    Comp_DrainsResource::'<CompGetGizmos>b__7_0' - same shape, RegisterLambdaMethod,
    //    ordinal 0.
    // 3. AutoPregnancy.GetGizmos ("Gender and Reproduction/AutoPregnancy.cs") - a Command_Action
    //    bound directly to the real named method `ToggleAutoPregnancy` (no lambda wrapper),
    //    which flips `autoPregDisabled` (Scribe-saved) controlling whether the gene's
    //    auto-pregnancy hediff gets added - RegisterSyncMethod directly, like SDBridges.
    // 4. DraftGizmos (source file Auto-Combat/DraftedJobsUtils.cs) - five drafted-pawn
    //    auto-combat Command_ToggleWithRClick gizmos, each built by its own static factory
    //    method taking a captured `pawn` local. Every toggleAction calls a real method on
    //    DraftedActionHolder.GetData(pawn) (a per-pawn Scribe-saved DraftedActionData) that
    //    directly controls drafted-pawn AI behaviour (auto-hunt/take-cover/melee-charge/
    //    full-AI-control/auto-cast-all). IL confirms each toggleAction lambda shares a
    //    display class with the gizmo's non-mutating `isActive` lambda (both close over
    //    `pawn`) - RegisterLambdaDelegate. AddHuntGizmo additionally builds a captured
    //    `rightClickAction` lambda pair (context-menu vs. toggle-all-abilities) that also
    //    closes over `pawn` and lands in the *same* display class ahead of isActive/
    //    toggleAction, shifting its toggleAction to ordinal 3 instead of 1:
    //      - AddToggleAllAbilitiesButton: b__0=isActive, b__1=toggleAction (ToggleAutoForAll)
    //      - AddChargeGizmo:              b__0=isActive, b__1=toggleAction (ToggleMeleeCharge)
    //      - AddCoverGizmo:               b__0=isActive, b__1=toggleAction (ToggleCoverMode)
    //      - AddHuntGizmo:                b__0/b__1=rightClickAction pair, b__2=isActive,
    //                                      b__3=toggleAction (ToggleHuntMode)
    //      - AddAIControlGizmo:           b__0=isActive, b__1=toggleAction (ToggleFullAIControl)
    //
    // Not fixed this pass: the same DraftGizmos file's ShowHuntContextMenu (a right-click
    // FloatMenu) calls ToggleCoverMode/ToggleMeleeCharge/ToggleAutoForAll directly from
    // FloatMenuOption delegates - the same "one layer down" shape documented for Empire's
    // WorldObjectComp_SettlementPrisoners, out of this pass's Command_Action/Command_Toggle
    // scope.
    //
    // The pawn cache (BigAndSmallCache / HumanoidPawnScaler / BSCache) was also a source of
    // desyncs. Regenerating a cache schedules BSCache.DelayedUpdate, which mutates game state
    // (adds hediffs, removes relations, transforms genes), and several things made those
    // regenerations differ between peers:
    // - BS.Tick is a static counter incremented by GameComponentTick and never reset, so the
    //   100-tick SlowUpdate and every scheduled update fire at different game ticks on a
    //   process that has run other games or ticks before (the host) than on one that just
    //   loaded (a joining or resyncing client).
    // - SlowUpdate refills its static refresh queue from HumanoidPawnScaler.Cache, a
    //   ConcurrentDictionary keyed by Pawn whose contents include pawns only touched by one
    //   peer's UI and whose order depends on object hash codes.
    // - FinalizeInit schedules a forced regeneration of every pawn, so a peer that loads (a
    //   client joining or resyncing) runs DelayedUpdate for everyone while the host does not.
    //   The regeneration itself is still needed there, since unsaved cache fields such as
    //   romanceTags (read by Pawn_RelationsTracker.CompatibilityWith, and through it by
    //   social interaction weights) are empty until the cache is regenerated.
    // - Caches first touched from the UI (drawing, tooltips, inspect panes) schedule
    //   regenerations and delayed updates on that peer only.
    // - The static queues survive returning to the main menu and starting another game.
    // In multiplayer: BS.Tick follows the game tick, the refresh queue is filled with the
    // spawned pawns ordered by id, updates are only scheduled from inside the simulation (MP's
    // Ticking, or ExecutingCmds outside a SaveAndReload - not from the interface, nor while a
    // game is loading, which covers FinalizeInit; whether a long event is running is not used,
    // since MP's post-load tick runs inside one on a joining client only), every cache
    // is regenerated synchronously at the end of FinalizeInit instead, and the static queues
    // are cleared when a new game component is made.
    [MpCompatFor("RedMattis.BetterPrerequisites")]
    public class BigSmallFramework
    {
        public BigSmallFramework(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            PatchCancelHediffGizmos();
            PatchAutoPregnancy();
            PatchDraftGizmos();
            PatchCacheDeterminism();
            PatchMaxNutritionStatCache();
        }

        private static void PatchCancelHediffGizmos()
        {
            var cancelHediffType = AccessTools.TypeByName("BigAndSmall.Comp_CanCancelHediff");
            if (cancelHediffType == null)
                Log.Warning("MPCompat :: BigSmallFramework - could not find type BigAndSmall.Comp_CanCancelHediff, skipping");
            else
                MpCompat.RegisterLambdaMethod(cancelHediffType, "CompGetGizmos", 0);

            var drainsResourceType = AccessTools.TypeByName("BigAndSmall.Comp_DrainsResource");
            if (drainsResourceType == null)
                Log.Warning("MPCompat :: BigSmallFramework - could not find type BigAndSmall.Comp_DrainsResource, skipping");
            else
                MpCompat.RegisterLambdaMethod(drainsResourceType, "CompGetGizmos", 0);
        }

        private static void PatchAutoPregnancy()
        {
            var type = AccessTools.TypeByName("BigAndSmall.AutoPregnancy");
            if (type == null)
            {
                Log.Warning("MPCompat :: BigSmallFramework - could not find type BigAndSmall.AutoPregnancy, skipping");
                return;
            }

            MP.RegisterSyncMethod(type, "ToggleAutoPregnancy");
        }

        private static void PatchDraftGizmos()
        {
            var type = AccessTools.TypeByName("BigAndSmall.DraftGizmos");
            if (type == null)
            {
                Log.Warning("MPCompat :: BigSmallFramework - could not find type BigAndSmall.DraftGizmos, skipping");
                return;
            }

            MpCompat.RegisterLambdaDelegate(type, "AddToggleAllAbilitiesButton", 1);
            MpCompat.RegisterLambdaDelegate(type, "AddChargeGizmo", 1);
            MpCompat.RegisterLambdaDelegate(type, "AddCoverGizmo", 1);
            MpCompat.RegisterLambdaDelegate(type, "AddHuntGizmo", 3);
            MpCompat.RegisterLambdaDelegate(type, "AddAIControlGizmo", 1);
        }

        // BS_MaxNutritionFromSize is read with cacheStaleAfterTicks: int.MaxValue, so StatWorker's unsaved
        // temporaryStatCache entry for a pawn is never refreshed by GetValue once it exists. BSCache.CalculateSize
        // (cache regeneration - also from the interface: tooltips, ability targeting, Character Editor) pushes
        // the size multiplier into that entry through StatWorker_MaxNutritionFromSize.SetTemporaryStatCache,
        // which adds a missing entry (without GetValueUnfinalized's baby check) and leaves an existing one
        // untouched (StatCacheEntry is a struct, the modified copy is dropped). Which value an entry holds forever
        // then depends on what touched the pawn first on that peer: a regeneration from one player's interface,
        // the joining client's FinalizeInit regeneration, or a simulation GetValue (sync-lint tick-cache 0.8.24).
        // In multiplayer the entry is dropped instead, so the next read recomputes it from the pawn's current
        // cache - the same value on every peer.
        private static AccessTools.FieldRef<StatWorker, Dictionary<Thing, StatCacheEntry>> temporaryStatCache;

        private static void PatchMaxNutritionStatCache()
        {
            var workerType = AccessTools.TypeByName("BigAndSmall.StatWorker_MaxNutritionFromSize");
            var method = workerType == null ? null : AccessTools.DeclaredMethod(workerType, "SetTemporaryStatCache", new[] { typeof(Pawn), typeof(float) });
            if (method == null)
            {
                Log.Warning("MPCompat :: BigSmallFramework - could not find StatWorker_MaxNutritionFromSize.SetTemporaryStatCache, max nutrition stat cache stays per peer");
                return;
            }

            temporaryStatCache = AccessTools.FieldRefAccess<StatWorker, Dictionary<Thing, StatCacheEntry>>("temporaryStatCache");
            MpCompat.harmony.Patch(method, prefix: new HarmonyMethod(typeof(BigSmallFramework), nameof(PreSetTemporaryStatCache)));
        }

        private static bool PreSetTemporaryStatCache(StatWorker __instance, Pawn pawn)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (pawn != null)
                temporaryStatCache(__instance)?.Remove(pawn);
            return false;
        }

        private static FieldInfo schedulePostUpdateField;
        private static FieldInfo scheduleFullUpdateField;
        private static FieldInfo refreshQueueField;
        private static FieldInfo currentlyQueuedField;
        private static FieldInfo queuedJobsField;
        private static Func<int> getBsTick;
        private static Action<int> setBsTick;
        private static FieldInfo currentLongEventField;
        private static Func<bool> mpTicking;
        private static Func<bool> mpExecutingCmds;
        private static FieldInfo mpReloading;
        private static MethodInfo getCacheMethod;

        private static void PatchCacheDeterminism()
        {
            var componentType = AccessTools.TypeByName("BigAndSmall.BigAndSmallCache");
            var bsType = AccessTools.TypeByName("BigAndSmall.BS");
            var cacheType = AccessTools.TypeByName("BigAndSmall.BSCache");
            var scalerType = AccessTools.TypeByName("BigAndSmall.HumanoidPawnScaler");
            if (componentType == null || bsType == null || cacheType == null || scalerType == null)
            {
                Log.Warning("MPCompat :: BigSmallFramework - could not find the pawn cache types, skipping cache determinism patches");
                return;
            }

            schedulePostUpdateField = AccessTools.Field(componentType, "schedulePostUpdate");
            scheduleFullUpdateField = AccessTools.Field(componentType, "scheduleFullUpdate");
            refreshQueueField = AccessTools.Field(componentType, "refreshQueue");
            currentlyQueuedField = AccessTools.Field(componentType, "currentlyQueued");
            queuedJobsField = AccessTools.Field(componentType, "queuedJobs");
            getBsTick = AccessTools.MethodDelegate<Func<int>>(AccessTools.PropertyGetter(bsType, "Tick"));
            setBsTick = AccessTools.MethodDelegate<Action<int>>(AccessTools.Method(bsType, "SetTick"));
            currentLongEventField = AccessTools.Field(typeof(LongEventHandler), "currentEvent");
            var mpType = AccessTools.TypeByName("Multiplayer.Client.Multiplayer");
            var tickingGetter = mpType == null ? null : AccessTools.PropertyGetter(mpType, "Ticking");
            var executingCmdsGetter = mpType == null ? null : AccessTools.PropertyGetter(mpType, "ExecutingCmds");
            mpReloading = mpType == null ? null : AccessTools.Field(mpType, "reloading");
            if (tickingGetter != null && executingCmdsGetter != null && mpReloading != null)
            {
                mpTicking = AccessTools.MethodDelegate<Func<bool>>(tickingGetter);
                mpExecutingCmds = AccessTools.MethodDelegate<Func<bool>>(executingCmdsGetter);
            }
            else
            {
                mpReloading = null;
                Log.Warning("MPCompat :: BigSmallFramework - could not find Multiplayer.Client.Multiplayer Ticking/ExecutingCmds/reloading, cache scheduling falls back to the interface check");
            }
            getCacheMethod = AccessTools.Method(scalerType, "GetCache",
                new[] { typeof(Pawn), typeof(bool), typeof(bool), typeof(int), typeof(bool) });

            var harmony = MpCompat.harmony;
            harmony.Patch(AccessTools.Constructor(componentType, new[] { typeof(Game) }),
                postfix: new HarmonyMethod(typeof(BigSmallFramework), nameof(PostNewCacheComponent)));
            harmony.Patch(AccessTools.DeclaredMethod(componentType, "GameComponentTick"),
                prefix: new HarmonyMethod(typeof(BigSmallFramework), nameof(PreCacheTick)));
            harmony.Patch(AccessTools.DeclaredMethod(componentType, "SlowUpdate"),
                prefix: new HarmonyMethod(typeof(BigSmallFramework), nameof(PreSlowUpdate)));
            harmony.Patch(AccessTools.DeclaredMethod(componentType, "FinalizeInit"),
                postfix: new HarmonyMethod(typeof(BigSmallFramework), nameof(PostFinalizeInit)));
            harmony.Patch(AccessTools.DeclaredMethod(cacheType, "ScheduleUpdate"),
                prefix: new HarmonyMethod(typeof(BigSmallFramework), nameof(AllowScheduling)));
            harmony.Patch(AccessTools.DeclaredMethod(scalerType, "ShedueleForceRegenerate"),
                prefix: new HarmonyMethod(typeof(BigSmallFramework), nameof(AllowScheduling)));
        }

        private static void PostNewCacheComponent()
        {
            if (!MP.IsInMultiplayer)
                return;

            (schedulePostUpdateField?.GetValue(null) as IDictionary)?.Clear();
            (scheduleFullUpdateField?.GetValue(null) as IDictionary)?.Clear();
            (refreshQueueField?.GetValue(null) as Queue<Pawn>)?.Clear();
            currentlyQueuedField?.FieldType.GetMethod("Clear")?.Invoke(currentlyQueuedField.GetValue(null), Array.Empty<object>());
            queuedJobsField?.FieldType.GetMethod("Clear")?.Invoke(queuedJobsField.GetValue(null), Array.Empty<object>());
        }

        private static void PreCacheTick()
        {
            if (!MP.IsInMultiplayer)
                return;

            var target = Find.TickManager.TicksGame - 1;
            var delta = target - getBsTick();
            if (delta == 0)
                return;

            RebaseSchedule(schedulePostUpdateField, delta);
            RebaseSchedule(scheduleFullUpdateField, delta);
            setBsTick(target);
        }

        private static void RebaseSchedule(FieldInfo field, int delta)
        {
            if (field?.GetValue(null) is not IDictionary schedule || schedule.Count == 0)
                return;

            var entries = schedule.Cast<DictionaryEntry>().ToList();
            schedule.Clear();
            foreach (var entry in entries)
                schedule[(int)entry.Key + delta] = entry.Value;
        }

        private static void PreSlowUpdate()
        {
            if (!MP.IsInMultiplayer)
                return;

            if (refreshQueueField?.GetValue(null) is not Queue<Pawn> queue || queue.Count > 0)
                return;

            var pawns = Find.Maps
                .SelectMany(map => map.mapPawns.AllPawnsSpawned)
                .OrderBy(pawn => pawn.thingIDNumber)
                .ToList();

            if (pawns.Count == 0)
            {
                queue.Enqueue(null);
                return;
            }

            foreach (var pawn in pawns)
                queue.Enqueue(pawn);
        }

        private static void PostFinalizeInit()
        {
            if (!MP.IsInMultiplayer || getCacheMethod == null)
                return;

            foreach (var pawn in RimWorld.PawnsFinder.All_AliveOrDead.Where(p => p != null && !p.Discarded && !p.Destroyed).ToList())
                getCacheMethod.Invoke(null, new object[] { pawn, true, true, -1, false });
        }

        private static bool AllowScheduling()
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (Current.ProgramState != ProgramState.Playing)
                return false;

            // Simulation only: a tickable is ticking, or a command executes outside a save-and-reload.
            // Not "outside a long event": the tick MP runs once after every load (LoadPatch, "Inits all
            // caches") runs inside the async LoadingLongEvent on a joining client but outside any long
            // event on the host's SaveAndReload, so that check let the host schedule cache updates in
            // that tick and the client drop them.
            if (mpTicking != null && mpExecutingCmds != null && mpReloading != null)
                return mpTicking() || (mpExecutingCmds() && !(bool)mpReloading.GetValue(null));

            return !MP.InInterface
                   && currentLongEventField?.GetValue(null) == null;
        }
    }
}
