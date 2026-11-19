using System.Linq;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Build From Inventory - Continued by MemeGoddess</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3534185281"/>
    /// ItemInvAvailabilityMapComp.ThingsAvailableInventories memoises per def and faction in cachedResults,
    /// cleared in MapComponentTick (map post-tick). Float menus fill it from the interface between ticks on one
    /// peer, and the next tick's job search (before the clear) reads that entry there while the other peer
    /// computes a fresh one - stale after a command changed an inventory. In the interface the answer is
    /// computed without touching the cache.
    [MpCompatFor("memegoddess.buildfrominventory")]
    public class BuildFromInventory
    {
        private static AccessTools.FieldRef<MapComponent, Map> mapField;

        public BuildFromInventory(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("Build_From_Inventory.ItemInvAvailabilityMapComp");
            mapField = AccessTools.FieldRefAccess<MapComponent, Map>("map");
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, "ThingsAvailableInventories"),
                prefix: new HarmonyMethod(typeof(BuildFromInventory), nameof(NoCacheInInterface)));
        }

        private static bool NoCacheInInterface(MapComponent __instance, ThingDef def, Faction faction, ref bool __result)
        {
            if (!MP.InInterface)
                return true;

            __result = mapField(__instance).mapPawns.SpawnedPawnsInFaction(faction)
                .Any(p => p.inventory.GetDirectlyHeldThings().Contains(def));
            return false;
        }
    }
}
