using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // As Above, So Below (astryl.AsAboveSoBelow2)
    //
    // Building_ABColumn.GetGizmos yields one Command_Toggle per compatible network
    // (power/pipe/etc), whose toggleAction is `() => Toggle(n)` - a lambda closing over the
    // loop's `n` (ABNetwork) local. Building_ABColumn.Toggle(ABNetwork) adds/removes the
    // network's id from `enabled` (a Scribe-saved List<string>, "AB_enabledNetworks") and
    // spawns/despawns the network's invisible carrier Thing at this column's cell (and the
    // cell above) via GenSpawn.Spawn / Thing.DeSpawn - entirely unsynced. No
    // MP.RegisterSyncMethod anywhere in the mod.
    //
    // The Command_Toggle's object initializer declares `isActive = () => enabled.Contains(n.id)`
    // (non-mutating, ordinal 0) before `toggleAction = () => Toggle(n)` (ordinal 1) - both
    // close over the same loop-local `n`, but only the toggleAction lambda needs registering.
    [MpCompatFor("astryl.AsAboveSoBelow2")]
    public class AsAboveSoBelow
    {
        public AsAboveSoBelow(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("AsAboveSoBelow.Building_ABColumn");
            if (type == null)
            {
                Log.Warning("MPCompat :: AsAboveSoBelow - could not find type AsAboveSoBelow.Building_ABColumn, skipping");
                return;
            }

            MpCompat.RegisterLambdaDelegate(type, "GetGizmos", 1);
        }
    }
}
