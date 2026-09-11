using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Itemization Overhaul - Runes &amp; Socketables by Astryl</summary>
/// <remarks>
/// Sockets on gear, runes/gems/jewels to fill them and runewords once a socket pattern matches.
/// The rune drops, the melee procs and the socketing job itself are all simulation, so what is
/// left is the gizmo that orders the socketing job and the lazy socket-count roll.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3742407509"/>
[MpCompatFor("astryl.itemizationoverhaulrunes")]
public class ItemizationOverhaulRunes
{
    public ItemizationOverhaulRunes(ModContentPack mod)
    {
        var compSocketsType = AccessTools.TypeByName("IORunes.CompSockets");

        if (compSocketsType == null)
        {
            Log.Warning("MPCompat :: Itemization Overhaul - Runes & Socketables - could not find type IORunes.CompSockets, skipping");
            return;
        }

        // CompSockets rolls how many sockets an item has on first access rather than at a fixed
        // point in the simulation: EnsureRolled flips the `rolled` flag and calls
        // SocketRules.RollSocketCount.
        //
        // PostPostMake calls it, which is the intended path and runs identically on every client.
        // The trouble is that CompGetGizmosExtra and SpecialDisplayStats call it too, and both are
        // interface code - a selected item's gizmo row, the info card's stat list. So the first
        // client to select or inspect an item that has not rolled yet pulls values out of the shared
        // Rand stream while everyone else does not, which shifts every subsequent random number on
        // that client, and writes a socket count into saved comp state that no one else has.
        //
        // Cancelling the roll while MP.InInterface is set leaves the simulation path untouched.
        // The only visible cost is that an item which has somehow never been through the simulation
        // shows no sockets until something in the simulation touches it.
        var ensureRolled = AccessTools.DeclaredMethod(compSocketsType, "EnsureRolled");

        if (ensureRolled == null)
            Log.Warning("MPCompat :: Itemization Overhaul - Runes & Socketables - could not find IORunes.CompSockets:EnsureRolled, the socket count roll may desync");
        else
            PatchingUtilities.PatchCancelInInterface(ensureRolled);

        // The "Socket…" gizmo opens a float menu of every unforbidden rune on the map, and each
        // option calls OrderSocketJob with the rune it stands for. OrderSocketJob picks the nearest
        // colonist that can reserve and reach both the item and the rune, then hands it the
        // IOR_SocketRune job through Pawn_JobTracker.TryTakeOrderedJob.
        //
        // The pawn is chosen from map state rather than from the local selection, so nothing
        // per-client leaks into the decision and no SyncContext is needed - the rune arrives as an
        // argument and every client resolves the same colonist from the same map. Syncing the
        // method rather than the float menu lambda keeps the whole action atomic and keeps us off an
        // ordinal that would shift with the next mod build; the nested TryTakeOrderedJob call is
        // left alone, since MP only intercepts a synced method when it is invoked from the
        // interface.
        var orderSocketJob = AccessTools.DeclaredMethod(compSocketsType, "OrderSocketJob");

        if (orderSocketJob == null)
            Log.Warning("MPCompat :: Itemization Overhaul - Runes & Socketables - could not find IORunes.CompSockets:OrderSocketJob, the socketing gizmo may not sync");
        else
            MP.RegisterSyncMethod(orderSocketJob);
    }
}
