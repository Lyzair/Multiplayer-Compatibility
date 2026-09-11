using HarmonyLib;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Itemization Overhaul - Loot Beams by Astryl</summary>
/// <remarks>
/// Draws a coloured beam over legendary, unique, mythic and relic-tier loot. The drawing itself is
/// purely cosmetic - the beam's shimmer runs off <c>Time.realtimeSinceStartup</c> and its fade off
/// saved per-map bookkeeping, neither of which reaches the simulation. What does reach it is the
/// scan that decides which things get a beam: see <see cref="ItemizationOverhaulLootBeams(ModContentPack)"/>.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3746909872"/>
[MpCompatFor("astryl.itemizationoverhaullootbeams")]
public class ItemizationOverhaulLootBeams
{
    public ItemizationOverhaulLootBeams(ModContentPack mod)
    {
        // MapComponent_LootBeams.Rescan walks every affixed thing and every corpse on the map and
        // calls LootBeamUtil.TierOf on it. TierOf reads the item's mythic and unique flags and then
        // Core's CompAffixes.IsRelicTier / Tier - and those Itemization comps do not roll their
        // identity at a fixed point in the simulation, they roll it lazily on first access, out of
        // Rand.
        //
        // Rescan is driven from MapComponentUpdate, which is rendering, not ticking: the tick only
        // sets a dirty flag every 30 ticks and the scan then happens on the next frame, for the map
        // the local player happens to be looking at. So on a map with unrolled loot this turns an
        // occasional interface-triggered roll into a continuous, map-wide draw from the shared Rand
        // stream on one client and not the others, which shifts every subsequent random number.
        //
        // Wrapping the scan in Rand.PushState/PopState takes it back out of the shared stream: the
        // beam scan can no longer move the RNG the simulation runs on, whichever mix of Itemization
        // modules is installed. The sibling modules cancel their own lazy rolls while
        // MP.InInterface is set, which removes the roll itself; the push/pop here is what covers
        // Core's CompAffixes, whose lazy roll is still reached from this scan.
        var rescan = AccessTools.Method("IOLootBeams.MapComponent_LootBeams:Rescan");

        if (rescan == null)
            Log.Warning("MPCompat :: Itemization Overhaul - Loot Beams - could not find IOLootBeams.MapComponent_LootBeams:Rescan, the beam scan may desync");
        else
            PatchingUtilities.PatchPushPopRand(rescan);
    }
}
