using System;
using HarmonyLib;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Reunion by Kyrun</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1985186461"/>
    /// <see href="https://github.com/kyrun/rimworld-reunion"/>
    [MpCompatFor("Kyrun.Reunion")]
    public class Reunion
    {
        // QuestPart_PawnsArrive.ExposeData sets the sticky saveByReference flag while saving when a pawn is of the player
        // faction; it picks reference vs deep saving of the pawns at the next save, join points included. In MP an autosave
        // or a player's own Save runs on that peer alone (only join points save everywhere, Multiplayer.reloading), so the
        // peers could write the quest's pawns differently at the next join point. The live flag is kept there.
        private static void PatchPeerLocalSave()
            => PatchingUtilities.PatchKeepFieldsDuringPeerLocalSave(
                AccessTools.DeclaredMethod(AccessTools.TypeByName("Kyrun.Reunion.QuestPart_PawnsArrive"), "ExposeData"), "saveByReference");

        public Reunion(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(PatchPeerLocalSave);
            var methods = new[]
            {
                "Kyrun.Reunion.GameComponent:GetRandomAllyForSpawning",
                "Kyrun.Reunion.GameComponent:TryScheduleNextEvent",
                "Kyrun.Reunion.GameComponent:DecideAndDoEvent",
            };
            PatchingUtilities.PatchUnityRand(methods);
        }
    }
}