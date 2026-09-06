using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Gastronomy (Orion.Gastronomy)
    //
    // CompCanDineAt.CompGetGizmosExtra (Source/RimWorld_Gastronomy/Dining/CompCanDineAt.cs)
    // binds two gizmos directly to real named instance methods, no lambda wrapper:
    //   - a Command_Toggle ("Allow Dining") whose toggleAction is ToggleDining, which flips
    //     `allowDining` (Scribe-saved "switchOn") and spawns/despawns DiningSpot Things
    //     directly (TrySpawnDiningSpots/TryRemoveDiningSpots -> GenSpawn.Spawn / Thing.Destroy)
    //   - a Command_Action ("Change Deco") whose action is ChangeDeco, which advances
    //     `decoVariation` (Scribe-saved) and writes it onto every tracked DiningSpot
    // Neither is registered with MP anywhere in the mod - unsynced-gizmo-action shape, bound
    // methods rather than lambdas (like SDBridges), so a direct RegisterSyncMethod suffices.
    [MpCompatFor("Orion.Gastronomy")]
    public class Gastronomy
    {
        public Gastronomy(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("Gastronomy.Dining.CompCanDineAt");
            if (type == null)
            {
                Log.Warning("MPCompat :: Gastronomy - could not find type Gastronomy.Dining.CompCanDineAt, skipping");
                return;
            }

            MP.RegisterSyncMethod(type, "ToggleDining");
            MP.RegisterSyncMethod(type, "ChangeDeco");
        }
    }
}
