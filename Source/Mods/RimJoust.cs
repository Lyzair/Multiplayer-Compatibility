using System.Reflection;
using System.Collections.Generic;
using System;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // RimJoust (forti.rimjoust)
    // <see href="https://github.com/RimJoust/RimJoust"/> (the mod repo)
    //
    // Root cause: TournamentManager (a GameComponent - runs identically for every client as
    // part of the deterministic tick loop) resolves a spectator's tournament bet with
    // `var map = _betFighter.MapHeld ?? Find.AnyPlayerHomeMap ?? Find.CurrentMap;` in
    // ResolveBet(Pawn winner) (Source/Tournament/TournamentManager.cs:1706, called from
    // ResolveBout -> TournamentTick, itself driven from GameComponentTick). The map is then
    // used to spawn the bet's silver payout (PaySilver). Find.CurrentMap is a client-local
    // "which map is my camera looking at" property - if the bet fighter isn't currently
    // spawned (MapHeld null) and the game somehow has no player home map either, each client
    // would resolve a different (or null) map for the same deterministic payout, spawning the
    // silver on a different map per client or skipping it entirely on whichever client isn't
    // looking at a map right now.
    //
    // Fix: PatchingUtilities.ReplaceCurrentMapUsage on ResolveBet(Pawn winner) - the generic
    // transpiler's parameter-shape scan already handles this without any custom code, since
    // Pawn is a Thing and the method's own `winner` parameter is exactly the right
    // replacement: PaySilver is only ever called once winner == _betFighter has already been
    // checked, so `winner.Map` is equivalent to `_betFighter.Map` on the branch that matters.
    //
    // RefundBet() has the identical fallback chain (TournamentManager.cs:1725) but takes no
    // parameters and its declaring type (GameComponent) isn't one of the shapes the generic
    // transpiler recognizes (Thing/ThingComp/Hediff/HediffComp/GameCondition/MapComponent/
    // IncidentParms) - left unpatched rather than writing a bespoke transpiler for it. Lower
    // severity than ResolveBet: it only fires on tournament-round cleanup, and the
    // Find.CurrentMap fallback only matters at all when both _betFighter.MapHeld and
    // Find.AnyPlayerHomeMap are null (fighter despawned with no player home map anywhere) -
    // narrow enough to be worth documenting rather than blocking this patch on it.
    //
    // Player input: none of RimJoust's gizmos, float menus or window buttons are synced by the mod.
    // Synced here as the methods they call. Since 1.8.4 every event (tournament, grand, melee,
    // archery) starts from Dialog_SelectKnights: its TryStart writes the squire/jouster/guest
    // flags (SetSquire/SetJouster/SetGuestEnrolled(Pawn, bool)) and then calls
    // TryStartTournamentWith/TryStartGrandWith(Map, List<Pawn>, List<Pawn>, Dictionary<Pawn, Pawn>,
    // HashSet<Pawn>) or MeleeBrawl/ArcheryContest.TryStart - all synced; the mount picks inside
    // the dialog are dialog-local until then. A synced call returns false on the sending side,
    // so a postfix closes the dialog in MP (otherwise it stays open after a successful start).
    // Board gizmos: ToggleGuestArrivals, CancelTournament, Melee/Archery.Cancel(),
    // Grand.Cancel(TournamentManager). Bracket window: TryPlaceBet. Melee arena radius buttons
    // (lambda ordinals 0 = +1, 1 = -1) and AutoFit; joust spot show-marker toggle (ordinal 1, 0
    // is its isActive getter). The quintain's "Train" option only orders a job, which MP syncs.
    // The guide window only selects/jumps/opens the dialog (UI-local).
    // 1.8.4 removed the pawn role gizmos (ToggleSquire/ToggleJouster/ToggleGuestEnrollment/
    // ToggleRoleGizmos) and TryStartTournamentFromMap/TryStartGrandFromMap; a missing member now
    // logs a warning and the rest still registers (before, the first missing name threw and
    // left every RimJoust action unsynced).
    [MpCompatFor("forti.rimjoust")]
    public class RimJoust
    {
        public RimJoust(ModContentPack mod)
        {
            PatchingUtilities.ReplaceCurrentMapUsage("RimJoust.Tournament.TournamentManager:ResolveBet");
            // RefundBet: `_betFighter.MapHeld ?? Find.AnyPlayerHomeMap ?? Find.CurrentMap` picks the map the
            // refund silver is paid on (sync-lint sim-input); the generic transpiler has no map source for a
            // GameComponent, so the CurrentMap fallback becomes null in MP (no refund map: nothing paid, alike).
            var refundBet = AccessTools.DeclaredMethod("RimJoust.Tournament.TournamentManager:RefundBet");
            if (refundBet == null)
                Log.Warning("MPCompat :: RimJoust - could not find TournamentManager:RefundBet, its CurrentMap fallback stays");
            else
                MpCompat.harmony.Patch(refundBet, transpiler: new HarmonyMethod(typeof(RimJoust), nameof(CurrentMapToNullInMp)));
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static FastInvokeHandler managerInstance;
        private static FastInvokeHandler meleeGetter;
        private static FastInvokeHandler archeryGetter;
        private static FastInvokeHandler grandGetter;

        private static void Init()
        {
            var manager = AccessTools.TypeByName("RimJoust.Tournament.TournamentManager");
            if (manager == null)
            {
                Log.Warning("MPCompat :: RimJoust - could not find type RimJoust.Tournament.TournamentManager, skipping");
                return;
            }

            managerInstance = MethodInvoker.GetHandler(AccessTools.PropertyGetter(manager, "Instance"));
            meleeGetter = MethodInvoker.GetHandler(AccessTools.PropertyGetter(manager, "Melee"));
            archeryGetter = MethodInvoker.GetHandler(AccessTools.PropertyGetter(manager, "Archery"));
            grandGetter = MethodInvoker.GetHandler(AccessTools.PropertyGetter(manager, "Grand"));

            foreach (var method in new[]
                     {
                         "SetSquire", "SetJouster", "SetGuestEnrolled", "ToggleGuestArrivals", "CancelTournament",
                         "TryStartTournamentWith", "TryStartGrandWith", "TryPlaceBet",
                     })
                TryRegister(manager, method);

            var melee = AccessTools.TypeByName("RimJoust.Tournament.MeleeBrawl");
            if (melee != null)
            {
                MP.RegisterSyncWorker<object>(SyncMelee, melee);
                TryRegister(melee, "TryStart");
                TryRegister(melee, "Cancel");
            }
            else Log.Warning("MPCompat :: RimJoust - could not find type RimJoust.Tournament.MeleeBrawl");

            var archery = AccessTools.TypeByName("RimJoust.Tournament.ArcheryContest");
            if (archery != null)
            {
                MP.RegisterSyncWorker<object>(SyncArchery, archery);
                TryRegister(archery, "TryStart");
                TryRegister(archery, "Cancel");
            }
            else Log.Warning("MPCompat :: RimJoust - could not find type RimJoust.Tournament.ArcheryContest");

            var grand = AccessTools.TypeByName("RimJoust.Tournament.GrandTournament");
            if (grand != null)
            {
                MP.RegisterSyncWorker<object>(SyncGrand, grand);
                TryRegister(grand, "Cancel");
            }
            else Log.Warning("MPCompat :: RimJoust - could not find type RimJoust.Tournament.GrandTournament");

            var arena = AccessTools.TypeByName("RimJoust.Buildings.CompMeleeArena");
            TryRegisterLambdas(arena, "CompGetGizmosExtra", 0, 1);
            TryRegister(arena, "AutoFit");

            var spot = AccessTools.TypeByName("RimJoust.Buildings.Building_JoustSpot");
            TryRegisterLambdas(spot, "GetGizmos", 1);

            var dialogStart = AccessTools.Method("RimJoust.UI.Dialog_SelectKnights:TryStart");
            if (dialogStart != null)
                MpCompat.harmony.Patch(dialogStart, postfix: new HarmonyMethod(typeof(RimJoust), nameof(CloseDialogInMp)));
            else
                Log.Warning("MPCompat :: RimJoust - could not find Dialog_SelectKnights:TryStart, the knight dialog stays open after a start in MP");
        }

        private static void TryRegister(Type type, string method)
        {
            var target = type == null ? null : AccessTools.Method(type, method);
            if (target == null)
            {
                Log.Warning($"MPCompat :: RimJoust - could not find {type?.Name ?? "<missing type>"}:{method}, it stays unsynced");
                return;
            }

            MP.RegisterSyncMethod(target);
        }

        private static void TryRegisterLambdas(Type type, string parentMethod, params int[] ordinals)
        {
            if (type == null)
            {
                Log.Warning($"MPCompat :: RimJoust - could not find the type for {parentMethod} lambdas, they stay unsynced");
                return;
            }

            try
            {
                MpCompat.RegisterLambdaMethod(type, parentMethod, ordinals);
            }
            catch (Exception e)
            {
                Log.Warning($"MPCompat :: RimJoust - could not find {type.Name}:{parentMethod} lambdas ({e.Message}), they stay unsynced");
            }
        }

        // The synced start returns false on the sending side, so the dialog's own close never runs.
        private static void CloseDialogInMp(Window __instance)
        {
            if (MP.IsInMultiplayer)
                __instance.Close();
        }
        private static void SyncMelee(SyncWorker sync, ref object melee)
        {
            if (!sync.isWriting)
                melee = meleeGetter(managerInstance(null));
        }

        private static void SyncArchery(SyncWorker sync, ref object archery)
        {
            if (!sync.isWriting)
                archery = archeryGetter(managerInstance(null));
        }

        private static void SyncGrand(SyncWorker sync, ref object grand)
        {
            if (!sync.isWriting)
                grand = grandGetter(managerInstance(null));
        }

        // Find.CurrentMap is the map this player is looking at. In MP the call is replaced with null, so
        // the code takes its "no map" branch on every peer alike.
        private static IEnumerable<CodeInstruction> CurrentMapToNullInMp(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
            => instr.ReplaceMethod(AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap)),
                AccessTools.DeclaredMethod(typeof(RimJoust), nameof(CurrentMapOutsideMp)), baseMethod);

        private static Map CurrentMapOutsideMp() => MP.IsInMultiplayer ? null : Find.CurrentMap;
    }
}
