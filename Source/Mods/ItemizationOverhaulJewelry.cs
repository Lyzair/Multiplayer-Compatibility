using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Itemization Overhaul - Jewelry &amp; Charms by Astryl</summary>
/// <remarks>
/// Rings, amulets and carried charms with their own affix system, a "Sanctify" rite at the Luminary
/// Cube, and a map component that keeps the resulting hediffs in sync every tick. Three things need
/// handling: the lazy affix roll, the Sanctify gizmo, and the confirmation dialog the mod injects
/// into <c>Pawn_JobTracker.TryTakeOrderedJob</c>.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3743049600"/>
[MpCompatFor("astryl.itemizationoverhauljewelry")]
public class ItemizationOverhaulJewelry
{
    public ItemizationOverhaulJewelry(ModContentPack mod)
    {
        var compJewelryType = AccessTools.TypeByName("IOJewelry.CompJewelry");

        if (compJewelryType == null)
        {
            Log.Warning("MPCompat :: Itemization Overhaul - Jewelry & Charms - could not find type IOJewelry.CompJewelry, skipping the comp patches");
        }
        else
        {
            // CompJewelry rolls a piece's affixes on first access rather than at a fixed point in
            // the simulation: EnsureRolled flips the `rolled` flag and calls JewelGenerator.RollOnto,
            // which draws the tier, the affix list and any unique identity out of Rand.
            //
            // PostPostMake calls it, which is the intended path and runs identically on every
            // client. The trouble is that nearly every public member of the comp calls it as well,
            // and a good number of those are read from interface code - the charm card drawn for the
            // selected thing, TransformLabel, the info card's stat list, CompGetGizmosExtra. So the
            // first client to look at a piece that has not rolled yet pulls values out of the shared
            // Rand stream while everyone else does not, which shifts every subsequent random number
            // on that client, and writes an affix list into saved comp state that no one else has.
            //
            // Cancelling the roll while MP.InInterface is set leaves the simulation path untouched -
            // PostPostMake and MapComponent_Jewelry's per-tick SyncAll both run outside the
            // interface and still roll normally, in lockstep. The only visible cost is that a piece
            // which has somehow never been through the simulation reads as unaffixed until
            // something in the simulation touches it.
            var ensureRolled = AccessTools.DeclaredMethod(compJewelryType, "EnsureRolled");

            if (ensureRolled == null)
                Log.Warning("MPCompat :: Itemization Overhaul - Jewelry & Charms - could not find IOJewelry.CompJewelry:EnsureRolled, the jewelry affix roll may desync");
            else
                PatchingUtilities.PatchCancelInInterface(ensureRolled);

            // The "Sanctify" gizmo's action is TrySanctifyWithCost, which consumes one relic dust
            // off the map and then calls Sanctify - a Rand.Chance that either elevates one affix to
            // Divine potency (and may roll a third affix) or desecrates the piece with inverted
            // affixes and binds it to its holder for good. None of that is synced by the mod, so
            // only the clicking client's copy of the item changes and only that client's map loses
            // the dust.
            //
            // TrySanctifyWithCost is the right unit rather than Sanctify: the dust has to be
            // consumed inside the same command, and Sanctify is also reachable through the public
            // JewelryAPI.Sanctify(Thing), which reads the comp's Sanctified flag back as its return
            // value - a synced call would hand that caller the pre-sanctify answer.
            var trySanctifyWithCost = AccessTools.DeclaredMethod(compJewelryType, "TrySanctifyWithCost");

            if (trySanctifyWithCost == null)
                Log.Warning("MPCompat :: Itemization Overhaul - Jewelry & Charms - could not find IOJewelry.CompJewelry:TrySanctifyWithCost, the sanctify gizmo will not sync");
            else
                MP.RegisterSyncMethod(trySanctifyWithCost);
        }

        // Patch_ForceWearDesecratedWarning is a prefix on Pawn_JobTracker.TryTakeOrderedJob: when
        // the ordered job would put a desecrated piece on a pawn it swallows the order, opens a
        // confirmation dialog, and re-issues the same order from the dialog's callback behind a
        // static `bypass` flag.
        //
        // MP syncs TryTakeOrderedJob itself, so that prefix also runs while the resulting command is
        // being replayed - on every client, with `bypass` back to false, because the flag was only
        // ever set around the local call on the client that confirmed. The order is therefore
        // swallowed again on replay and nobody gets the job, while every player gets a popup asking
        // them to confirm someone else's decision.
        //
        // Letting the warning run only while MP.InInterface is set keeps the feature intact and
        // fixes both halves: the clicking player still gets the dialog, their confirmation still
        // goes through TryTakeOrderedJob and is still synced from the interface, and on replay the
        // prefix stands aside so the order actually lands. Returning true out of the mod's prefix is
        // what lets the original TryTakeOrderedJob run.
        var warningPrefix = AccessTools.Method("IOJewelry.Patch_ForceWearDesecratedWarning:Prefix");

        if (warningPrefix == null)
            Log.Warning("MPCompat :: Itemization Overhaul - Jewelry & Charms - could not find IOJewelry.Patch_ForceWearDesecratedWarning:Prefix, ordering a pawn to wear a desecrated item may not work");
        else
            MpCompat.harmony.Patch(warningPrefix,
                prefix: new HarmonyMethod(typeof(ItemizationOverhaulJewelry), nameof(PreForceWearWarning)));
    }

    private static bool PreForceWearWarning(ref bool __result)
    {
        if (!MP.IsInMultiplayer || MP.InInterface)
            return true;

        __result = true;
        return false;
    }
}
