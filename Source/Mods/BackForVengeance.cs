using HarmonyLib;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Back For Vengeance by Ferny</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3761967749"/>
    /// Vengeance.State.ExposeData (run from a WorldPawns.ExposeData postfix, so on every save) removes destroyed pawns
    /// from the static vengeancePawns list. Nothing else removes them, and TriggerVengeance evicts the list's first other
    /// pawn while it is over the cap (vengeance count, fleeing flag and rage hediff reset): after a save the saving peer
    /// evicted a living pawn where the others evicted the destroyed one. In MP only a join point saves on every peer
    /// (Multiplayer.reloading); an autosave or a player's own Save runs on that peer alone. The live list is kept there.
    [MpCompatFor("ferny.vengeance")]
    public class BackForVengeance
    {
        public BackForVengeance(ModContentPack mod)
            => LongEventHandler.ExecuteWhenFinished(() => PatchingUtilities.PatchKeepFieldsDuringPeerLocalSave(
                AccessTools.DeclaredMethod(AccessTools.TypeByName("Vengeance.State"), "ExposeData"), "vengeancePawns"));
    }
}
