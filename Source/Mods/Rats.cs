using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Rats! (Mlie.Rats)
    // <see href="https://github.com/emipa606/Rats"/>
    //
    // Root cause: RatTracker.MapComponentTick() uses four unsynced RNG calls - Rand.Bool
    // (line 41, coin-flip gate), Rand.RangeInclusive(1, MaxRats) for spawn count (line 123),
    // and two Rand.Chance() calls for Scaria/Sterilized hediffs (lines 130, 135). In an MP
    // session each client's Rand sequence diverges immediately after the first rat spawns,
    // causing cascading desyncs. The fix wraps MapComponentTick in a Rand.PushState/Rand.PopState
    // pair so all clients consume the same deterministic RNG sequence regardless of who triggers
    // the spawn (the ticking MapComponent runs on all clients; MP handles "only host executes"
    // for the spawning path, but what matters is that the consumed RNG state is identical).
    [MpCompatFor("Mlie.Rats")]
    public class Rats
    {
        public Rats(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("Rats.RatTracker");
            if (type == null)
            {
                Log.Warning("MPCompat :: Rats - could not find type Rats.RatTracker, skipping");
                return;
            }

            // Wrap MapComponentTick with Rand.PushState/PopState so all RNG calls inside are
            // deterministic across clients.
            MpCompat.harmony.Patch(
                AccessTools.Method(type, "MapComponentTick"),
                prefix: new HarmonyMethod(typeof(Rats), nameof(MapComponentTick_Prefix)),
                postfix: new HarmonyMethod(typeof(Rats), nameof(MapComponentTick_Postfix))
            );
        }

        public static void MapComponentTick_Prefix() => Rand.PushState();
        public static void MapComponentTick_Postfix() => Rand.PopState();
    }
}
