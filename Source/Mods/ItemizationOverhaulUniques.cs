using HarmonyLib;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Itemization Overhaul - Uniques &amp; Mythics by astryl</summary>
/// <remarks>
/// Adds named unique/mythic identities on top of Core's affix rolls, plus the mythic expedition
/// chain and the evolving item "narratives". Almost all of it is simulation driven from ticks,
/// damage and equip callbacks, and the only interactive surfaces it adds are the two dev-mode
/// Horadric Cube operations, so the single thing that needs handling here is the lazy identity
/// roll.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3742486404"/>
[MpCompatFor("astryl.itemizationoverhauluniques")]
public class ItemizationOverhaulUniques
{
    public ItemizationOverhaulUniques(ModContentPack mod)
    {
        // CompUniqueItem decides whether an item is a unique on first access, not at a fixed point
        // in the simulation: EnsureRolled flips the `rolled` flag and, for a legendary-tier item,
        // consumes Rand.Value and then picks a UniqueDef.
        //
        // PostPostMake calls it, which is the intended path and runs identically on every client.
        // The problem is every other caller: TransformLabel, GetDescriptionPart and
        // SpecialDisplayStats all call EnsureRolled, and all three are pure interface code - an item
        // label being drawn, a tooltip, the info card's stat list. The Loot Beams module reaches it
        // too, from its per-frame beam rescan. So the first client to look at an item that has not
        // rolled yet pulls a value out of the shared Rand stream while everyone else does not, which
        // shifts every subsequent random number on that client, and writes a unique identity into
        // saved comp state that no one else has.
        //
        // Cancelling the roll while MP.InInterface is set leaves the simulation path untouched -
        // PostPostMake, Notify_Equipped and the map/game component ticks all run outside the
        // interface and still roll normally, in lockstep. The only visible cost is that an item
        // which has somehow never been through the simulation shows its base label in a tooltip
        // until something in the simulation touches it.
        var compUniqueItemType = AccessTools.TypeByName("IOUniquesMythics.CompUniqueItem");
        var ensureRolled = compUniqueItemType == null ? null : AccessTools.DeclaredMethod(compUniqueItemType, "EnsureRolled");

        if (ensureRolled == null)
            Log.Warning("MPCompat :: Itemization Overhaul - Uniques & Mythics - could not find IOUniquesMythics.CompUniqueItem:EnsureRolled, the unique identity roll may desync");
        else
            PatchingUtilities.PatchCancelInInterface(ensureRolled);
    }
}
