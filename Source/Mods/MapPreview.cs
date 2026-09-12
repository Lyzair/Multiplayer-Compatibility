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
                return;
            }

            MP.RegisterSyncMethod(resetMethod);

            // Still unsynced on purpose: MapSeedRerollWindow.TryAddElement calls the three-argument
            // Commit(tileId, seed, notifyWorldChanged: false) once per preview tile it generates,
            // because the map generator it runs to build the preview reads the tile's seed back out
            // of this same component. Those writes are scratch state that PreClose overwrites with
            // a synced Commit or Reset before the window is gone, and syncing them would put one
            // command on the wire per preview thumbnail. The window therefore leaves the component
            // holding a client-local value while it is open.
        }
    }
}
