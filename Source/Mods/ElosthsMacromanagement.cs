using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Elosth's Macromanagement by Elosth</summary>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3737251173"/>
[MpCompatFor("elosth.macromanagement")]
public class ElosthsMacromanagement
{
    private static Type taskManagerType;
    private static Type gameComponentType;
    private static FieldInfo gameComponentTaskManagerField;

    private static AccessTools.FieldRef<object, string> specUniqueIdField;
    private static MethodInfo specConstructGuiMethod;
    private static Type contextListType;

    private static FieldInfo taskManagerIndexField;
    private static FieldInfo indexBySpecField;
    private static FieldInfo taskManagerToAddField;
    private static FieldInfo taskManagerToRemoveField;
    private static MethodInfo taskSpecGetter;
    private static MethodInfo taskContextGetter;

    private static MethodInfo orderPausingMethod;
    private static MethodInfo cancelPausingMethod;
    private static MethodInfo orderResumingMethod;
    private static MethodInfo cancelResumingMethod;
    private static MethodInfo orderRemovalSpecMethod;
    private static MethodInfo orderRemovalContextMethod;
    private static MethodInfo cancelRemovalSpecMethod;
    private static MethodInfo reconstructQueueMethod;
    private static MethodInfo guiSpecGetter;
    private static MethodInfo guiExecuteMethod;
    private static MethodInfo guiExecuteContextMethod;

    public ElosthsMacromanagement(ModContentPack mod)
    {
        taskManagerType = AccessTools.TypeByName("Elosth.Macromanagement.TaskManager");
        gameComponentType = AccessTools.TypeByName("Elosth.Macromanagement.GameComponent_Macromanagement");
        var specType = AccessTools.TypeByName("Elosth.Macromanagement.ATaskSpec");
        var taskType = AccessTools.TypeByName("Elosth.Macromanagement.ATask");
        var contextType = AccessTools.TypeByName("Elosth.Macromanagement.ATaskContext");
        var guiType = AccessTools.TypeByName("Elosth.Macromanagement.ATaskGUI");

        if (taskManagerType == null || gameComponentType == null || specType == null || taskType == null || contextType == null || guiType == null)
        {
            Log.Warning("MPCompat :: Elosth's Macromanagement - could not find the task types, skipping");
            return;
        }

        gameComponentTaskManagerField = AccessTools.DeclaredField(gameComponentType, "taskManager");
        specUniqueIdField = AccessTools.FieldRefAccess<string>(specType, "uniqueId");
        contextListType = typeof(List<>).MakeGenericType(contextType);
        specConstructGuiMethod = AccessTools.Method(specType, "ConstructGUI", new[] { taskManagerType, contextListType });

        taskManagerIndexField = AccessTools.DeclaredField(taskManagerType, "index");
        indexBySpecField = AccessTools.DeclaredField(AccessTools.Inner(taskManagerType, "Index"), "BySpec");
        taskManagerToAddField = AccessTools.DeclaredField(taskManagerType, "toAdd");
        taskManagerToRemoveField = AccessTools.DeclaredField(taskManagerType, "toRemove");
        taskSpecGetter = AccessTools.PropertyGetter(taskType, "Spec");
        taskContextGetter = AccessTools.PropertyGetter(taskType, "Context");

        orderPausingMethod = AccessTools.DeclaredMethod(taskManagerType, "OrderPausing", new[] { specType });
        cancelPausingMethod = AccessTools.DeclaredMethod(taskManagerType, "CancelPausing", new[] { specType });
        orderResumingMethod = AccessTools.DeclaredMethod(taskManagerType, "OrderResuming", new[] { specType });
        cancelResumingMethod = AccessTools.DeclaredMethod(taskManagerType, "CancelResuming", new[] { specType });
        orderRemovalSpecMethod = AccessTools.DeclaredMethod(taskManagerType, "OrderRemoval", new[] { specType });
        orderRemovalContextMethod = AccessTools.DeclaredMethod(taskManagerType, "OrderRemoval", new[] { specType, contextType });
        cancelRemovalSpecMethod = AccessTools.DeclaredMethod(taskManagerType, "CancelRemoval", new[] { specType });
        reconstructQueueMethod = AccessTools.DeclaredMethod(taskManagerType, "ReconstructQueue");
        guiSpecGetter = AccessTools.PropertyGetter(guiType, "Spec");
        guiExecuteMethod = AccessTools.DeclaredMethod(guiType, "Execute", new[] { taskManagerType });
        guiExecuteContextMethod = AccessTools.DeclaredMethod(guiType, "ExecuteContext", new[] { taskManagerType, contextType });

        MP.RegisterSyncWorker<object>(SyncTaskManager, taskManagerType, shouldConstruct: false);
        var orderAddingMethod = AccessTools.DeclaredMethod(taskManagerType, "OrderAdding", new[] { taskType });
        MP.RegisterSyncMethod(orderAddingMethod).ExposeParameter(0);

        foreach (var name in new[]
                 {
                     nameof(SyncedOrderPausing), nameof(SyncedCancelPausing), nameof(SyncedOrderResuming),
                     nameof(SyncedCancelResuming), nameof(SyncedOrderRemovalSpec), nameof(SyncedCancelRemovalSpec),
                     nameof(SyncedOrderRemovalContext), nameof(SyncedCancelRemovalContext), nameof(SyncedCancelAdding),
                     nameof(SyncedExecuteSpec), nameof(SyncedExecuteContext), nameof(SyncedReconstructQueue),
                     nameof(SyncedSetSpec), nameof(SyncedSetMoralGuideContext),
                     nameof(SyncedExecuteTask), nameof(SyncedSetHemogenSuspended),
                 })
            MP.RegisterSyncMethod(typeof(ElosthsMacromanagement), name);

        // The main tab's "suspend cleaning before action for two hours" / "resume" float-menu options (offered when
        // a CleanBefore* sub-mod is active) set the component's suspension tick on the clicking peer only, while the
        // CleanBefore* MakeNewToils patches read CanCleanBeforeJob in simulation (clean-first toils on one peer).
        foreach (var name in new[] { "SuspendCleaningBeforeJobForTwoHours", "ResumeCleaningBeforeJob" })
        {
            var method = AccessTools.DeclaredMethod(gameComponentType, name, Type.EmptyTypes);
            if (method == null)
                Log.Warning($"MPCompat :: Elosth's Macromanagement - could not find GameComponent_Macromanagement.{name}, it stays unsynced");
            else
                MP.RegisterSyncMethod(method);
        }

        var self = typeof(ElosthsMacromanagement);
        LongEventHandler.ExecuteWhenFinished(() =>
        {
            // Every task saves its spec with Scribe_References, and Multiplayer resolves the references
            // of an exposed parameter only against its shared cross-refs (things, maps, factions...),
            // which never hold a task spec. The synced task therefore arrives with a null spec on every
            // client. Keep the spec's load id while the task is read, and re-link it when the synced
            // OrderAdding runs: to the existing spec with that id, or to a new default spec of the
            // task's spec type carrying that id (a new task's spec is always default-constructed).
            var unavailableSubMods = UnavailableSubModNamespaces();

            foreach (var type in taskType.AllSubclassesNonAbstract().Where(t => !unavailableSubMods.Contains(t.Namespace)))
            {
                var exposeData = AccessTools.DeclaredMethod(type, "ExposeData");
                if (exposeData != null)
                    MpCompat.harmony.Patch(exposeData, prefix: new HarmonyMethod(typeof(ElosthsMacromanagement), nameof(PreTaskExposeData)));
            }

            MpCompat.harmony.Patch(orderAddingMethod, prefix: new HarmonyMethod(typeof(ElosthsMacromanagement), nameof(PreOrderAdding)));

            PatchSpecOrder(orderPausingMethod, nameof(PreOrderPausing));
            PatchSpecOrder(cancelPausingMethod, nameof(PreCancelPausing));
            PatchSpecOrder(orderResumingMethod, nameof(PreOrderResuming));
            PatchSpecOrder(cancelResumingMethod, nameof(PreCancelResuming));
            PatchSpecOrder(orderRemovalSpecMethod, nameof(PreOrderRemovalSpec));
            PatchSpecOrder(cancelRemovalSpecMethod, nameof(PreCancelRemovalSpec));
            PatchSpecOrder(orderRemovalContextMethod, nameof(PreOrderRemovalContext));
            PatchSpecOrder(AccessTools.DeclaredMethod(taskManagerType, "OrderRemoval", new[] { taskType }), nameof(PreOrderRemovalTask));
            PatchSpecOrder(AccessTools.DeclaredMethod(taskManagerType, "CancelRemoval", new[] { specType, typeof(Predicate<>).MakeGenericType(contextType) }), nameof(PreCancelRemovalPredicate));
            PatchSpecOrder(AccessTools.DeclaredMethod(taskManagerType, "CancelAdding"), nameof(PreCancelAdding));
            PatchSpecOrder(reconstructQueueMethod, nameof(PreReconstructQueue));

            foreach (var type in guiType.AllSubclassesNonAbstract().Where(t => !unavailableSubMods.Contains(t.Namespace)).Concat(new[] { guiType }))
            {
                var execute = AccessTools.DeclaredMethod(type, "Execute", new[] { taskManagerType });
                if (execute != null)
                    PatchSpecOrder(execute, nameof(PreGuiExecute));
            }

            PatchSpecOrder(guiExecuteContextMethod, nameof(PreGuiExecuteContext));

            PatchRitualDialogs(unavailableSubMods);
            PatchSpecEdits(specType, unavailableSubMods);
            PatchDirectTaskActions(taskType, unavailableSubMods);
        });

        void PatchSpecOrder(MethodBase method, string prefixName)
        {
            if (method != null)
                MpCompat.harmony.Patch(method, prefix: new HarmonyMethod(self, prefixName));
        }
    }

    // UseMoralGuideAbilities (conversion ritual) and BeginTribalGathering start their ritual from the task tick by
    // building the vanilla Dialog_BeginRitual, adding it to the window stack (PostOpen fills the role assignments),
    // reading its predicted quality and pressing accept. In MP, Multiplayer's WindowStack.Add prefix turns a ritual
    // dialog added in simulation into a map RitualSession and does not open it, and its PostOpen prefix skips PostOpen
    // outside commands: the assignments stayed empty, the ritual never started, and the leftover session made every
    // other ritual on that map fail with "another ritual in progress". In MP simulation the dialog is not added;
    // PostOpen's assignment fill runs directly, the same on every peer.
    private static void PatchRitualDialogs(HashSet<string> unavailableSubMods)
    {
        foreach (var typeName in new[]
                 {
                     "Elosth.Macromanagement.UseMoralGuideAbilities.Task",
                     "Elosth.Macromanagement.BeginTribalGathering.Task",
                 })
        {
            var type = AccessTools.TypeByName(typeName);
            if (type == null || unavailableSubMods.Contains(type.Namespace))
                continue;

            var startRitual = AccessTools.GetDeclaredMethods(type).FirstOrDefault(m => m.Name.Contains("g__StartRitual"));
            if (startRitual == null)
                Log.Warning($"MPCompat :: Elosth's Macromanagement - could not find {typeName}'s StartRitual, its automatic ritual stays a stuck MP ritual session");
            else
                MpCompat.harmony.Patch(startRitual, transpiler: new HarmonyMethod(typeof(ElosthsMacromanagement), nameof(ReplaceRitualWindowAdd)));
        }
    }

    private static IEnumerable<CodeInstruction> ReplaceRitualWindowAdd(IEnumerable<CodeInstruction> instr)
        => instr.ReplaceMethod(
            AccessTools.DeclaredMethod(typeof(WindowStack), nameof(WindowStack.Add)),
            AccessTools.DeclaredMethod(typeof(ElosthsMacromanagement), nameof(AddRitualDialog)),
            expectedReplacements: 1);

    private static void AddRitualDialog(WindowStack windowStack, Window window)
    {
        if (!MP.IsInMultiplayer || MP.InInterface || window is not Dialog_BeginRitual dialog)
        {
            windowStack.Add(window);
            return;
        }

        dialog.assignments.FillPawns(dialog.filter, dialog.target);
        if (dialog.outcome == null || dialog.ritual?.outcomeEffect == null)
            return;
        foreach (var comp in dialog.outcome.comps)
            comp.Notify_AssignmentsChanged(dialog.assignments, dialog.ritual.outcomeEffect.DataForComp(comp));
    }

    // Task settings (sync-lint proof ui-state): every task GUI writes its LIVE spec straight from OnGUI and from float-menu
    // and dialog callbacks - filter lists, flags, thresholds, goal (resource, amount), permit - and the moral-guide GUI
    // writes its context's ideo, convertee and ideo filter. Task.Execute reads them in the tick, so the clicking peer
    // designated, hunted, converted with other settings than everyone else. All of that runs inside the UI root's OnGUI
    // while a Macromanagement window is open: each OnGUI event compares the specs' scribed state (and the moral-guide
    // contexts) against a snapshot taken once per frame; a changed spec is restored on this peer and its new scribed state
    // sent as one synced call that loads it into the spec on every peer (nested exposables such as the goal are loaded in
    // place, so the open goal widgets keep editing the live goal).
    private static Assembly modAssembly;
    private static Type tasksMonitorType;
    private static Type moralGuideSpecType;
    private static AccessTools.FieldRef<object, Ideo> moralGuideIdeoField;
    private static AccessTools.FieldRef<object, Pawn> moralGuideConverteeField;
    private static AccessTools.FieldRef<object, bool> moralGuideFilterModeField;
    private static AccessTools.FieldRef<object, List<Ideo>> moralGuideFilterListField;

    private static readonly List<(object spec, string xml)> snapshotSpecs = new();
    private static readonly List<(object spec, object context, Ideo ideo, Pawn convertee, bool filterMode, List<Ideo> filterList, List<Ideo> filterItems)> snapshotContexts = new();
    private static bool snapshotTaken;
    private static int snapshotFrame = -1;

    private static void PatchSpecEdits(Type specType, HashSet<string> unavailableSubMods)
    {
        modAssembly = specType.Assembly;
        tasksMonitorType = AccessTools.TypeByName("Elosth.Macromanagement.Window_TasksMonitor");

        var moralSpec = AccessTools.TypeByName("Elosth.Macromanagement.UseMoralGuideAbilities.Spec");
        var moralContext = AccessTools.TypeByName("Elosth.Macromanagement.UseMoralGuideAbilities.Context");
        if (moralSpec != null && moralContext != null && !unavailableSubMods.Contains(moralSpec.Namespace))
        {
            moralGuideSpecType = moralSpec;
            moralGuideIdeoField = AccessTools.FieldRefAccess<Ideo>(moralContext, "Ideo");
            moralGuideConverteeField = AccessTools.FieldRefAccess<Pawn>(moralContext, "Convertee");
            moralGuideFilterModeField = AccessTools.FieldRefAccess<bool>(moralContext, "FilterMode");
            moralGuideFilterListField = AccessTools.FieldRefAccess<List<Ideo>>(moralContext, "FilterList");
        }

        MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(UIRoot_Play), nameof(UIRoot_Play.UIRootOnGUI)),
            prefix: new HarmonyMethod(typeof(ElosthsMacromanagement), nameof(PreUIRootOnGUI)),
            finalizer: new HarmonyMethod(typeof(ElosthsMacromanagement), nameof(FinalizeUIRootOnGUI)));
    }

    private static bool ModWindowOpen()
    {
        foreach (var window in Find.WindowStack.Windows)
        {
            var type = window.GetType();
            if (type.Assembly == modAssembly && type != tasksMonitorType)
                return true;
        }

        return false;
    }

    private static IEnumerable<object> AllSpecs(object manager)
    {
        var seen = new HashSet<object>();
        foreach (var spec in BySpec(manager).Keys)
            if (seen.Add(spec))
                yield return spec;
        foreach (var task in ToAdd(manager))
        {
            var spec = SpecOf(task);
            if (spec != null && seen.Add(spec))
                yield return spec;
        }
    }

    private static void PreUIRootOnGUI()
    {
        snapshotTaken = false;
        if (!ShouldSync() || Scribe.mode != LoadSaveMode.Inactive || Current.Game == null)
            return;
        // Every event type counts: RimBridge's synthetic clicks rewrite Event.current to MouseDown/MouseUp at the
        // control during whichever pass reaches it (often Repaint), so filtering by the UI root's event type missed
        // them (ISSUES #453). The snapshot is taken once per frame and reused by the frame's later events - simulation
        // and synced commands run in Update, between frames, and every revert below restores the snapshot state.
        if (!ModWindowOpen())
        {
            snapshotFrame = -1;
            return;
        }
        var manager = TaskManager;
        if (manager == null)
            return;

        if (snapshotFrame == Time.frameCount)
        {
            snapshotTaken = true;
            return;
        }

        snapshotSpecs.Clear();
        snapshotContexts.Clear();
        try
        {
            foreach (var spec in AllSpecs(manager))
            {
                snapshotSpecs.Add((spec, SaveExposable((IExposable)spec)));
                if (moralGuideSpecType != null && moralGuideSpecType.IsInstanceOfType(spec))
                {
                    foreach (var context in ContextsOf(manager, spec))
                    {
                        var list = moralGuideFilterListField(context);
                        snapshotContexts.Add((spec, context, moralGuideIdeoField(context), moralGuideConverteeField(context),
                            moralGuideFilterModeField(context), list, list?.ToList()));
                    }
                }
            }

            snapshotFrame = Time.frameCount;
            snapshotTaken = true;
        }
        catch (Exception e)
        {
            Log.ErrorOnce($"MPCompat :: Elosth's Macromanagement - could not snapshot the task settings, their edits are not synced: {e}", 0x4D41434D);
            snapshotSpecs.Clear();
            snapshotContexts.Clear();
            snapshotFrame = -1;
        }
    }

    private static Exception FinalizeUIRootOnGUI(Exception __exception)
    {
        if (!snapshotTaken)
            return __exception;
        snapshotTaken = false;

        try
        {
            if (Scribe.mode != LoadSaveMode.Inactive)
            {
                snapshotFrame = -1;
                return __exception;
            }

            foreach (var (spec, xml) in snapshotSpecs)
            {
                var current = SaveExposable((IExposable)spec);
                if (current == xml)
                    continue;

                SyncedSetSpec(specUniqueIdField(spec), current);
                LoadIntoExposable((IExposable)spec, xml);
                InvalidateSpecCaches(spec);
            }

            foreach (var (spec, context, ideo, convertee, filterMode, filterList, filterItems) in snapshotContexts)
            {
                var currentList = moralGuideFilterListField(context);
                if (moralGuideIdeoField(context) == ideo && moralGuideConverteeField(context) == convertee &&
                    moralGuideFilterModeField(context) == filterMode && currentList == filterList &&
                    (filterList == null || filterList.SequenceEqual(filterItems)))
                    continue;

                SyncedSetMoralGuideContext(specUniqueIdField(spec), moralGuideIdeoField(context), moralGuideConverteeField(context),
                    moralGuideFilterModeField(context), currentList?.ToList());

                moralGuideIdeoField(context) = ideo;
                moralGuideConverteeField(context) = convertee;
                moralGuideFilterModeField(context) = filterMode;
                if (filterList != null)
                {
                    filterList.Clear();
                    filterList.AddRange(filterItems);
                }
                moralGuideFilterListField(context) = filterList;
            }
        }
        catch (Exception e)
        {
            Log.ErrorOnce($"MPCompat :: Elosth's Macromanagement - could not sync a task settings edit: {e}", 0x4D41434E);
            snapshotFrame = -1;
        }

        return __exception;
    }

    private static void SyncedSetSpec(string specId, string xml)
        => WithSpec(specId, spec =>
        {
            snapshotFrame = -1;
            LoadIntoExposable((IExposable)spec, xml);
            InvalidateSpecCaches(spec);
        });

    private static void SyncedSetMoralGuideContext(string specId, Ideo ideo, Pawn convertee, bool filterMode, List<Ideo> filterList)
        => WithSpec(specId, spec =>
        {
            snapshotFrame = -1;
            if (moralGuideSpecType == null)
                return;
            var context = FindContext(TaskManager, spec, null, null);
            if (context == null)
                return;

            moralGuideIdeoField(context) = ideo;
            moralGuideConverteeField(context) = convertee;
            moralGuideFilterModeField(context) = filterMode;
            var list = moralGuideFilterListField(context);
            if (list == null)
                moralGuideFilterListField(context) = filterList ?? new List<Ideo>();
            else
            {
                list.Clear();
                if (filterList != null)
                    list.AddRange(filterList);
            }
        });

    // Task actions outside the patched GUI paths. The main tab's actions menu ("execute all map tasks on the current
    // map", "execute all pawn tasks on this pawn") calls ATask.Execute on every listed task straight from the float-menu
    // option, so designations, zone sowing/fishing switches, composter, permit and ritual use, deathrest and hemogen
    // bills ran on the clicking peer only (the per-task execute button goes through the patched ATaskGUI.Execute).
    // QueueHemogenExtraction's "suspend for a day" / "resume" buttons write the context's saved suspension tick, which
    // the task reads in the tick; contexts other than the moral guide's are not in the settings snapshot. In MP
    // interface code both are sent as synced calls naming the task by spec id, context map/pawn and its position among
    // the spec's tasks with that context.
    private static MethodInfo taskExecuteMethod;
    private static Type hemogenContextType;
    private static MethodInfo hemogenSuspendMethod;
    private static MethodInfo hemogenResumeMethod;

    private static void PatchDirectTaskActions(Type taskType, HashSet<string> unavailableSubMods)
    {
        taskExecuteMethod = AccessTools.Method(taskType, "Execute", Type.EmptyTypes);
        foreach (var type in taskType.AllSubclassesNonAbstract().Where(t => !unavailableSubMods.Contains(t.Namespace)))
        {
            var execute = AccessTools.DeclaredMethod(type, "Execute", Type.EmptyTypes);
            if (execute != null && !execute.IsAbstract)
                MpCompat.harmony.Patch(execute, prefix: new HarmonyMethod(typeof(ElosthsMacromanagement), nameof(PreTaskExecute)));
        }

        hemogenContextType = AccessTools.TypeByName("Elosth.Macromanagement.QueueHemogenExtraction.Context");
        if (hemogenContextType == null || unavailableSubMods.Contains(hemogenContextType.Namespace))
            return;
        hemogenSuspendMethod = AccessTools.DeclaredMethod(hemogenContextType, "SuspendForDay", Type.EmptyTypes);
        hemogenResumeMethod = AccessTools.DeclaredMethod(hemogenContextType, "Resume", Type.EmptyTypes);
        if (hemogenSuspendMethod == null || hemogenResumeMethod == null)
        {
            Log.Warning("MPCompat :: Elosth's Macromanagement - could not find QueueHemogenExtraction.Context.SuspendForDay/Resume, the hemogen suspension stays unsynced");
            return;
        }

        MpCompat.harmony.Patch(hemogenSuspendMethod, prefix: new HarmonyMethod(typeof(ElosthsMacromanagement), nameof(PreHemogenSuspend)));
        MpCompat.harmony.Patch(hemogenResumeMethod, prefix: new HarmonyMethod(typeof(ElosthsMacromanagement), nameof(PreHemogenResume)));
    }

    private static IEnumerable<object> TasksOf(object manager, object spec)
    {
        if (BySpec(manager)[spec] is IEnumerable tasks)
            foreach (var task in tasks)
                yield return task;

        foreach (var task in ToAdd(manager))
            if (SpecOf(task) == spec)
                yield return task;
    }

    private static bool TaskMatches(object task, Map map, Pawn pawn)
    {
        var context = ContextOf(task);
        return context == null ? map == null && pawn == null : ContextMatches(context, map, pawn);
    }

    private static bool PreTaskExecute(object __instance)
    {
        if (!ShouldSync())
            return true;

        var manager = TaskManager;
        var spec = SpecOf(__instance);
        if (manager == null || spec == null)
        {
            Log.ErrorOnce($"MPCompat :: Elosth's Macromanagement - a {__instance.GetType().FullName} executed from the interface has no spec or task manager, skipped", 0x4D41434F);
            return false;
        }

        var context = ContextOf(__instance);
        var map = context == null ? null : ContextMap(context);
        var pawn = context == null ? null : ContextPawn(context);
        var ordinal = TasksOf(manager, spec).Where(task => TaskMatches(task, map, pawn)).ToList().IndexOf(__instance);
        if (ordinal >= 0)
            SyncedExecuteTask(specUniqueIdField(spec), map, pawn, ordinal);
        return false;
    }

    private static void SyncedExecuteTask(string specId, Map map, Pawn pawn, int ordinal)
        => WithSpec(specId, spec =>
        {
            var task = TasksOf(TaskManager, spec).Where(t => TaskMatches(t, map, pawn)).ElementAtOrDefault(ordinal);
            if (task != null)
                taskExecuteMethod.Invoke(task, Array.Empty<object>());
        });

    private static bool PreHemogenSuspend(object __instance) => RedirectHemogenSuspension(__instance, true);

    private static bool PreHemogenResume(object __instance) => RedirectHemogenSuspension(__instance, false);

    private static bool RedirectHemogenSuspension(object context, bool suspend)
    {
        if (!ShouldSync())
            return true;

        var manager = TaskManager;
        var spec = manager == null ? null : AllSpecs(manager).FirstOrDefault(s => ContextsOf(manager, s).Contains(context));
        if (spec != null)
            SyncedSetHemogenSuspended(specUniqueIdField(spec), ContextMap(context), suspend);
        return false;
    }

    private static void SyncedSetHemogenSuspended(string specId, Map map, bool suspend)
        => WithSpec(specId, spec =>
        {
            var context = FindContext(TaskManager, spec, map, null);
            if (context != null && hemogenContextType.IsInstanceOfType(context))
                (suspend ? hemogenSuspendMethod : hemogenResumeMethod).Invoke(context, Array.Empty<object>());
        });

    private static void InvalidateSpecCaches(object spec)
        => AccessTools.Method(spec.GetType(), "InvalidateCaches", Type.EmptyTypes)?.Invoke(spec, Array.Empty<object>());

    private static string SaveExposable(IExposable exposable) => Scribe.saver.DebugOutputFor(exposable);

    // Loads scribed state into an existing object: only the fields its ExposeData scribes change. A nested exposable that
    // was replaced by the load (Scribe_Deep makes a new instance) is put back and loaded in place when its type matched.
    private static void LoadIntoExposable(IExposable target, string xml)
    {
        if (xml.NullOrEmpty() || Scribe.mode != LoadSaveMode.Inactive)
            return;

        var nested = new List<(FieldInfo field, object value)>();
        for (var type = target.GetType(); type != null && type != typeof(object); type = type.BaseType)
        {
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (typeof(IExposable).IsAssignableFrom(field.FieldType) && field.GetValue(target) is { } value)
                    nested.Add((field, value));
            }
        }

        var doc = new XmlDocument();
        doc.LoadXml(xml);
        try
        {
            Scribe.loader.curXmlParent = doc.DocumentElement;
            Scribe.loader.curParent = target;
            Scribe.mode = LoadSaveMode.LoadingVars;
            target.ExposeData();
            Scribe.loader.curXmlParent = null;
            Scribe.loader.curParent = null;
            Scribe.loader.curPathRelToParent = null;
            Scribe.loader.crossRefs.ResolveAllCrossReferences();
            Scribe.loader.initer.DoAllPostLoadInits();
        }
        finally
        {
            Scribe.loader.ForceStop();
        }

        foreach (var (field, oldValue) in nested)
        {
            if (field.GetValue(target) is not IExposable loaded || ReferenceEquals(loaded, oldValue) || loaded.GetType() != oldValue.GetType())
                continue;
            LoadIntoExposable((IExposable)oldValue, SaveExposable(loaded));
            field.SetValue(target, oldValue);
        }
    }

    private static HashSet<string> UnavailableSubModNamespaces()
    {
        var result = new HashSet<string>();
        var subModsType = AccessTools.TypeByName("Elosth.Macromanagement.SubMods");

        if (AccessTools.PropertyGetter(subModsType, "All")?.Invoke(null, null) is not IEnumerable subMods)
        {
            Log.Warning("MPCompat :: Elosth's Macromanagement - could not find SubMods.All, patching the tasks of every sub-mod");
            return result;
        }

        foreach (var subMod in subMods)
        {
            if (subMod != null && !Traverse.Create(subMod).Property<bool>("Available").Value)
                result.Add(subMod.GetType().Namespace);
        }

        return result;
    }

    private static object TaskManager
    {
        get
        {
            var component = Current.Game?.GetComponent(gameComponentType);
            return component == null ? null : gameComponentTaskManagerField.GetValue(component);
        }
    }

    private static void SyncTaskManager(SyncWorker sync, ref object manager)
    {
        if (!sync.isWriting)
            manager = TaskManager;
    }

    private static IDictionary BySpec(object manager)
        => (IDictionary)indexBySpecField.GetValue(taskManagerIndexField.GetValue(manager));

    private static IEnumerable ToAdd(object manager) => (IEnumerable)taskManagerToAddField.GetValue(manager);

    private static IDictionary ToRemove(object manager) => (IDictionary)taskManagerToRemoveField.GetValue(manager);

    private static object SpecOf(object task) => taskSpecGetter.Invoke(task, Array.Empty<object>());

    private static object ContextOf(object task) => taskContextGetter.Invoke(task, Array.Empty<object>());

    private static object FindSpec(string uniqueId)
    {
        var manager = TaskManager;
        if (manager == null || uniqueId == null)
            return null;

        foreach (var spec in BySpec(manager).Keys)
        {
            if (specUniqueIdField(spec) == uniqueId)
                return spec;
        }

        foreach (var task in ToAdd(manager))
        {
            var spec = SpecOf(task);
            if (specUniqueIdField(spec) == uniqueId)
                return spec;
        }

        return null;
    }

    private static Map ContextMap(object context)
        => AccessTools.DeclaredField(context.GetType(), "Map")?.GetValue(context) as Map
           ?? AccessTools.Field(context.GetType(), "Map")?.GetValue(context) as Map;

    private static Pawn ContextPawn(object context)
        => AccessTools.DeclaredField(context.GetType(), "Pawn")?.GetValue(context) as Pawn
           ?? AccessTools.Field(context.GetType(), "Pawn")?.GetValue(context) as Pawn;

    private static bool ContextMatches(object context, Map map, Pawn pawn)
        => context != null && ContextMap(context) == map && ContextPawn(context) == pawn;

    private static IEnumerable<object> ContextsOf(object manager, object spec)
    {
        if (BySpec(manager)[spec] is IEnumerable tasks)
            foreach (var task in tasks)
                yield return ContextOf(task);

        foreach (var task in ToAdd(manager))
            if (SpecOf(task) == spec)
                yield return ContextOf(task);
    }

    private static object FindContext(object manager, object spec, Map map, Pawn pawn)
        => ContextsOf(manager, spec).FirstOrDefault(context => ContextMatches(context, map, pawn));

    private static bool ShouldSync() => MP.IsInMultiplayer && MP.InInterface;

    private static readonly ConditionalWeakTable<object, string> pendingSpecIds = new();

    private static void PreTaskExposeData(object __instance)
    {
        if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.LoadingVars)
            return;

        var id = Scribe.loader.curXmlParent?["spec"]?.InnerText;
        if (id.NullOrEmpty() || id == "null")
            return;

        pendingSpecIds.Remove(__instance);
        pendingSpecIds.Add(__instance, id);
    }

    private static void PreOrderAdding(object __0)
    {
        if (__0 == null || !MP.IsInMultiplayer || !MP.IsExecutingSyncCommand)
            return;
        if (!pendingSpecIds.TryGetValue(__0, out var id))
            return;

        pendingSpecIds.Remove(__0);
        snapshotFrame = -1;
        if (SpecOf(__0) != null)
            return;

        var specField = AccessTools.Field(__0.GetType(), "spec");
        if (specField == null)
        {
            Log.Warning($"MPCompat :: Elosth's Macromanagement - {__0.GetType().FullName} has no spec field, the synced task stays without a spec");
            return;
        }

        var spec = FindSpec(id);
        if (spec == null)
        {
            spec = Activator.CreateInstance(specField.FieldType);
            specUniqueIdField(spec) = id;
        }

        specField.SetValue(__0, spec);
    }

    private static bool PreOrderPausing(object[] __args) => Redirect(__args, SyncedOrderPausing);

    private static bool PreCancelPausing(object[] __args) => Redirect(__args, SyncedCancelPausing);

    private static bool PreOrderResuming(object[] __args) => Redirect(__args, SyncedOrderResuming);

    private static bool PreCancelResuming(object[] __args) => Redirect(__args, SyncedCancelResuming);

    private static bool PreOrderRemovalSpec(object[] __args) => Redirect(__args, SyncedOrderRemovalSpec);

    private static bool PreCancelRemovalSpec(object[] __args) => Redirect(__args, SyncedCancelRemovalSpec);

    private static bool PreReconstructQueue()
    {
        if (!ShouldSync())
            return true;

        SyncedReconstructQueue();
        return false;
    }

    private static bool Redirect(object[] args, Action<string> synced)
    {
        if (!ShouldSync())
            return true;

        synced(specUniqueIdField(args[0]));
        return false;
    }

    private static bool PreOrderRemovalContext(object[] __args)
    {
        if (!ShouldSync())
            return true;

        var context = __args[1];
        SyncedOrderRemovalContext(specUniqueIdField(__args[0]), ContextMap(context), ContextPawn(context));
        return false;
    }

    private static bool PreOrderRemovalTask(object[] __args)
    {
        if (!ShouldSync())
            return true;

        var task = __args[0];
        var context = ContextOf(task);
        SyncedOrderRemovalContext(specUniqueIdField(SpecOf(task)), ContextMap(context), ContextPawn(context));
        return false;
    }

    private static bool PreCancelRemovalPredicate(object __instance, object[] __args)
    {
        if (!ShouldSync())
            return true;

        var spec = __args[0];
        var predicate = (Delegate)__args[1];

        if (ToRemove(__instance)[spec] is IEnumerable contexts)
        {
            foreach (var context in contexts.Cast<object>().ToList())
            {
                if ((bool)predicate.DynamicInvoke(context))
                    SyncedCancelRemovalContext(specUniqueIdField(spec), ContextMap(context), ContextPawn(context));
            }
        }

        return false;
    }

    private static bool PreCancelAdding(object __instance, object[] __args)
    {
        if (!ShouldSync())
            return true;

        var predicate = (Delegate)__args[0];

        foreach (var task in ToAdd(__instance).Cast<object>().ToList())
        {
            if (!(bool)predicate.DynamicInvoke(task))
                continue;

            var context = ContextOf(task);
            SyncedCancelAdding(specUniqueIdField(SpecOf(task)), ContextMap(context), ContextPawn(context));
        }

        return false;
    }

    private static bool PreGuiExecute(object __instance, object[] __args)
    {
        if (!ShouldSync())
            return true;

        SyncedExecuteSpec(specUniqueIdField(SpecOfGui(__instance)));
        return false;
    }

    private static object SpecOfGui(object gui) => guiSpecGetter.Invoke(gui, Array.Empty<object>());

    private static bool PreGuiExecuteContext(object __instance, object[] __args)
    {
        if (!ShouldSync())
            return true;

        var context = __args[1];
        SyncedExecuteContext(specUniqueIdField(SpecOfGui(__instance)), ContextMap(context), ContextPawn(context));
        return false;
    }

    private static void InvokeOnManager(MethodInfo method, params object[] args)
    {
        var manager = TaskManager;
        if (manager != null)
            method.Invoke(manager, args);
    }

    private static void SyncedOrderPausing(string specId) => WithSpec(specId, spec => InvokeOnManager(orderPausingMethod, spec));

    private static void SyncedCancelPausing(string specId) => WithSpec(specId, spec => InvokeOnManager(cancelPausingMethod, spec));

    private static void SyncedOrderResuming(string specId) => WithSpec(specId, spec => InvokeOnManager(orderResumingMethod, spec));

    private static void SyncedCancelResuming(string specId) => WithSpec(specId, spec => InvokeOnManager(cancelResumingMethod, spec));

    private static void SyncedOrderRemovalSpec(string specId) => WithSpec(specId, spec => InvokeOnManager(orderRemovalSpecMethod, spec));

    private static void SyncedCancelRemovalSpec(string specId) => WithSpec(specId, spec => InvokeOnManager(cancelRemovalSpecMethod, spec));

    private static void SyncedReconstructQueue() => InvokeOnManager(reconstructQueueMethod);

    private static void SyncedOrderRemovalContext(string specId, Map map, Pawn pawn)
        => WithSpec(specId, spec =>
        {
            var manager = TaskManager;
            var context = FindContext(manager, spec, map, pawn);
            if (context != null)
                orderRemovalContextMethod.Invoke(manager, new[] { spec, context });
        });

    private static void SyncedCancelRemovalContext(string specId, Map map, Pawn pawn)
        => WithSpec(specId, spec =>
        {
            var manager = TaskManager;
            if (!(ToRemove(manager)[spec] is object set))
                return;

            var remove = AccessTools.Method(set.GetType(), "Remove");
            var count = AccessTools.PropertyGetter(set.GetType(), "Count");

            foreach (var context in ((IEnumerable)set).Cast<object>().ToList())
            {
                if (ContextMatches(context, map, pawn))
                    remove.Invoke(set, new[] { context });
            }

            if ((int)count.Invoke(set, Array.Empty<object>()) == 0)
                ToRemove(manager).Remove(spec);
        });

    private static void SyncedCancelAdding(string specId, Map map, Pawn pawn)
        => WithSpec(specId, spec =>
        {
            var manager = TaskManager;
            var toAdd = taskManagerToAddField.GetValue(manager);
            var remove = AccessTools.Method(toAdd.GetType(), "Remove");

            foreach (var task in ((IEnumerable)toAdd).Cast<object>().ToList())
            {
                if (SpecOf(task) == spec && ContextMatches(ContextOf(task), map, pawn))
                    remove.Invoke(toAdd, new[] { task });
            }
        });

    private static void SyncedExecuteSpec(string specId)
        => WithSpec(specId, spec =>
        {
            var gui = ConstructGui(spec);
            if (gui != null)
                guiExecuteMethod.Invoke(gui, new[] { TaskManager });
        });

    private static void SyncedExecuteContext(string specId, Map map, Pawn pawn)
        => WithSpec(specId, spec =>
        {
            var manager = TaskManager;
            var context = FindContext(manager, spec, map, pawn);
            var gui = ConstructGui(spec);
            if (gui != null && context != null)
                guiExecuteContextMethod.Invoke(gui, new[] { manager, context });
        });

    private static object ConstructGui(object spec)
    {
        var manager = TaskManager;
        var contexts = (IList)Activator.CreateInstance(contextListType);
        foreach (var context in ContextsOf(manager, spec))
            contexts.Add(context);

        return specConstructGuiMethod.Invoke(spec, new object[] { manager, contexts });
    }

    private static void WithSpec(string specId, Action<object> action)
    {
        var spec = FindSpec(specId);
        if (spec != null)
            action(spec);
    }
}
