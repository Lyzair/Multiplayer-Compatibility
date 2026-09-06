using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Map Preview (m00nl1ght.MapPreview)
    // <see href="https://github.com/emipa606/MapPreview"/>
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
        }
    }
}
