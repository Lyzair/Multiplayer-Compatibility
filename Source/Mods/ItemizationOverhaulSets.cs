using HarmonyLib;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Itemization Overhaul - Sets by Astryl</summary>
/// <remarks>
/// Diablo 2 style item sets on top of Core's affix rolls, with per-set bonuses and two pulsing
/// auras. The aura pulses run from a MapComponent tick and the set gizmo the mod adds to a pawn is
/// a read-only badge with an empty action, so the only thing that needs handling here is the lazy
/// set roll.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3741934365"/>
[MpCompatFor("astryl.itemizationoverhaulsets")]
public class ItemizationOverhaulSets
{
    public ItemizationOverhaulSets(ModContentPack mod)
    {
        // CompSetPiece decides whether an item belongs to a set on first access rather than at a
        // fixed point in the simulation: EnsureRolled flips the `rolled` flag and, for an item of
        // the right tier, calls SetRoller.Roll, which consumes Rand.Value and then draws a SetDef
        // with RandomElementByWeight.
        //
        // PostPostMake calls it, which is the intended path and runs identically on every client.
        // The trouble is that the Set and IsSetItem properties call it too, and those are read from
        // interface code - the item tooltip patch, the set summary on the info card, the ground
        // indicator and the pawn overlay both drawn per frame. So the first client to look at an
        // item that has not rolled yet pulls values out of the shared Rand stream while everyone
        // else does not, which shifts every subsequent random number on that client, and writes a
        // set identity into saved comp state that no one else has.
        //
        // Cancelling the roll while MP.InInterface is set leaves the simulation path untouched -
        // PostPostMake and MapComponent_SetAuras' completeness checks run outside the interface and
        // still roll normally, in lockstep. The only visible cost is that an item which has somehow
        // never been through the simulation is drawn as a plain item until something in the
        // simulation touches it.
        var compSetPieceType = AccessTools.TypeByName("DiabloStyleLootSets.CompSetPiece");
        var ensureRolled = compSetPieceType == null ? null : AccessTools.DeclaredMethod(compSetPieceType, "EnsureRolled");

        if (ensureRolled == null)
            Log.Warning("MPCompat :: Itemization Overhaul - Sets - could not find DiabloStyleLootSets.CompSetPiece:EnsureRolled, the set roll may desync");
        else
            PatchingUtilities.PatchCancelInInterface(ensureRolled);
    }
}
