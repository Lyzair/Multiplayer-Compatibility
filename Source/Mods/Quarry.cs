using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Quarry (ogliss.thewhitecrayon.quarry)
    //
    // Root cause: Building_Quarry (in Quarry/Building_Quarry.cs - the
    // mod ships no source, this is a decompile) exposes two Scribe-saved fields
    // (`mineModeToggle: MiningMode`, `autoHaul: bool`, both written by ExposeData under
    // QRY_mineMode/QRY_boolAutoHaul) that control what a placed quarry actually mines and whether
    // it auto-hauls - both mutated with zero MP.RegisterSyncMethod anywhere:
    //  - GetGizmos()'s "mine mode" Command_Action opens a FloatMenu (MakeModeMenu) whose three
    //    options each call a private static setter (MineModeResources/MineModeBlocks/
    //    MineModeChunks(Building_Quarry __instance)) that writes mineModeToggle directly.
    //  - GetGizmos()'s "auto haul" Command_Toggle's toggleAction calls the private instance method
    //    ToggleAutoHaul(), which flips autoHaul directly.
    // Both are real named methods (not lambdas), so this registers them directly rather than
    // needing lambda-ordinal resolution.
    [MpCompatFor("ogliss.thewhitecrayon.quarry")]
    public class Quarry
    {
        public Quarry(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("Quarry.Building_Quarry");
            if (type == null)
            {
                Log.Warning("MPCompat :: Quarry - could not find type Quarry.Building_Quarry, skipping");
                return;
            }

            MP.RegisterSyncMethod(AccessTools.Method(type, "MineModeResources"));
            MP.RegisterSyncMethod(AccessTools.Method(type, "MineModeBlocks"));
            MP.RegisterSyncMethod(AccessTools.Method(type, "MineModeChunks"));
            MP.RegisterSyncMethod(AccessTools.Method(type, "ToggleAutoHaul"));
        }
    }
}
