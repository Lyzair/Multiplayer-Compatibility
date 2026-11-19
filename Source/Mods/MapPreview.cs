using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Map Preview (m00nl1ght.MapPreview)
    // <see href="https://github.com/m00nl1ght-dev/MapPreview"/>
    //
    // Root cause: MapSeedRerollWindow.DoWindowContents() has a confirm button that sets
    // _actSeed = element.Seed and calls Close(), which triggers SeedRerollData.Commit(tileId,
    // _actSeed) in PreClose(). This directly mutates the world's seed dictionary without sync,
    // so only the clicking client's world gets the new seed. When the map generates, all clients
    // see different terrain → immediate desync.
    //
    // Fix: Register SeedRerollData.Commit as a synced method using MP.RegisterSyncMethod (same
    // pattern as Discoveries.cs). When any client triggers Commit, MP ensures all clients execute
    // it with the same parameters, keeping world state in sync.
    [MpCompatFor("m00nl1ght.MapPreview")]
    public class MapPreview
    {
        // Seeds the reroll window wrote for its preview thumbnails, kept out of the shared SeedRerollData
        // in multiplayer. Written on the main thread, read on Map Preview's generator thread.
        private static readonly ConcurrentDictionary<int, int> PreviewSeeds = new();
        private static Func<bool> isGeneratingOnCurrentThread;

        public MapPreview(ModContentPack mod)
        {
            // SeedRerollData.Commit(int tileId, int seed) delegates to the three-parameter overload
            // and mutates _mapSeeds without sync. Registering it as a synced method ensures all
            // clients see the same seed values when any single client confirms a reroll.
            var commitMethod = AccessTools.Method("MapPreview.SeedRerollData:Commit", new[] { typeof(int), typeof(int) });
            if (commitMethod == null)
            {
                Log.Warning("MPCompat :: MapPreview - could not find SeedRerollData.Commit method, skipping");
                return;
            }

            MP.RegisterSyncMethod(commitMethod);

            // SeedRerollData.Reset(int tileId) is the other half of the same dictionary and was
            // missed. Two buttons call it: the reroll window's PreClose takes this branch whenever
            // the player leaves the window on the tile's original seed, and the world toolbar has a
            // dedicated undo button (ButtonRerollMapUndo) for it. Either one removes the entry on
            // the clicking client alone, so a tile that every client had agreed to reroll goes back
            // to its original seed for one of them - the same divergent terrain as an unsynced
            // Commit, reached from the opposite direction.
            var resetMethod = AccessTools.Method("MapPreview.SeedRerollData:Reset", new[] { typeof(int) });
            if (resetMethod == null)
            {
                Log.Warning("MPCompat :: MapPreview - could not find SeedRerollData.Reset method, the reroll undo will not be synced");
            }
            else
            {
                MP.RegisterSyncMethod(resetMethod);
            }

            PatchPreviewSeeds();
            PatchMapBeingGeneratedReaders();
            PatchHygieneOnPreviewThread();
        }

        // Dubs Bad Hygiene's MapComponent_Hygiene is one of the few map components Map Preview builds
        // for its preview map (DBH's DoTerrainChangedEffects postfix needs it per generated cell). Its
        // constructor registers itself in the static MapComponent_Hygiene.DBHComps (key: the preview
        // map's uniqueID -1) and clears the static loccachecomp; the preview map is never removed, so
        // the entry stays. And DubUtils.Hygiene(Map), called per cell on the preview thread, writes
        // loccachecomp, which the main thread reads twice per lookup (check, then return) - it can
        // return the preview map's component for a real map. All of it on the previewing peer only:
        // HygienePipeMapComp.RefreshInternetsOnTile (tick) iterates DBHComps including the stray
        // preview component, the lookup race hands simulation code the wrong component.
        //
        // In multiplayer the preview thread gets its own DBHComps dictionary and never writes
        // loccachecomp, and its Hygiene(Map) lookups read the preview map's component directly.
        private static void PatchHygieneOnPreviewThread()
        {
            var componentType = AccessTools.TypeByName("DubsBadHygiene.MapComponent_Hygiene");
            if (componentType == null) return;

            hygieneComps = AccessTools.Field(componentType, "DBHComps");
            hygieneCache = AccessTools.Field(componentType, "loccachecomp");
            var ctor = AccessTools.DeclaredConstructor(componentType, new[] { typeof(Map) });
            var lookup = AccessTools.Method("DubsBadHygiene.DubUtils:Hygiene", new[] { typeof(Map) });
            var generatingGetter = AccessTools.PropertyGetter("MapPreview.MapPreviewGenerator:IsGeneratingOnCurrentThread");

            if (hygieneComps == null || hygieneCache == null || ctor == null || lookup == null || generatingGetter == null)
            {
                Log.Warning("MPCompat :: MapPreview - could not find Dubs Bad Hygiene's map component registry, " +
                            "map previews can leave a preview component in it");
                return;
            }

            isGeneratingOnCurrentThread ??= AccessTools.MethodDelegate<Func<bool>>(generatingGetter);
            hygieneComponentType = componentType;

            MpCompat.harmony.Patch(ctor, transpiler: new HarmonyMethod(typeof(MapPreview), nameof(HygieneCtorTranspiler)));
            MpCompat.harmony.Patch(lookup, prefix: new HarmonyMethod(typeof(MapPreview), nameof(PreHygieneLookup)));
        }

        private static FieldInfo hygieneComps;
        private static FieldInfo hygieneCache;
        private static Type hygieneComponentType;

        private static bool OnPreviewThreadInMultiplayer => MP.IsInMultiplayer && isGeneratingOnCurrentThread();

        private static IEnumerable<CodeInstruction> HygieneCtorTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var redirect = AccessTools.Method(typeof(MapPreview), nameof(PreviewLocalIfOnPreviewThread))
                .MakeGenericMethod(hygieneComps.FieldType);
            var store = AccessTools.Method(typeof(MapPreview), nameof(StoreHygieneCacheUnlessOnPreviewThread));
            int redirected = 0, stores = 0;

            foreach (var ci in instructions)
            {
                if (ci.opcode == OpCodes.Ldsfld && ci.operand is FieldInfo loaded && loaded == hygieneComps)
                {
                    yield return ci;
                    yield return new CodeInstruction(OpCodes.Call, redirect);
                    redirected++;
                }
                else if (ci.opcode == OpCodes.Stsfld && ci.operand is FieldInfo stored && stored == hygieneCache)
                {
                    yield return new CodeInstruction(OpCodes.Call, store).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    stores++;
                }
                else
                {
                    yield return ci;
                }
            }

            if (redirected == 0 || stores == 0)
                Log.Warning($"MPCompat :: MapPreview - Dubs Bad Hygiene component constructor changed " +
                            $"({redirected} registry loads, {stores} cache stores redirected)");
        }

        private static class PreviewThreadLocal<T> where T : class, new()
        {
            [ThreadStatic] public static T value;
        }

        private static T PreviewLocalIfOnPreviewThread<T>(T shared) where T : class, new()
            => OnPreviewThreadInMultiplayer ? PreviewThreadLocal<T>.value ??= new T() : shared;

        private static void StoreHygieneCacheUnlessOnPreviewThread(object value)
        {
            if (!OnPreviewThreadInMultiplayer) hygieneCache.SetValue(null, value);
        }

        private static bool PreHygieneLookup(Map map, ref object __result)
        {
            if (!OnPreviewThreadInMultiplayer) return true;

            __result = map?.GetComponent(hygieneComponentType);
            return false;
        }

        // The preview generator thread sets the static MapGenerator.mapBeingGenerated to its preview
        // map for the whole preview. Vanilla code that runs in the simulation reads it to pick a seed:
        // `MapGenerator.mapBeingGenerated?.NextGenSeed ?? <normal seed>` in
        // CompUniqueWeapon/CompBladelinkWeapon.InitializeTraits and LayoutWorker.GenerateStructureSketch.
        // On the peer that is generating a preview, a unique weapon made during a tick (trader stock,
        // raider gear, quest reward) gets its traits from the preview map's seed - different weapon,
        // desync. Map Preview already makes a real MapGenerator.GenerateMap wait for the preview to
        // finish; in multiplayer these readers wait the same way (main thread only, so the preview
        // thread's own calls are unaffected).
        private static void PatchMapBeingGeneratedReaders()
        {
            var isGeneratingPreview = AccessTools.PropertyGetter("MapPreview.MapPreviewAPI:IsGeneratingPreview");
            var instanceGetter = AccessTools.PropertyGetter("MapPreview.MapPreviewGenerator:Instance");
            var waitUntilIdle = AccessTools.Method("MapPreview.MapPreviewGenerator:WaitUntilIdle", new[] { typeof(int) });
            var generatingGetter = AccessTools.PropertyGetter("MapPreview.MapPreviewGenerator:IsGeneratingOnCurrentThread");

            if (isGeneratingPreview == null || instanceGetter == null || waitUntilIdle == null || generatingGetter == null)
            {
                Log.Warning("MPCompat :: MapPreview - could not find the preview generator's state, " +
                            "unique weapons generated while a preview renders can desync");
                return;
            }

            isGeneratingOnCurrentThread ??= AccessTools.MethodDelegate<Func<bool>>(generatingGetter);
            isGeneratingPreviewGetter = AccessTools.MethodDelegate<Func<bool>>(isGeneratingPreview);
            previewGeneratorInstance = AccessTools.MethodDelegate<Func<object>>(instanceGetter);
            waitUntilIdleMethod = waitUntilIdle;

            var prefix = new HarmonyMethod(typeof(MapPreview), nameof(WaitForPreview));
            foreach (var target in new[]
                     {
                         "RimWorld.CompUniqueWeapon:InitializeTraits",
                         "RimWorld.CompBladelinkWeapon:InitializeTraits",
                         "LayoutWorker:GenerateStructureSketch",
                     })
            {
                var method = AccessTools.DeclaredMethod(target);
                if (method == null)
                    Log.Warning($"MPCompat :: MapPreview - could not find {target}, it can read the preview map while a preview renders");
                else
                    MpCompat.harmony.Patch(method, prefix: prefix);
            }
        }

        private static Func<bool> isGeneratingPreviewGetter;
        private static Func<object> previewGeneratorInstance;
        private static MethodInfo waitUntilIdleMethod;

        private static void WaitForPreview()
        {
            if (!MP.IsInMultiplayer || !isGeneratingPreviewGetter() || isGeneratingOnCurrentThread()) return;

            var generator = previewGeneratorInstance();
            if (generator == null) return;

            if (!(bool)waitUntilIdleMethod.Invoke(generator, new object[] { 60 }))
                Log.Error("MPCompat :: MapPreview - a map preview did not finish within 60 s; this peer reads its map seed and may desync");
        }

        // MapSeedRerollWindow.TryAddElement calls the three-argument Commit(tileId, seed,
        // notifyWorldChanged: false) once per preview thumbnail, because the generator patches that
        // build the preview (TerrainPatchMaker stable seed, MapNoiseUtility offset) read the tile's
        // seed back out of SeedRerollData. Syncing those writes would put one command on the wire per
        // thumbnail; leaving them in place gives the peer with the window open a different seed in
        // the shared table until PreClose's synced Commit/Reset arrives - and a real map generated on
        // that peer meanwhile (a caravan arriving, a quest site) reads it through
        // Patch_Verse_MapGenerator.AdjustSeedIfNeeded: different terrain, desync.
        //
        // In multiplayer those writes go into a window-local table instead, which only lookups made
        // on the preview generator thread see. Single player is untouched.
        private static void PatchPreviewSeeds()
        {
            var commitScratch = AccessTools.Method("MapPreview.SeedRerollData:Commit", new[] { typeof(int), typeof(int), typeof(bool) });
            var tryGet = AccessTools.Method("MapPreview.SeedRerollData:TryGet");
            var generatingGetter = AccessTools.PropertyGetter("MapPreview.MapPreviewGenerator:IsGeneratingOnCurrentThread");
            var windowType = AccessTools.TypeByName("MapPreview.MapSeedRerollWindow");

            if (commitScratch == null || tryGet == null || generatingGetter == null || windowType == null)
            {
                Log.Warning("MPCompat :: MapPreview - could not find the reroll window's preview seed members, " +
                            "rerolling while another map generates can desync");
                return;
            }

            isGeneratingOnCurrentThread = AccessTools.MethodDelegate<Func<bool>>(generatingGetter);

            MpCompat.harmony.Patch(commitScratch, prefix: new HarmonyMethod(typeof(MapPreview), nameof(PreCommit)));
            MpCompat.harmony.Patch(tryGet, prefix: new HarmonyMethod(typeof(MapPreview), nameof(PreTryGet)));

            var clear = new HarmonyMethod(typeof(MapPreview), nameof(ClearPreviewSeeds));
            // Prefix on PreOpen: it already queues the first thumbnail.
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(windowType, "PreOpen"), prefix: clear);
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(windowType, "PreClose"), postfix: clear);
        }

        private static bool PreCommit(int tileId, int seed, bool notifyWorldChanged)
        {
            // The synced two-argument Commit arrives here with notifyWorldChanged = true.
            if (!MP.IsInMultiplayer || notifyWorldChanged || MP.IsExecutingSyncCommand) return true;

            PreviewSeeds[tileId] = seed;
            return false;
        }

        private static bool PreTryGet(int tileId, ref int seed, ref bool __result)
        {
            if (PreviewSeeds.IsEmpty || !isGeneratingOnCurrentThread()) return true;
            if (!PreviewSeeds.TryGetValue(tileId, out var previewSeed)) return true;

            seed = previewSeed;
            __result = true;
            return false;
        }

        private static void ClearPreviewSeeds() => PreviewSeeds.Clear();
    }
}
