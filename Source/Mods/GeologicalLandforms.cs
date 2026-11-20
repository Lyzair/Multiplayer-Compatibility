using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Geological Landforms by m00nl1ght</summary>
    /// <see href="https://github.com/m00nl1ght-dev/GeologicalLandforms"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2773943594"/>
    [MpCompatFor("m00nl1ght.GeologicalLandforms")]
    public class GeologicalLandforms
    {
        // Cell finder fallbacks (0.8.29 real-fix sweep). When a vanilla cell search fails, Patch_RimWorld_CellFinder
        // picks a random cell from two per-map caches on the BiomeGrid map component: WalkableEdgeCellsCache (the
        // walkable map-edge cells, read from the path grid) and UnroofedCellsCache (the first 50 unroofed cells),
        // both built on first use and never rebuilt. The interface reaches the builders too - the right-click
        // "carry to exit" option asks RCellFinder.TryFindBestExitSpot, whose failure falls back to the edge cache.
        // A peer whose player opened that menu built its cache from that frame's path grid, the other peers at
        // their first simulation search, possibly after edge cells were walled, mined or roofed: from then on the
        // cached arrays differ and every exit/drop search picks a different cell per peer.
        // In the multiplayer interface the builders still compute their answer but leave the cache empty, so
        // only simulation fills it, at the same tick on every peer (a join point reloads everyone, which clears it).
        private static Type biomeGridType;
        private static readonly Dictionary<MethodBase, FieldInfo> CacheFields = new();

        public GeologicalLandforms(ModContentPack mod)
            // The mod's assemblies are Lunar components; resolve once everything is loaded.
            => LongEventHandler.ExecuteWhenFinished(Init);

        private static void Init()
        {
            biomeGridType = AccessTools.TypeByName("GeologicalLandforms.BiomeGrid");
            var patchType = AccessTools.TypeByName("GeologicalLandforms.Patches.Patch_RimWorld_CellFinder");
            if (biomeGridType == null || patchType == null)
            {
                Log.Warning("MPCompat :: Geological Landforms - could not find BiomeGrid/Patch_RimWorld_CellFinder, the cell finder caches can be filled from the interface");
                return;
            }

            foreach (var (builder, field) in new[]
                     {
                         ("GetOrBuildEdgeCacheForMap", "WalkableEdgeCellsCache"),
                         ("GetOrBuildUnroofedCacheForMap", "UnroofedCellsCache"),
                     })
            {
                var method = AccessTools.DeclaredMethod(patchType, builder);
                var cache = AccessTools.DeclaredField(biomeGridType, field);
                if (method == null || cache == null)
                {
                    Log.Warning($"MPCompat :: Geological Landforms - could not find Patch_RimWorld_CellFinder.{builder}/BiomeGrid.{field}, that cache can be filled from the interface");
                    continue;
                }

                CacheFields[method] = cache;
                MpCompat.harmony.Patch(method,
                    prefix: new HarmonyMethod(typeof(GeologicalLandforms), nameof(PreBuildCache)),
                    postfix: new HarmonyMethod(typeof(GeologicalLandforms), nameof(PostBuildCache)));
            }
        }

        // Static targets: the map comes via __args.
        private static void PreBuildCache(object[] __args, MethodBase __originalMethod, out object __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || !MP.InInterface || __args[0] is not Map map)
                return;
            if (!CacheFields.TryGetValue(__originalMethod, out var field))
                return;

            var grid = map.components.FirstOrDefault(c => biomeGridType.IsInstanceOfType(c));
            if (grid != null && field.GetValue(grid) == null)
                __state = grid;
        }

        private static void PostBuildCache(MethodBase __originalMethod, object __state)
        {
            if (__state != null && CacheFields.TryGetValue(__originalMethod, out var field))
                field.SetValue(__state, null);
        }
    }
}
