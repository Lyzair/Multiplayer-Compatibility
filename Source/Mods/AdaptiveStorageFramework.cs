using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Adaptive Storage Framework by bbradson</summary>
    /// <remarks>
    /// The mod syncs its own contents-tab drop (EjectThing, [SyncMethod]) and the dev "add stack" gizmo. Not covered
    /// there: the contents tab's slot limit slider (CurrentSlotLimit set in the interface) and the renderer's error
    /// recovery, which rebuilds the stored-things collection from the draw. Both are routed through synced commands.
    /// </remarks>
    /// <see href="https://github.com/bbradson/Adaptive-Storage-Framework"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3033901359"/>
    [MpCompatFor("adaptive.storage.framework")]
    class AdaptiveStorageFramework
    {
        private static readonly MethodInfo IsInMainThreadGetter
            = AccessTools.PropertyGetter(typeof(UnityData), nameof(UnityData.IsInMainThread));

        private static Type thingClassType;
        private static FastInvokeHandler slotLimitSetter;
        private static FastInvokeHandler initializeStoredThings;
        private static FastInvokeHandler initializeStoredThingGraphics;
        private static FastInvokeHandler rendererGetter;
        private static FastInvokeHandler rendererParentGetter;

        public AdaptiveStorageFramework(ModContentPack mod)
        {
            // AS's ThingExtensions cctor reads DefDatabase<ThingDef>
            LongEventHandler.ExecuteWhenFinished(() =>
            {
                MpCompatPatchLoader.LoadPatch(this);
                SetUpSlotLimit();
                SetUpRenderRecovery();
            });
        }

        // Mirrors bbradson/Adaptive-Storage-Framework#30
        [MpCompatTranspiler("AdaptiveStorage.StorageRenderer", "SetPrintDataDirty")]
        private static IEnumerable<CodeInstruction> SetPrintDataDirty_Transpiler(IEnumerable<CodeInstruction> insts)
        {
            foreach (var inst in insts)
            {
                if (inst.Calls(IsInMainThreadGetter))
                    yield return new CodeInstruction(OpCodes.Call,
                        AccessTools.Method(typeof(AdaptiveStorageFramework), nameof(IsInMainThreadAndNotMp)));
                else
                    yield return inst;
            }
        }

        private static bool IsInMainThreadAndNotMp() => UnityData.IsInMainThread && !MP.enabled;

        #region Slot limit slider

        // ContentsITab.TryDrawSlider (the "Contents" tab of a single selected storage) writes
        // ThingClass.CurrentSlotLimit directly from the slider: the limit (and with it the per-cell item caps,
        // AnyFreeSlots and every haul destination decision) changed on the dragging player's peer only. While the
        // slider draws, the setter becomes a synced command instead; a value already sent for that storage is not
        // sent again while the command is in flight (the slider reports it every frame until the limit changes).

        private static int sliderDepth;
        private static Thing lastSentStorage;
        private static int lastSentLimit;

        private static void SetUpSlotLimit()
        {
            thingClassType = AccessTools.TypeByName("AdaptiveStorage.ThingClass");
            var contentsTab = AccessTools.TypeByName("AdaptiveStorage.ContentsITab");
            var slider = contentsTab == null ? null : AccessTools.DeclaredMethod(contentsTab, "TryDrawSlider");
            var setter = thingClassType == null ? null : AccessTools.DeclaredPropertySetter(thingClassType, "CurrentSlotLimit");
            if (slider == null || setter == null)
            {
                Log.Warning("MPCompat :: Adaptive Storage Framework - could not find ContentsITab.TryDrawSlider or ThingClass.CurrentSlotLimit, the slot limit slider is not synced");
                return;
            }

            slotLimitSetter = MethodInvoker.GetHandler(setter);
            var self = typeof(AdaptiveStorageFramework);
            MpCompat.harmony.Patch(slider,
                prefix: new HarmonyMethod(self, nameof(EnterSlider)),
                finalizer: new HarmonyMethod(self, nameof(ExitSlider)));
            MpCompat.harmony.Patch(setter, prefix: new HarmonyMethod(self, nameof(PreSetSlotLimit)));
            MP.RegisterSyncMethod(self, nameof(SyncedSetSlotLimit));
        }

        private static void EnterSlider() => sliderDepth++;

        private static Exception ExitSlider(Exception __exception)
        {
            if (sliderDepth > 0)
                sliderDepth--;
            return __exception;
        }

        private static bool PreSetSlotLimit(Thing __instance, int value)
        {
            if (sliderDepth == 0 || !MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (__instance != lastSentStorage || value != lastSentLimit)
            {
                lastSentStorage = __instance;
                lastSentLimit = value;
                SyncedSetSlotLimit(__instance, value);
            }

            return false;
        }

        private static void SyncedSetSlotLimit(Thing storage, int value)
        {
            if (storage == null || storage.Destroyed || !thingClassType.IsInstanceOfType(storage))
                return;
            slotLimitSetter(storage, value);
            lastSentStorage = null;
        }

        #endregion

        #region Render error recovery

        // StorageRenderer.TryGetItemGraphicFor calls FailureGettingItemGraphicAtPosition when a stored item has no
        // storage position in the building's collection (a thing moved without the storage noticing). The recovery
        // rebuilds ThingClass's stored-things collection (order, cell assignment, free slots - simulation state read
        // by hauling) - and it ran from the draw, i.e. only on peers that had the building on screen. In MP interface
        // code the recovery is sent as a synced command (once per building per 60 ticks), so every peer rebuilds the
        // collection in the same tick; the draw skips the item for that frame.

        private static readonly Dictionary<int, int> lastRecoveryTick = new();

        private static void SetUpRenderRecovery()
        {
            var renderer = AccessTools.TypeByName("AdaptiveStorage.StorageRenderer");
            var failure = renderer == null ? null : AccessTools.DeclaredMethod(renderer, "FailureGettingItemGraphicAtPosition");
            var parent = renderer == null ? null : AccessTools.DeclaredPropertyGetter(renderer, "Parent");
            var initGraphics = renderer == null ? null : AccessTools.DeclaredMethod(renderer, "InitializeStoredThingGraphics");
            var initThings = thingClassType == null ? null : AccessTools.DeclaredMethod(thingClassType, "InitializeStoredThings");
            var rendererProp = thingClassType == null ? null : AccessTools.DeclaredPropertyGetter(thingClassType, "Renderer");
            if (failure == null || parent == null || initGraphics == null || initThings == null || rendererProp == null)
            {
                Log.Warning("MPCompat :: Adaptive Storage Framework - could not find the StorageRenderer recovery members, the render error recovery stays local");
                return;
            }

            rendererParentGetter = MethodInvoker.GetHandler(parent);
            initializeStoredThingGraphics = MethodInvoker.GetHandler(initGraphics);
            initializeStoredThings = MethodInvoker.GetHandler(initThings);
            rendererGetter = MethodInvoker.GetHandler(rendererProp);
            var self = typeof(AdaptiveStorageFramework);
            MpCompat.harmony.Patch(failure, prefix: new HarmonyMethod(self, nameof(PreRenderFailure)));
            MP.RegisterSyncMethod(self, nameof(SyncedRecoverStoredThings));
        }

        private static bool PreRenderFailure(object __instance, Thing thing)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (rendererParentGetter(__instance) is Thing { Spawned: true } storage)
            {
                var tick = Find.TickManager?.TicksGame ?? 0;
                if (!lastRecoveryTick.TryGetValue(storage.thingIDNumber, out var last) || tick < last || tick - last >= 60)
                {
                    lastRecoveryTick[storage.thingIDNumber] = tick;
                    Log.Warning($"MPCompat :: Adaptive Storage Framework - {storage} could not place stored item {thing} for rendering, " +
                                "rebuilding its stored things on every peer");
                    SyncedRecoverStoredThings(storage);
                }
            }

            return false;
        }

        private static void SyncedRecoverStoredThings(Thing storage)
        {
            if (storage is not { Spawned: true } || !thingClassType.IsInstanceOfType(storage))
                return;
            initializeStoredThings(storage);
            if (rendererGetter(storage) is { } renderer)
                initializeStoredThingGraphics(renderer);
        }

        #endregion
    }
}
