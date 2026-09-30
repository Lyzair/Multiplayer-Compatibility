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
    // Player input: none of RimJoust's gizmos, float menus or bracket-window buttons were synced.
    // Synced here as the methods they call - TournamentManager's role/guest toggles, tournament
    // start/cancel and TryPlaceBet; TryStart/Cancel on its MeleeBrawl, ArcheryContest and
    // GrandTournament (sync workers resolve them through TournamentManager.Instance); the melee
    // arena's radius buttons (lambda ordinals 0 = +1, 1 = -1) and AutoFit; the joust spot's
    // show-marker toggle (ordinal 1, 0 is its isActive getter). The quintain's "Train" option
    // only orders a job, which MP syncs itself.
    [MpCompatFor("forti.rimjoust")]
    public class RimJoust
    {
        public RimJoust(ModContentPack mod)
        {
            PatchingUtilities.ReplaceCurrentMapUsage("RimJoust.Tournament.TournamentManager:ResolveBet");
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static FastInvokeHandler managerInstance;
        private static FastInvokeHandler meleeGetter;
        private static FastInvokeHandler archeryGetter;
        private static FastInvokeHandler grandGetter;

        private static void Init()
        {
            var manager = AccessTools.TypeByName("RimJoust.Tournament.TournamentManager");
            managerInstance = MethodInvoker.GetHandler(AccessTools.PropertyGetter(manager, "Instance"));
            meleeGetter = MethodInvoker.GetHandler(AccessTools.PropertyGetter(manager, "Melee"));
            archeryGetter = MethodInvoker.GetHandler(AccessTools.PropertyGetter(manager, "Archery"));
            grandGetter = MethodInvoker.GetHandler(AccessTools.PropertyGetter(manager, "Grand"));

            foreach (var method in new[]
                     {
                         "ToggleSquire", "ToggleJouster", "ToggleGuestEnrollment", "ToggleRoleGizmos",
                         "ToggleGuestArrivals", "CancelTournament", "TryStartTournamentFromMap",
                         "TryStartGrandFromMap", "TryPlaceBet",
                     })
                MP.RegisterSyncMethod(manager, method);

            var melee = AccessTools.TypeByName("RimJoust.Tournament.MeleeBrawl");
            MP.RegisterSyncWorker<object>(SyncMelee, melee);
            MP.RegisterSyncMethod(melee, "TryStart");
            MP.RegisterSyncMethod(melee, "Cancel");

            var archery = AccessTools.TypeByName("RimJoust.Tournament.ArcheryContest");
            MP.RegisterSyncWorker<object>(SyncArchery, archery);
            MP.RegisterSyncMethod(archery, "TryStart");
            MP.RegisterSyncMethod(archery, "Cancel");

            var grand = AccessTools.TypeByName("RimJoust.Tournament.GrandTournament");
            MP.RegisterSyncWorker<object>(SyncGrand, grand);
            MP.RegisterSyncMethod(grand, "Cancel");

            var arena = AccessTools.TypeByName("RimJoust.Buildings.CompMeleeArena");
            MpCompat.RegisterLambdaMethod(arena, "CompGetGizmosExtra", 0, 1);
            MP.RegisterSyncMethod(arena, "AutoFit");

            var spot = AccessTools.TypeByName("RimJoust.Buildings.Building_JoustSpot");
            MpCompat.RegisterLambdaMethod(spot, "GetGizmos", 1);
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
    }
}
