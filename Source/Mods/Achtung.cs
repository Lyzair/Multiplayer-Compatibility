using HarmonyLib;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Achtung! by Brrainz</summary>
    /// <see href="https://github.com/pardeike/Achtung"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=730936602"/>
    /// Achtung ships its own multiplayer support (synced forced work, MultiplayerTick contracting forced jobs on every
    /// peer). What it cannot see is who saves:
    /// - ForcedJobs.ExposeData drops forced jobs whose target set is empty while saving. In MP the forced jobs of every
    ///   pawn are contracted every few ticks (Main.MultiplayerTick -> ForcedJob.ContractTargets), so a queued forced job
    ///   can sit empty until the pawn reaches it, when RemoveForcedJob drops it (and may send the "no more forced work"
    ///   letter). An autosave or a player's own Save runs ExposeData on one peer only (a join point saves on every
    ///   peer, Multiplayer.reloading): that peer lost the empty jobs at once, the others later - a letter, its id and
    ///   the pawn's next forced job differed. The live jobs list is kept during a peer-local save; the saved copy is
    ///   still pruned.
    [MpCompatFor("brrainz.achtung")]
    public class Achtung
    {
        public Achtung(ModContentPack mod)
        {
            var exposeData = AccessTools.DeclaredMethod(AccessTools.TypeByName("AchtungMod.ForcedJobs"), "ExposeData");
            if (exposeData == null)
                Log.Error("MPCompat :: Achtung - could not find AchtungMod.ForcedJobs:ExposeData, a peer-local save keeps dropping empty forced jobs on that peer alone");
            else
                PatchingUtilities.PatchKeepFieldsDuringPeerLocalSave(exposeData, "jobs");
        }
    }
}
