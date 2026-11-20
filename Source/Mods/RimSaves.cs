using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>RimSaves by aRandomKiwi</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1713367505"/>
    //
    // Multiplayer removes the game's Load button in a session, but RimSaves' quickload hotkey (Ctrl+End / F9, from
    // GCQS.GameComponentUpdate) bypasses the menu: it runs MemoryUtility.ClearAllMapsAndWorld, makes a new Game and loads
    // the newest local Quicksave file while the session stays connected. That peer then runs a different world than
    // everyone else (the host's world is what clients keep simulating and what the next join point sends). Blocked in MP.
    // Quicksave (hotkey, letter-triggered auto saves) stays: it is a one-peer Scribe save like Multiplayer's own save.
    [MpCompatFor("arandomkiwi.rimsaves")]
    public class RimSaves
    {
        public RimSaves(ModContentPack mod)
        {
            var method = AccessTools.DeclaredMethod("aRandomKiwi.ARS.GCQS:quickload");
            if (method == null)
            {
                Log.Error("MPCompat :: RimSaves - could not find GCQS.quickload, the quickload hotkey can replace the multiplayer game.");
                return;
            }

            MpCompat.harmony.Patch(method, prefix: new HarmonyMethod(typeof(RimSaves), nameof(NoQuickloadInMultiplayer)));
        }

        private static bool NoQuickloadInMultiplayer()
        {
            if (!MP.IsInMultiplayer)
                return true;

            Messages.Message("Quickload is not available in multiplayer.", MessageTypeDefOf.RejectInput, false);
            return false;
        }
    }
}
