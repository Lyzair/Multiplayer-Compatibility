using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Call of Cthulhu - Cults (Continued) (zal.cocc)
    //
    // Root cause 1 - unseeded System.Random determining a real gameplay outcome:
    // SpellWorker_PsionicGrowth.TryExecuteWorker (in
    // CultOfCthulhu/SpellWorker_PsionicGrowth.cs - the mod ships no
    // source, this is a decompile) rolls `new Random().Next(1, 100)` to pick which of three
    // damage types (Cut/Blunt/Bite, each with its own Rand.Range magnitude) is dealt to the
    // executioner pawn's head, then adds a Hediff. The roll itself is unseeded wall-clock RNG, so
    // which branch each client takes - and thus what damage/hediff is applied - diverges per
    // client. See Docs/mods/mp-desync-unsynced-rng.md for the general pattern.
    //
    // Root cause 2 - unsynced gizmo/dialog actions mutating Scribe-saved state:
    // Building_SacrificialAltar (CultOfCthulhu/Building_SacrificialAltar.cs)
    // wires nine gizmos directly to bound instance methods (`action = TrySacrifice`, etc., not
    // lambdas) that mutate the altar's ritual-state-machine fields (currentSacrificeState,
    // currentFunction, toBePrunedAndRepaired - all read back by CompGetGizmosExtra/Tick and some
    // Scribe-saved) with zero MP.RegisterSyncMethod anywhere:
    //  - TryUpgrade -> Upgrade() replaces the altar building via ReplaceAltarWith.
    //  - TrySacrifice / CancelSacrifice / TryWorshipForced / CancelWorship / TryOffering /
    //    CancelOffering drive the sacrifice/worship/offering ritual state machine.
    //  - PruneAndRepairToggle flips toBePrunedAndRepaired.
    //  - NightmareEvent replaces the altar with the Nightmare variant.
    // (GiveReport was checked and excluded - it only opens a client-local read-only Dialog_MessageBox,
    // no state mutation. Building_TotemFertility's MakeMatchingGrowZone gizmo was also checked and
    // excluded - it calls Designator.DesignateMultiCell, which Multiplayer's own core
    // DesignatorPatches.DesignateMultiCell already syncs generically for any Designator subclass
    // while Multiplayer.InInterface is true, so it's not a gap here.)
    [MpCompatFor("zal.cocc")]
    public class CoCCults
    {
        public CoCCults(ModContentPack mod)
        {
            PatchingUtilities.PatchSystemRand("CultOfCthulhu.SpellWorker_PsionicGrowth:TryExecuteWorker");

            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("CultOfCthulhu.Building_SacrificialAltar");
            if (type == null)
            {
                Log.Warning("MPCompat :: CoCCults - could not find type CultOfCthulhu.Building_SacrificialAltar, skipping");
                return;
            }

            MP.RegisterSyncMethod(AccessTools.Method(type, "TryUpgrade"));
            MP.RegisterSyncMethod(AccessTools.Method(type, "TrySacrifice"));
            MP.RegisterSyncMethod(AccessTools.Method(type, "CancelSacrifice"));
            MP.RegisterSyncMethod(AccessTools.Method(type, "TryWorshipForced"));
            MP.RegisterSyncMethod(AccessTools.Method(type, "CancelWorship"));
            MP.RegisterSyncMethod(AccessTools.Method(type, "TryOffering"));
            MP.RegisterSyncMethod(AccessTools.Method(type, "CancelOffering"));
            MP.RegisterSyncMethod(AccessTools.Method(type, "PruneAndRepairToggle"));
            MP.RegisterSyncMethod(AccessTools.Method(type, "NightmareEvent"));
        }
    }
}
