using HarmonyLib;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Grab Your Tool! (Continued) by Mlie</summary>
    /// <see href="https://github.com/emipa606/GrabYourTool"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2947023388"/>
    /// ToolMemoryTracker.ExposeData replaces its tool memories with the ones of living, spawned pawns while saving. The
    /// memories (skill last checked, weapon to re-equip) are read by the TryActuallyStartNextToil postfix: a pawn that
    /// died mid-job and was resurrected, or was despawned by non-job code, re-equipped its previous weapon only where
    /// the memory survived. In MP only a join point saves on every peer (Multiplayer.reloading); an autosave or a
    /// player's own Save runs on that peer alone. The live list is kept there (the saved copy is still filtered).
    [MpCompatFor("mlie.grabyourtool")]
    public class GrabYourTool
    {
        public GrabYourTool(ModContentPack mod)
            => LongEventHandler.ExecuteWhenFinished(() => PatchingUtilities.PatchKeepFieldsDuringPeerLocalSave(
                AccessTools.DeclaredMethod(AccessTools.TypeByName("CM_Grab_Your_Tool.ToolMemoryTracker"), "ExposeData"), "toolMemories"));
    }
}
