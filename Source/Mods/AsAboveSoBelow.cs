using System.Collections.Generic;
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
    // ABWormholePather queues every map that finishes loading in a static reconcileQueue and
    // drains it on the first tick. When a game is reloaded before it ever ticked - which is
    // what hosting a freshly started game does, since hosting saves and reloads it - the
    // queue still holds the discarded map of the first load. ReconcileAfterLoad then throws
    // on that map (its mapPawns is gone), and because the queue is cleared in a finally
    // block, the live map is never reconciled on the host while a joining client, which
    // loaded once, reconciles it and ends the jobs of pawns saved mid-crossing. Dropping
    // maps that are no longer part of the game before the queue is drained keeps both
    // sides doing the same work.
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

            var patherType = AccessTools.TypeByName("AsAboveSoBelow.ABWormholePather");
            var reconcile = patherType == null ? null : AccessTools.DeclaredMethod(patherType, "ReconcileAfterLoad");
            var queueField = patherType == null ? null : AccessTools.Field(patherType, "reconcileQueue");
            if (reconcile == null || queueField == null)
            {
                Log.Warning("MPCompat :: AsAboveSoBelow - could not find ABWormholePather.ReconcileAfterLoad/reconcileQueue, skipping");
                return;
            }

            reconcileQueue = queueField.GetValue(null) as List<Map>;
            MpCompat.harmony.Patch(reconcile, prefix: new HarmonyMethod(typeof(AsAboveSoBelow), nameof(DropStaleMaps)));
        }

        private static List<Map> reconcileQueue;

        private static void DropStaleMaps()
        {
            reconcileQueue?.RemoveAll(map => map == null || Find.Maps == null || !Find.Maps.Contains(map));
        }
    }
}
