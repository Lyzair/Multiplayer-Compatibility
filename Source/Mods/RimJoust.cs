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
    [MpCompatFor("forti.rimjoust")]
    public class RimJoust
    {
        public RimJoust(ModContentPack mod)
        {
            PatchingUtilities.ReplaceCurrentMapUsage("RimJoust.Tournament.TournamentManager:ResolveBet");
        }
    }
}
