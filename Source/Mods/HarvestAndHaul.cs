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
    // The toggleAction lambda closes over the postfix's `__instance` local -
    // RegisterLambdaDelegate. The object initializer's non-mutating `isActive` lambda is
    // ordinal 0; toggleAction is ordinal 1.
    //
    // The custom gizmo's overridden ProcessInput(Event) also handles modifier clicks:
    //   Ctrl+click (immediate unload) calls Pawn_JobTracker.TryTakeOrderedJob, which MP
    //   syncs globally (SyncMethods.cs) - already covered generically, including the
    //   negative-interface-job-ID fix in TryTakeOrderedJob_Prefix.
    //   Shift+click (queue unload next) used to call TryQueueNextUnload directly - a raw
    //   `jobQueue.EnqueueFirst(JobMaker.MakeJob(...))` that no sync covers, so the job was
    //   created on the clicking side only. Registered as a SyncMethod below (Desync-01,
    //   2026-10-11): MP broadcasts the invocation from interface context, and at command
    //   execution all sides run TryQueueNextUnload, where MakeJob (inside command
    //   execution, not interface) draws a real positive job ID identically everywhere.
    //
    // Not fixable from this patch - the tick path: HAH_GameComponent.ProcessQueuedHauling
    // (GameComponentTick) and EnsureUnloadQueued both create the same unload job via a raw
    // jobQueue.EnqueueFirst, driven entirely by per-side runtime dictionaries
    // (_watching, _harvested, _harvestStartTick, _haulRetryAfter,
    // _autoUnloadAfterNextPickup, _lastYieldPickupTick) that are neither Scribed
    // (ExposeData saves nothing, so they are also lost on save/load and rebuilt empty on an
    // MP join) nor synced, and are invisible to MP checksums. Any earlier one-sided write
    // to them surfaces ticks later as a one-sided job creation and a nextJobID desync: in
    // Desync-01 the host alone created HAH_UnloadHarvestInventory job 70940 for pawn
    // Thing_Human2677 (Roman) at tick 226463 (his (tick + thingIDNumber) % 60 stagger tick,
    // right after a draft/undraft cycle cancelled his queued unload) while the client
    // skipped the trigger - persistent nextJobID 70939 != 70940. Tick-context decisions
    // cannot be synced from a compat patch; the fix belongs in the mod (Scribe the caches,
    // or derive the trigger from synced state). Documented in Docs/tracking/ISSUES.md.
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

            // Shift+click "queue unload next": TryQueueNextUnload(Pawn) on the private
            // nested HAH_CommandUnloadOnceOrNow class (Patches_PawnGizmos.cs). Cancel a
            // replayed command whose pawn reference no longer resolves instead of letting
            // the method throw on a null pawn mid-command.
            var commandType = AccessTools.TypeByName("HarvestAndHaul.Patch_Pawn_GetGizmos+HAH_CommandUnloadOnceOrNow");
            if (commandType == null)
            {
                Log.Warning("MPCompat :: HarvestAndHaul - could not find type HarvestAndHaul.Patch_Pawn_GetGizmos+HAH_CommandUnloadOnceOrNow, Shift+click queue-next stays unsynced");
            }
            else
            {
                MP.RegisterSyncMethod(commandType, "TryQueueNextUnload")
                    .CancelIfAnyArgNull();
            }
        }
    }
}
