using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Harvest & Haul (laredson.harvestandhaul)
    //
    // Patch_Pawn_GetGizmos.Postfix (a static Harmony postfix on Pawn.GetGizmos, in
    // 1.6/Source/Patches_PawnGizmos.cs) adds an "Unload after next pickup" Command_Toggle
    // (a custom HAH_CommandUnloadOnceOrNow subclass) whose toggleAction calls
    // HAH_GameComponent.SetAutoUnloadAfterNextPickup(__instance, on) directly - a
    // Scribe-saved per-pawn flag the mod's own hauling job logic reads to decide whether to
    // auto-queue an unload job after every pickup. No MP.RegisterSyncMethod anywhere in the
    // mod.
    //
    // Not fixed this pass: the same custom gizmo's overridden ProcessInput(Event) also
    // handles Shift+click (queue-next, via a direct `jobs.jobQueue.EnqueueFirst` call - not
    // the globally-synced TryTakeOrderedJob) and Ctrl+click (immediate unload, via
    // TryTakeOrderedJob - already covered generically). The Shift+click path is a real
    // second desync source, but it's reached through Gizmo.ProcessInput's own override, not
    // through Command_Toggle.toggleAction, so it's out of this pass's stated
    // Command_Action/Command_Toggle scope - flagged for a future pass.
    //
    // The toggleAction lambda closes over the postfix's `__instance` local -
    // RegisterLambdaDelegate. The object initializer's non-mutating `isActive` lambda is
    // ordinal 0; toggleAction is ordinal 1.
    [MpCompatFor("laredson.harvestandhaul")]
    public class HarvestAndHaul
    {
        public HarvestAndHaul(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("HarvestAndHaul.Patch_Pawn_GetGizmos");
            if (type == null)
            {
                Log.Warning("MPCompat :: HarvestAndHaul - could not find type HarvestAndHaul.Patch_Pawn_GetGizmos, skipping");
                return;
            }

            MpCompat.RegisterLambdaDelegate(type, "Postfix", 1);
        }
    }
}
