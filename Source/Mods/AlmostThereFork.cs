using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Almost There! (Fork) by duz</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3515165298"/>
    // No shipped source (decompile: source/reverseengineered/Almost-There-Fork). The caravan's
    // CaravanDontRest.CompNightRestControl (WorldObjectComp) yields a Command_Toggle whose
    // toggleAction cycles the AlmostThere property 0 -> 1 -> 2 -> 0 unsynced; the value drives
    // Caravan.NightResting (Caravan_NightResting_Patch), i.e. world caravan movement.
    // The plain and the Vehicle Framework build (AT1.6.dll / AT1.6Vehicle.dll, picked by
    // LoadFolders.xml) both declare the same type name, so one lookup covers whichever loaded.
    // Syncing the setter rather than the lambda avoids lambda ordinals; the only other caller
    // (Caravan_PostAdd_Patch) runs in simulation, where MP calls it directly.
    [MpCompatFor("duz.almosttherefork")]
    public class AlmostThereFork
    {
        public AlmostThereFork(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("CaravanDontRest.CompNightRestControl");
            if (type == null)
            {
                Log.Warning("MPCompat :: Almost There (Fork) - could not find type CaravanDontRest.CompNightRestControl");
                return;
            }

            MP.RegisterSyncMethod(AccessTools.PropertySetter(type, "AlmostThere"));
        }
    }
}
