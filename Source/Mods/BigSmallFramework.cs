using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;
using Verse.AI;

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
            PatchInterfaceWrites();
            PatchEditPawnWindow();
            PatchChargerReservation();
            PatchRedHealthTrackerButtons();
        }

        // Mod settings > Red Health: "Add trackers to valid pawns" / "Remove trackers" call
        // HealthScheduler.AddTrackersNow/RemoveAllTrackersNow, which add or remove the HealthManager hediff on every
        // living pawn of every map and the world. Run from the button they changed the clicking peer only (hediff ids
        // and health state diverge; the settings file sync of Multiplayer does not cover an action button). The
        // scheduler itself also calls AddTrackersNow from the tick, which is not in the interface and runs as is
        //.
        private static void PatchRedHealthTrackerButtons()
        {
            var type = AccessTools.TypeByName("RedHealth.HealthScheduler");
            foreach (var name in new[] { "AddTrackersNow", "RemoveAllTrackersNow" })
            {
                var method = type == null ? null : AccessTools.DeclaredMethod(type, name);
                if (method == null)
                    Log.Warning($"MPCompat :: BigSmallFramework - could not find RedHealth.HealthScheduler.{name}, the Red Health settings button stays per peer");
                else
                    MP.RegisterSyncMethod(method);
            }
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

            if (Find.TickManager.TicksGame % BodyOverrideInterval == 0)
                ApplyBodyTypeOverrides();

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

            return InSimulation();
        }

        private static bool InSimulation()
        {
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
        // Saved state written from interface reads (sync-lint ui-write, ISSUES #343). Each write below happened on
        // whichever peer read first - a health tab, a tooltip, a gizmo, a pawn being drawn - so it is skipped
        // outside the simulation (InSimulation: MP ticking, or a command executing outside a save-and-reload) and
        // left to a simulation read, which every peer makes at the same tick:
        // - Pawn_HealthScale.Postfix (the Pawn.HealthScale getter) rescales every Hediff_Injury.severityInt and sets
        //   the saved BSCache.injuriesRescaled on the first read after a size change. Outside the simulation it now
        //   reads injuriesRescaled as true (no rescale, the flag stays false); the next simulation read of
        //   HealthScale (damage, healing, lethal-damage checks) does the rescale.
        // - SoulEnergyTracker.Resource (CompAbilityEffect_PoolCost.CanCast from the ability gizmo and targeter)
        //   calls Pawn_HealthTracker.GetOrAddHediff(BS_SoulPowerHediff), adding a saved hediff (load id, Rand in
        //   AddHediff) when the pawn lacks it. Outside the simulation it only looks the hediff up; casting the
        //   ability runs Resource in the synced cast, and BSCache.DelayedUpdate adds the hediff for soul power.
        // - GenderMethods.TrySetGenderBody (PawnRenderNode_Body.GraphicFor postfix) re-applies the saved
        //   BSCache.overridenBodyDef to story.bodyType during graphics init on the drawing peer. Outside the
        //   simulation the store is skipped; cache regeneration (UpdateBodyHeadAndBeardPostGenderChange) still
        //   applies it in simulation, and every BodyOverrideInterval ticks the cache component re-applies it to
        //   spawned pawns whose body type was reset (e.g. by an age-up), ordered by thing id, on every peer.
        private const int BodyOverrideInterval = 250;
        private static PropertyInfo pawnCachesProperty;
        private static FieldInfo overridenBodyDefField;
        private static FieldInfo bodyGraphicPathField;

        private static void PatchInterfaceWrites()
        {
            var harmony = MpCompat.harmony;

            PatchPiloted(harmony);

            var healthScalePostfix = AccessTools.DeclaredMethod("BigAndSmall.Pawn_HealthScale:Postfix");
            if (healthScalePostfix == null)
                Log.Warning("MPCompat :: BigSmallFramework - could not find Pawn_HealthScale.Postfix, injury rescaling stays on the first reading peer");
            else
                harmony.Patch(healthScalePostfix, transpiler: new HarmonyMethod(typeof(BigSmallFramework), nameof(ReplaceInjuriesRescaled)));

            var soulResource = AccessTools.DeclaredMethod("BigAndSmall.SoulEnergyTracker:Resource");
            if (soulResource == null)
                Log.Warning("MPCompat :: BigSmallFramework - could not find SoulEnergyTracker.Resource, CanCast keeps adding the soul power hediff on the viewing peer");
            else
                harmony.Patch(soulResource, transpiler: new HarmonyMethod(typeof(BigSmallFramework), nameof(ReplaceGetOrAddHediff)));

            var trySetGenderBody = AccessTools.DeclaredMethod("BigAndSmall.GenderMethods:TrySetGenderBody");
            if (trySetGenderBody == null)
                Log.Warning("MPCompat :: BigSmallFramework - could not find GenderMethods.TrySetGenderBody, body type overrides stay applied by the drawing peer");
            else
                harmony.Patch(trySetGenderBody, transpiler: new HarmonyMethod(typeof(BigSmallFramework), nameof(ReplaceBodyTypeStore)));

            var cacheType = AccessTools.TypeByName("BigAndSmall.BSCache");
            var scalerType = AccessTools.TypeByName("BigAndSmall.HumanoidPawnScaler");
            overridenBodyDefField = cacheType == null ? null : AccessTools.Field(cacheType, "overridenBodyDef");
            bodyGraphicPathField = cacheType == null ? null : AccessTools.Field(cacheType, "bodyGraphicPath");
            var cacheProperty = scalerType == null ? null : AccessTools.Property(scalerType, "Cache");
            pawnCachesProperty = cacheProperty?.GetGetMethod(true)?.IsStatic == true && typeof(IDictionary).IsAssignableFrom(cacheProperty.PropertyType) ? cacheProperty : null;
            if (overridenBodyDefField == null || bodyGraphicPathField == null || pawnCachesProperty == null)
            {
                pawnCachesProperty = null;
                Log.Warning("MPCompat :: BigSmallFramework - could not find BSCache.overridenBodyDef/bodyGraphicPath or HumanoidPawnScaler.Cache, body type overrides are not re-applied in simulation");
            }
        }

        // Piloted hediff (pilotable genes: BS_Piloted, BS_PilotAssisted, BS_PilotRequired, ...) keeps a static
        // forcePilotableUpdate flag: Piloted.Tick runs its 550-tick body (the pilot's food drain, severity, auto
        // eject) every tick while it is set, and the Hediff.CapMods postfix both clears it and caches the capacity
        // modifiers for 550 ticks. Two peers disagreed on it:
        // - the postfix runs from interface reads too (capacity explanations in alerts, health tab, tooltips), so
        //   whichever peer read first cleared the flag before its next Tick (one peer drains food for the extra
        //   ticks, the other does not) and refreshed cachedCapMods on a 550-tick boundary the other peer's
        //   simulation never read;
        // - Piloted.ExposeData sets the flag on every call, saving included, and a host-only autosave or manual
        //   save is not followed by a reload on the other peers.
        // Outside the simulation the postfix now only hands out the cached modifiers (no flag, no cache write), and
        // saving restores the flag it found.
        private static FieldInfo pilotedForceUpdateField;
        private static FieldInfo pilotedCachedCapModsField;

        private static void PatchPiloted(Harmony harmony)
        {
            var pilotedType = AccessTools.TypeByName("BigAndSmall.Piloted");
            var capMods = pilotedType == null ? null : AccessTools.DeclaredMethod(pilotedType, "CapMods_Postfix");
            var exposeData = pilotedType == null ? null : AccessTools.DeclaredMethod(pilotedType, "ExposeData");
            pilotedForceUpdateField = pilotedType == null ? null : AccessTools.DeclaredField(pilotedType, "forcePilotableUpdate");
            pilotedCachedCapModsField = pilotedType == null ? null : AccessTools.DeclaredField(pilotedType, "cachedCapMods");
            if (capMods == null || exposeData == null || pilotedForceUpdateField == null || pilotedCachedCapModsField == null)
            {
                Log.Warning("MPCompat :: BigSmallFramework - could not find Piloted.CapMods_Postfix/ExposeData/forcePilotableUpdate/cachedCapMods, interface reads and saves still change the pilot update flag on one peer");
                return;
            }

            harmony.Patch(capMods, prefix: new HarmonyMethod(typeof(BigSmallFramework), nameof(PreCapModsPostfix)));
            harmony.Patch(exposeData,
                prefix: new HarmonyMethod(typeof(BigSmallFramework), nameof(PreExposePiloted)),
                postfix: new HarmonyMethod(typeof(BigSmallFramework), nameof(PostExposePiloted)));
        }

        private static bool PreCapModsPostfix([HarmonyArgument(0)] Hediff hediff, [HarmonyArgument(1)] ref List<PawnCapacityModifier> capMods)
        {
            if (!MP.IsInMultiplayer || InSimulation())
                return true;

            // CapMods_Postfix is a postfix on every hediff's CapMods; only Piloted hediffs carry the cache.
            if (!pilotedCachedCapModsField.DeclaringType!.IsInstanceOfType(hediff))
                return true;

            if (pilotedCachedCapModsField.GetValue(hediff) is List<PawnCapacityModifier> { Count: > 0 } cached)
                capMods = cached;

            return false;
        }

        // state: -1 = not saving (leave the flag alone), 0/1 = the flag to put back after the save
        private static void PreExposePiloted(out int __state)
        {
            __state = Scribe.mode == LoadSaveMode.Saving && MP.IsInMultiplayer
                ? ((bool)pilotedForceUpdateField.GetValue(null) ? 1 : 0)
                : -1;
        }

        private static void PostExposePiloted(int __state)
        {
            if (__state >= 0)
                pilotedForceUpdateField.SetValue(null, __state == 1);
        }

        private static IEnumerable<CodeInstruction> ReplaceInjuriesRescaled(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var field = AccessTools.Field(AccessTools.TypeByName("BigAndSmall.BSCache"), "injuriesRescaled");
            var replaced = 0;

            foreach (var ci in instr)
            {
                yield return ci;

                if (ci.opcode == OpCodes.Ldfld && ci.operand is FieldInfo f && f == field)
                {
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(BigSmallFramework), nameof(RescaledOrOutsideSimulation)));
                    replaced++;
                }
            }

            if (replaced != 1)
                Log.Warning($"MPCompat :: BigSmallFramework - expected 1 injuriesRescaled read in {baseMethod.DeclaringType?.Name}:{baseMethod.Name}, patched {replaced}");
        }

        private static bool RescaledOrOutsideSimulation(bool injuriesRescaled)
            => injuriesRescaled || (MP.IsInMultiplayer && !InSimulation());

        private static IEnumerable<CodeInstruction> ReplaceGetOrAddHediff(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
            => instr.ReplaceMethod(
                AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.GetOrAddHediff)),
                AccessTools.DeclaredMethod(typeof(BigSmallFramework), nameof(GetOrAddHediffInSimulation)),
                baseMethod,
                expectedReplacements: 1);

        private static Hediff GetOrAddHediffInSimulation(Pawn_HealthTracker health, HediffDef def, BodyPartRecord part, DamageInfo? dinfo, DamageWorker.DamageResult result)
        {
            if (MP.IsInMultiplayer && !InSimulation())
                return health.hediffSet.GetFirstHediffOfDef(def);

            return health.GetOrAddHediff(def, part, dinfo, result);
        }

        private static IEnumerable<CodeInstruction> ReplaceBodyTypeStore(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var field = AccessTools.DeclaredField(typeof(Pawn_StoryTracker), nameof(Pawn_StoryTracker.bodyType));
            var replaced = 0;

            foreach (var ci in instr)
            {
                if (ci.opcode == OpCodes.Stfld && ci.operand is FieldInfo f && f == field)
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = AccessTools.DeclaredMethod(typeof(BigSmallFramework), nameof(SetBodyTypeInSimulation));
                    replaced++;
                }

                yield return ci;
            }

            if (replaced != 1)
                Log.Warning($"MPCompat :: BigSmallFramework - expected 1 bodyType store in {baseMethod.DeclaringType?.Name}:{baseMethod.Name}, replaced {replaced}");
        }

        private static void SetBodyTypeInSimulation(Pawn_StoryTracker story, BodyTypeDef bodyType)
        {
            if (!MP.IsInMultiplayer || InSimulation())
                story.bodyType = bodyType;
        }

        private static void ApplyBodyTypeOverrides()
        {
            if (pawnCachesProperty?.GetValue(null) is not IDictionary pawnCaches)
                return;

            foreach (var pawn in Find.Maps.SelectMany(map => map.mapPawns.AllPawnsSpawned).OrderBy(pawn => pawn.thingIDNumber))
            {
                if (pawn.story == null || pawnCaches[pawn] is not { } cache)
                    continue;
                if (bodyGraphicPathField.GetValue(cache) != null)
                    continue;
                if (overridenBodyDefField.GetValue(cache) is not BodyTypeDef body || pawn.story.bodyType == body)
                    continue;

                pawn.story.bodyType = body;
                pawn.Drawer?.renderer?.SetAllGraphicsDirty();
            }
        }

        #region Appearance editor (EditPawnWindow)

        // The palette button on every character card opens EditPawnWindow, whose colour pickers and menus wrote
        // straight into the game on the clicking peer only (sync-lint ui-state): Big and Small's own per-thing
        // graphics (CustomizableGraphicTracker: custom colours, flag colours, variant tags; "reset all"), apparel and
        // weapon colours (Thing.DrawColor -> CompColorable - read by Ideology's WearingColor mood thought), apparel
        // style (ThingStyleHelper.SetStyleDef - style dominance) and the pawn's skin/hair colour. In MP:
        // - the CustomizableGraphicExtensions setters are synced methods (only the window calls them),
        // - "reset all" (ClearAll) and the style menu options are sent as synced calls,
        // - CompColorable colour state and the story tracker's skin/hair colour are watched sync fields (buffered,
        //   so a dragged picker sends once) around the window's drawing.
        private static FieldInfo editWindowThingField;
        private static FieldInfo editWindowThingsField;
        private static MethodInfo customGraphicReplace;
        private static ISyncField[] colorableFields;
        private static ISyncField[] storyColorFields;
        private static readonly Dictionary<Type, (FieldInfo thing, FieldInfo locals, FieldInfo style)> styleLambdaFields = new();

        private static void PatchEditPawnWindow()
        {
            var windowType = AccessTools.TypeByName("BigAndSmall.EditPawnWindow");
            var extensionsType = AccessTools.TypeByName("BigAndSmall.CustomizableGraphicExtensions");
            customGraphicReplace = AccessTools.DeclaredMethod("BigAndSmall.CustomizableGraphic:Replace");
            editWindowThingField = windowType == null ? null : AccessTools.DeclaredField(windowType, "thing");
            editWindowThingsField = windowType == null ? null : AccessTools.DeclaredField(windowType, "EditableThings");
            var clearAll = windowType == null ? null : AccessTools.DeclaredMethod(windowType, "ClearAll");
            var doWindowContents = windowType == null ? null : AccessTools.DeclaredMethod(windowType, nameof(Window.DoWindowContents));
            if (extensionsType == null || customGraphicReplace == null || editWindowThingField == null || editWindowThingsField == null || clearAll == null || doWindowContents == null)
            {
                Log.Warning("MPCompat :: BigSmallFramework - could not find EditPawnWindow/CustomizableGraphicExtensions members, appearance edits stay on the editing peer");
                return;
            }

            foreach (var name in new[] { "SetCustomColorA", "SetCustomColorB", "SetCustomColorC", "SetCustomTag", "RemoveCustomTag" })
                MP.RegisterSyncMethod(extensionsType, name).CancelIfAnyArgNull();
            foreach (var name in new[] { "SetFlagColor", "SetFlagTag", "RemoveFlagTag" })
                MP.RegisterSyncMethod(extensionsType, name).ExposeParameter(1);

            MP.RegisterSyncMethod(typeof(BigSmallFramework), nameof(SyncedClearAll)).CancelIfAnyArgNull();
            MP.RegisterSyncMethod(typeof(BigSmallFramework), nameof(SyncedSetStyle));
            MpCompat.harmony.Patch(clearAll, prefix: new HarmonyMethod(typeof(BigSmallFramework), nameof(PreClearAll)));

            var setStyleDef = AccessTools.DeclaredMethod(typeof(ThingStyleHelper), nameof(ThingStyleHelper.SetStyleDef));
            var styleLambdas = windowType.GetNestedTypes(AccessTools.all)
                .SelectMany(t => t.GetDeclaredMethods())
                .Where(m => m.Name.Contains("b__") && PatchProcessor.ReadMethodBody(m).Any(x => Equals(x.Value, setStyleDef)))
                .ToList();
            foreach (var lambda in styleLambdas)
            {
                var type = lambda.DeclaringType;
                var thing = AccessTools.GetDeclaredFields(type).FirstOrDefault(f => f.FieldType == typeof(Thing));
                var locals = thing != null ? null : AccessTools.GetDeclaredFields(type).FirstOrDefault(f => f.Name.StartsWith("CS$<>8__locals"));
                var style = AccessTools.GetDeclaredFields(type).FirstOrDefault(f => f.FieldType == typeof(ThingStyleDef));
                if (thing == null && locals != null)
                    thing = AccessTools.GetDeclaredFields(locals.FieldType).FirstOrDefault(f => f.FieldType == typeof(Thing));
                if (thing == null)
                {
                    Log.Warning($"MPCompat :: BigSmallFramework - no Thing field for EditPawnWindow style option {type.Name}::{lambda.Name}, it stays unsynced");
                    continue;
                }

                styleLambdaFields[type] = (thing, locals, style);
                MpCompat.harmony.Patch(lambda, prefix: new HarmonyMethod(typeof(BigSmallFramework), nameof(PreStyleOption)));
            }
            if (styleLambdas.Count != 2)
                Log.Warning($"MPCompat :: BigSmallFramework - expected 2 EditPawnWindow style options, found {styleLambdas.Count}");

            colorableFields =
            [
                MP.RegisterSyncField(typeof(CompColorable), "color").SetBufferChanges().PostApply(NotifyColorChanged),
                MP.RegisterSyncField(typeof(CompColorable), "active").PostApply(NotifyColorChanged),
                MP.RegisterSyncField(typeof(CompColorable), "desiredColor"),
            ];
            storyColorFields =
            [
                MP.RegisterSyncField(typeof(Pawn_StoryTracker), nameof(Pawn_StoryTracker.skinColorOverride)).SetBufferChanges().PostApply(StoryGraphicsDirty),
                MP.RegisterSyncField(typeof(Pawn_StoryTracker), "hairColor").SetBufferChanges().PostApply(StoryGraphicsDirty),
            ];
            MpCompat.harmony.Patch(doWindowContents,
                prefix: new HarmonyMethod(typeof(BigSmallFramework), nameof(PreEditWindowContents)),
                finalizer: new HarmonyMethod(typeof(BigSmallFramework), nameof(FinalizeEditWindowContents)));
        }

        private static void NotifyColorChanged(object comp, object _) => (comp as ThingComp)?.parent?.Notify_ColorChanged();

        private static void StoryGraphicsDirty(object story, object _) => (story as Pawn_StoryTracker)?.pawn?.Drawer?.renderer?.SetAllGraphicsDirty();

        private static void PreEditWindowContents(Window __instance, ref bool __state)
        {
            if (!MP.IsInMultiplayer)
                return;

            MP.WatchBegin();
            __state = true;
            if (editWindowThingField.GetValue(__instance) is Pawn { story: { } story })
            {
                foreach (var field in storyColorFields)
                    field.Watch(story);
            }

            if (editWindowThingsField.GetValue(__instance) is IDictionary things)
            {
                foreach (var key in things.Keys)
                {
                    if (key is ThingWithComps thing && thing.GetComp<CompColorable>() is { } comp)
                    {
                        foreach (var field in colorableFields)
                            field.Watch(comp);
                    }
                }
            }
        }

        private static Exception FinalizeEditWindowContents(Exception __exception, bool __state)
        {
            if (__state)
                MP.WatchEnd();
            return __exception;
        }

        private static bool PreClearAll(Window __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            SyncedClearAll(editWindowThingField.GetValue(__instance) as Thing);
            return false;
        }

        private static void SyncedClearAll(Thing thing)
        {
            if (thing is Pawn pawn)
            {
                if (pawn.apparel != null)
                {
                    foreach (var apparel in pawn.apparel.WornApparel)
                        customGraphicReplace.Invoke(null, [apparel, null]);
                }

                customGraphicReplace.Invoke(null, [thing, null]);
                pawn.Drawer?.renderer?.SetAllGraphicsDirty();
            }
            else
            {
                customGraphicReplace.Invoke(null, [thing, null]);
            }
        }

        private static bool PreStyleOption(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || !styleLambdaFields.TryGetValue(__instance.GetType(), out var fields))
                return true;

            var holder = fields.locals == null ? __instance : fields.locals.GetValue(__instance);
            var thing = holder == null ? null : fields.thing.GetValue(holder) as Thing;
            if (thing == null)
                return true;

            SyncedSetStyle(thing, fields.style?.GetValue(__instance) as ThingStyleDef);
            return false;
        }

        private static void SyncedSetStyle(Thing thing, ThingStyleDef style)
        {
            if (thing == null)
                return;
            thing.SetStyleDef(style);
            if (thing is Apparel { Wearer: { } wearer })
                wearer.Drawer?.renderer?.SetAllGraphicsDirty();
        }

        #endregion

        #region Android charger float menu

        // "Use android charger" (Building_AndroidCharger.GetFloatMenuOptions, ordinal 0) reserves the charger for the
        // made job and then calls TryTakeOrderedJob. Multiplayer syncs only TryTakeOrderedJob, so the reservation
        // was made on the clicking peer alone, for a job object that never starts there either (the synced call
        // runs a deserialised copy). That reservation is saved and stays until the pawn despawns: on that peer the
        // charger counted as taken (JobGiver_UseCharger's CanReserve for other chargeable pawns), on the others it
        // did not. In MP the interface reservation is skipped; JobDriver_UseCharger.TryMakePreToilReservations
        // reserves the charger for the synced job on every peer.
        private static void PatchChargerReservation()
        {
            var chargerType = AccessTools.TypeByName("BigAndSmall.Building_AndroidCharger");
            var lambda = chargerType == null ? null : MpMethodUtil.GetLambda(chargerType, "GetFloatMenuOptions", lambdaOrdinal: 0);
            if (lambda == null)
            {
                Log.Warning("MPCompat :: BigSmallFramework - could not find the Building_AndroidCharger float menu action, its charger reservation stays unsynced");
                return;
            }

            MpCompat.harmony.Patch(lambda, transpiler: new HarmonyMethod(typeof(BigSmallFramework), nameof(ReplaceChargerReserve)));
        }

        private static IEnumerable<CodeInstruction> ReplaceChargerReserve(IEnumerable<CodeInstruction> instr, MethodBase original)
            => instr.ReplaceMethod(
                AccessTools.DeclaredMethod(typeof(ReservationUtility), nameof(ReservationUtility.Reserve)),
                AccessTools.DeclaredMethod(typeof(BigSmallFramework), nameof(ReserveOutsideInterface)),
                original,
                expectedReplacements: 1);

        private static bool ReserveOutsideInterface(Pawn p, LocalTargetInfo target, Job job, int maxPawns, int stackCount,
            ReservationLayerDef layer, bool errorOnFailed, bool ignoreOtherReservations)
        {
            if (MP.IsInMultiplayer && MP.InInterface)
                return true;

            return p.Reserve(target, job, maxPawns, stackCount, layer, errorOnFailed, ignoreOtherReservations);
        }

        #endregion
    }
}
