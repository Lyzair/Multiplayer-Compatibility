using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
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
    //
    // Root cause 3 - the mod's own pawn-transporter loading dialog: Dialog_LoadTransportersPawn
    // (CultOfCthulhu/Dialog_LoadTransportersPawn.cs, opened from
    // Command_LoadToTransporterPawn) is a copy of an old vanilla Dialog_LoadTransporters, but MP's session
    // handling only covers vanilla's dialog. Its TryAccept (and the dev "load instantly" button) assigns a
    // new transporter group id, fills each CompTransporterPawn.leftToLoad, makes a
    // LordJob_LoadAndEnterTransportersPawn lord and ends the pawns' jobs on the clicking client only. The
    // dialog stays local; Accept sends the final selection (transporters + per-transferable things and
    // counts) and every peer rebuilds the transferables and runs TryAccept on a hidden dialog instance.
    // The transporter's "Cancel load" gizmo lambda calls CancelLoad() directly and is synced as well.
    //
    // Root cause 4 - the Byakhee launch: CompLaunchablePawn's take-off gizmo opens the world targeter, and
    // every destination (direct pick, float menu option, "contents will be lost") ends in
    // CompLaunchablePawn.TryLaunch(tile, PawnFlyerArrivalAction), which despawns the pawns into
    // PawnFlyersLeaving skyfallers on the clicking client only. Synced the way MP syncs vanilla
    // CompLaunchable.TryLaunch: the arrival action is sent exposed (every PawnFlyerArrivalAction subclass is
    // IExposable with a parameterless constructor and saves all its fields; null = contents lost).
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

            InitLoadTransporters();

            var launchableType = AccessTools.TypeByName("CultOfCthulhu.CompLaunchablePawn");
            if (launchableType == null)
                Log.Warning("MPCompat :: CoCCults - could not find CultOfCthulhu.CompLaunchablePawn, launching will not be synced");
            else
                MP.RegisterSyncMethod(launchableType, "TryLaunch").ExposeParameter(1);
        }

        private static Type loadDialogType;
        private static Type transporterCompType;
        private static AccessTools.FieldRef<object, List<TransferableOneWay>> loadDialogTransferables;
        private static AccessTools.FieldRef<object, Map> loadDialogMap;
        private static AccessTools.FieldRef<object, IList> loadDialogTransporters;
        private static FastInvokeHandler loadDialogCheckForErrors;
        private static MethodInfo loadDialogTryAccept;
        private static MethodInfo loadDialogLoadInstantly;

        private static void InitLoadTransporters()
        {
            loadDialogType = AccessTools.TypeByName("CultOfCthulhu.Dialog_LoadTransportersPawn");
            transporterCompType = AccessTools.TypeByName("CultOfCthulhu.CompTransporterPawn");
            if (loadDialogType == null || transporterCompType == null)
            {
                Log.Warning("MPCompat :: CoCCults - could not find Dialog_LoadTransportersPawn/CompTransporterPawn, loading transporters will not be synced");
                return;
            }

            MpCompat.RegisterLambdaMethod(transporterCompType, "CompGetGizmosExtra", 0); // Cancel load

            loadDialogTransferables = AccessTools.FieldRefAccess<List<TransferableOneWay>>(loadDialogType, "transferables");
            loadDialogMap = AccessTools.FieldRefAccess<Map>(loadDialogType, "map");
            loadDialogTransporters = AccessTools.FieldRefAccess<IList>(loadDialogType, "transporters");
            loadDialogCheckForErrors = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(loadDialogType, "CheckForErrors"));
            loadDialogTryAccept = AccessTools.DeclaredMethod(loadDialogType, "TryAccept");
            loadDialogLoadInstantly = AccessTools.DeclaredMethod(loadDialogType, "DebugTryLoadInstantly");

            MP.RegisterSyncMethod(typeof(CoCCults), nameof(SyncedLoadTransporters));
            MpCompat.harmony.Patch(loadDialogTryAccept, prefix: new HarmonyMethod(typeof(CoCCults), nameof(PreTryAccept)));
            MpCompat.harmony.Patch(loadDialogLoadInstantly, prefix: new HarmonyMethod(typeof(CoCCults), nameof(PreLoadInstantly)));
        }

        private static bool PreTryAccept(Window __instance, ref bool __result)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            // Validate locally first so the clicking player gets the error messages and the dialog stays open.
            var pawns = TransferableUtility.GetPawnsFromTransferables(loadDialogTransferables(__instance));
            if (!(bool)loadDialogCheckForErrors(__instance, pawns))
            {
                __result = false;
                return false;
            }

            SendSelection(__instance, false);
            __result = true;
            return false;
        }

        private static bool PreLoadInstantly(Window __instance, ref bool __result)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            SendSelection(__instance, true);
            __result = true;
            return false;
        }

        private static void SendSelection(Window dialog, bool instantly)
        {
            var transporters = loadDialogTransporters(dialog).Cast<ThingComp>().ToList();
            var things = new List<Thing>();
            var thingCounts = new List<int>();
            var transferCounts = new List<int>();
            foreach (var transferable in loadDialogTransferables(dialog))
            {
                if (transferable.CountToTransfer <= 0)
                    continue;
                things.AddRange(transferable.things);
                thingCounts.Add(transferable.things.Count);
                transferCounts.Add(transferable.CountToTransfer);
            }

            SyncedLoadTransporters(loadDialogMap(dialog), transporters, things, thingCounts, transferCounts, instantly);
        }

        // Rebuilds the dialog's state on a dialog that is never opened and runs the mod's own TryAccept /
        // DebugTryLoadInstantly on it. Zero-count transferables are left out: they take no part in either
        // (AssignTransferablesToRandomTransporters only loads counts above zero, and the max-count pick
        // returns the same first maximum without them).
        private static void SyncedLoadTransporters(Map map, List<ThingComp> transporters, List<Thing> things, List<int> thingCounts, List<int> transferCounts, bool instantly)
        {
            if (map == null || transporters == null)
                return;

            var typedTransporters = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(transporterCompType));
            foreach (var comp in transporters)
            {
                if (comp != null && transporterCompType.IsInstanceOfType(comp))
                    typedTransporters.Add(comp);
            }
            if (typedTransporters.Count == 0)
                return;

            var transferables = new List<TransferableOneWay>();
            var thingIndex = 0;
            for (var i = 0; i < thingCounts.Count; i++)
            {
                var transferable = new TransferableOneWay();
                for (var j = 0; j < thingCounts[i] && thingIndex < things.Count; j++, thingIndex++)
                {
                    var thing = things[thingIndex];
                    if (thing is { Destroyed: false })
                        transferable.things.Add(thing);
                }
                if (!transferable.HasAnyThing)
                    continue;
                transferable.ForceTo(Math.Min(transferCounts[i], transferable.MaxCount));
                if (transferable.CountToTransfer > 0)
                    transferables.Add(transferable);
            }
            if (transferables.Count == 0)
                return;

            var dialog = Activator.CreateInstance(loadDialogType, map, typedTransporters);
            loadDialogTransferables(dialog) = transferables;
            (instantly ? loadDialogLoadInstantly : loadDialogTryAccept).Invoke(dialog, Array.Empty<object>());
        }
    }
}
