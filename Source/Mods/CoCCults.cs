using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;
using Verse.AI;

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
    //
    // Root cause 5: ReanimatedPawn.PreApplyDamage rolls UnityEngine.Random for the
    // instant brain kill of a reanimated pawn hit by cut/stab damage - simulation, per-peer RNG. Redirected to Rand.
    //
    // Root cause 6: two spells pick their target with a targeter opened from IncidentWorker execution (simulation,
    // so every peer gets it): Aspect of Cthulhu (restores/replaces a body part with a Cthulhid hediff) and
    // Transmogrify Pets (sets CompTransmogrified.IsTransmogrified). The pick lambda ran on the clicking peer only.
    // The pick is sent as the target pawn; every peer runs the lambda body on a fresh closure. Locally the closure's
    // "found" flag is set so the targeter's finish action does not re-open the spell for the next attempt.
    //
    // Root cause 7: Dialog_NameCult opens from Cult founding (simulation) on every peer and wrote the typed name to
    // the player cult on the clicking peer only. The name is sent with the dialog's map.
    //
    // Root cause 8: the altar's Worship and
    // Sacrifice tabs write the saved altar configuration on the clicking peer only - the worship schedule cells
    // (seasonSchedule[i], toggled inline in DrawTempleCard), the float-menu picks of the temp* fields (preacher,
    // executioner, offerer, sacrifice, the three deities, spell, offering size/type) and the sermon hours, plus
    // PreacherLabel's lazy tempPreacher fill. The synced TrySacrifice/TryWorshipForced/TryOffering and the
    // schedule tick read them. The temp*/hour fields are sync fields watched around both tabs' FillTab and around
    // FloatMenuOption.Chosen (the picks run from menus opened by the tab, outside FillTab) for the altar whose tab
    // was drawn last; a changed schedule cell goes out as a synced (altar, index, value). CosmicEntity (deity, not
    // a Thing) is synced by its def against WorldComponent_CosmicDeities.DeityCache (one entity per def).
    //
    // Root cause 9: WorkGiver_Investigate.JobOnThing sets MapComponent_LocalCultTracker.CurrentSeedPawn/
    // CurrentSeedTarget - from the interface too, every time the right-click menu probes the work giver. In the MP
    // interface the writes are undone; when the synced TryTakeOrderedJob of a Cults_Investigate job executes, every
    // peer sets them from the job (pawn, target B) as the probe would have.
    //
    // Root cause 10: Dialog_RenameCult.OnRenamed writes Cult.name directly on the clicking peer; it now goes
    // through SyncedNameCult. Cult gets a sync worker (index in WorldComponent_GlobalCultTracker.worldCults), so
    // Multiplayer's IRenameable loop also syncs Cult.RenamableLabel.
    //
    // Root cause 11 (realfix 2026-11-20): "Trade sanity for madness" - CultsFloatMenuPatch adds the option through
    // JecsTools' FloatMenuMakerMap.GetOptions postfix when a pawn with sanity loss right-clicks itself. Its action (local
    // function `action` in GetFloatMenus' madnessFunc, closure field `pawn`) undrafts the pawn, clears its mind, starts a
    // random mental state (Rand) and removes the sanity loss hediff - on the clicking peer only. Synced as a delegate.
    //
    // Root cause 12 (realfix 2026-11-20): Building_WombBetweenWorlds.GetInspectString -> CanSpawnPawns ->
    // SpawnedPawnsPoints prunes unspawned pawns from the saved spawnedPawns list on the peer whose inspect pane shows the
    // womb; PreventPlayerSellingThingsNearby reads the unpruned list (a dead dark young counts as "not downed") until the
    // next TickRare prune. In the MP interface the prune is skipped; TickRare prunes on every peer.
    [MpCompatFor("zal.cocc")]
    public class CoCCults
    {
        public CoCCults(ModContentPack mod)
        {
            PatchingUtilities.PatchSystemRand("CultOfCthulhu.SpellWorker_PsionicGrowth:TryExecuteWorker");
            PatchingUtilities.PatchUnityRand("CultOfCthulhu.ReanimatedPawn:PreApplyDamage");

            // Registered here, before Multiplayer's late IRenameable scan (double ExecuteWhenFinished) checks CanHandle.
            RegisterSyncWorkers();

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

            InitSpellTargeters();
            InitNameCult();
            InitAltarConfig();
            InitInvestigate();
            InitMadnessTrade();
            InitWombPrune();
        }

        #region Madness trade, womb prune

        private static void InitMadnessTrade()
        {
            var type = AccessTools.TypeByName("CultOfCthulhu.CultsFloatMenuPatch");
            if (type == null)
            {
                Log.Warning("MPCompat :: CoCCults - could not find CultOfCthulhu.CultsFloatMenuPatch, trading sanity for madness will not be synced");
                return;
            }

            var action = MpMethodUtil.GetLocalFunc(type, "GetFloatMenus", localFunc: "action");
            MP.RegisterSyncDelegate(type, action.DeclaringType!.Name, action.Name, new[] { "pawn" });
        }

        private static void InitWombPrune()
        {
            var method = AccessTools.DeclaredMethod("CultOfCthulhu.Building_WombBetweenWorlds:FilterOutUnspawnedPawns");
            if (method == null)
            {
                Log.Warning("MPCompat :: CoCCults - could not find Building_WombBetweenWorlds.FilterOutUnspawnedPawns");
                return;
            }

            MpCompat.harmony.Patch(method, prefix: new HarmonyMethod(typeof(CoCCults), nameof(PreFilterOutUnspawnedPawns)));
        }

        private static bool PreFilterOutUnspawnedPawns() => !MP.IsInMultiplayer || !MP.InInterface;

        #endregion

        #region Sync workers

        private static Type cultType;
        private static Type cosmicEntityType;
        private static Type cosmicDeitiesType;
        private static AccessTools.FieldRef<object, IList> trackerWorldCults;
        private static AccessTools.FieldRef<object, ThingDef> cosmicEntityDef;
        private static AccessTools.FieldRef<object, IDictionary> deityCache;

        private static void RegisterSyncWorkers()
        {
            cultType = AccessTools.TypeByName("CultOfCthulhu.Cult");
            globalCultTrackerType = AccessTools.TypeByName("CultOfCthulhu.WorldComponent_GlobalCultTracker");
            if (cultType != null && globalCultTrackerType != null)
            {
                trackerWorldCults = AccessTools.FieldRefAccess<IList>(globalCultTrackerType, "worldCults");
                MP.RegisterSyncWorker<object>(SyncCult, cultType);
            }
            else
                Log.Warning("MPCompat :: CoCCults - could not find Cult/WorldComponent_GlobalCultTracker, cults cannot be synced");

            cosmicEntityType = AccessTools.TypeByName("CultOfCthulhu.CosmicEntity");
            cosmicDeitiesType = AccessTools.TypeByName("CultOfCthulhu.WorldComponent_CosmicDeities");
            if (cosmicEntityType != null && cosmicDeitiesType != null)
            {
                cosmicEntityDef = AccessTools.FieldRefAccess<ThingDef>(cosmicEntityType, "def");
                deityCache = AccessTools.FieldRefAccess<IDictionary>(cosmicDeitiesType, "DeityCache");
                MP.RegisterSyncWorker<object>(SyncCosmicEntity, cosmicEntityType);
            }
            else
                Log.Warning("MPCompat :: CoCCults - could not find CosmicEntity/WorldComponent_CosmicDeities, deities cannot be synced");
        }

        private static void SyncCult(SyncWorker sync, ref object cult)
        {
            var tracker = Find.World?.GetComponent(globalCultTrackerType);
            var cults = tracker == null ? null : trackerWorldCults(tracker);
            if (sync.isWriting)
                sync.Write(cult == null || cults == null ? -1 : cults.IndexOf(cult));
            else
            {
                var index = sync.Read<int>();
                cult = cults != null && index >= 0 && index < cults.Count ? cults[index] : null;
            }
        }

        private static void SyncCosmicEntity(SyncWorker sync, ref object entity)
        {
            if (sync.isWriting)
            {
                sync.Write(entity == null ? null : cosmicEntityDef(entity));
                return;
            }

            var def = sync.Read<ThingDef>();
            entity = null;
            var deities = def == null ? null : Find.World?.GetComponent(cosmicDeitiesType);
            var cache = deities == null ? null : deityCache(deities);
            if (cache == null)
                return;
            foreach (var key in cache.Keys)
            {
                if (cosmicEntityDef(key) == def)
                {
                    entity = key;
                    return;
                }
            }
        }

        #endregion

        #region Altar configuration

        private static Type altarType;
        private static ISyncField[] altarFields;
        private static AccessTools.FieldRef<object, List<int>> altarSeasonSchedule;
        private static Thing lastDrawnAltar;

        private static void InitAltarConfig()
        {
            altarType = AccessTools.TypeByName("CultOfCthulhu.Building_SacrificialAltar");
            var worshipTab = AccessTools.TypeByName("CultOfCthulhu.ITab_Worship");
            var sacrificeTab = AccessTools.TypeByName("CultOfCthulhu.ITab_Sacrifice");
            if (altarType == null || worshipTab == null || sacrificeTab == null || cosmicEntityType == null)
            {
                Log.Warning("MPCompat :: CoCCults - could not find Building_SacrificialAltar/ITab_Worship/ITab_Sacrifice/CosmicEntity, altar settings will not be synced");
                return;
            }

            altarFields =
            [
                MP.RegisterSyncField(altarType, "tempCurrentWorshipDeity"),
                MP.RegisterSyncField(altarType, "tempCurrentOfferingDeity"),
                MP.RegisterSyncField(altarType, "tempCurrentSacrificeDeity"),
                MP.RegisterSyncField(altarType, "tempCurrentSpell"),
                MP.RegisterSyncField(altarType, "tempExecutioner"),
                MP.RegisterSyncField(altarType, "tempOfferer"),
                MP.RegisterSyncField(altarType, "tempSacrifice"),
                MP.RegisterSyncField(altarType, "tempOfferingSize"),
                MP.RegisterSyncField(altarType, "tempOfferingType"),
                MP.RegisterSyncField(altarType, "morningHour"),
                MP.RegisterSyncField(altarType, "eveningHour"),
                // PreacherLabel fills an empty preacher every frame the tab draws; buffered so the peer keeps its
                // value until the change goes out instead of re-sending it each frame.
                MP.RegisterSyncField(altarType, "tempPreacher").SetBufferChanges(),
            ];
            altarSeasonSchedule = AccessTools.FieldRefAccess<List<int>>(altarType, "seasonSchedule");

            MP.RegisterSyncMethod(typeof(CoCCults), nameof(SyncedSetSchedule));
            var prefix = new HarmonyMethod(typeof(CoCCults), nameof(PreAltarTab));
            var postfix = new HarmonyMethod(typeof(CoCCults), nameof(PostAltarTab));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(worshipTab, "FillTab"), prefix: prefix, postfix: postfix);
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(sacrificeTab, "FillTab"), prefix: prefix, postfix: postfix);
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(FloatMenuOption), nameof(FloatMenuOption.Chosen)),
                prefix: new HarmonyMethod(typeof(CoCCults), nameof(PreFloatMenuChosen)),
                postfix: new HarmonyMethod(typeof(CoCCults), nameof(PostFloatMenuChosen)));
        }

        private static void WatchAltar(Thing altar)
        {
            foreach (var field in altarFields)
                field.Watch(altar);
        }

        private static void PreAltarTab(ref (Thing altar, int[] schedule)? __state)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return;
            var altar = Find.Selector.SingleSelectedThing;
            if (altar == null || !altarType.IsInstanceOfType(altar))
                return;

            lastDrawnAltar = altar;
            MP.WatchBegin();
            WatchAltar(altar);
            __state = (altar, altarSeasonSchedule(altar)?.ToArray());
        }

        private static void PostAltarTab((Thing altar, int[] schedule)? __state)
        {
            if (__state is not { } state)
                return;
            MP.WatchEnd();

            var schedule = altarSeasonSchedule(state.altar);
            if (state.schedule == null || schedule == null || schedule.Count != state.schedule.Length)
                return;
            for (var i = 0; i < schedule.Count; i++)
            {
                var value = schedule[i];
                if (value == state.schedule[i])
                    continue;
                schedule[i] = state.schedule[i];
                SyncedSetSchedule(state.altar, i, value);
            }
        }

        private static void SyncedSetSchedule(Thing altar, int index, int value)
        {
            var schedule = altar == null ? null : altarSeasonSchedule(altar);
            if (schedule != null && index >= 0 && index < schedule.Count)
                schedule[index] = value;
        }

        // The tab's pick menus run their actions from FloatMenu, after FillTab returned.
        private static void PreFloatMenuChosen(ref Thing __state)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return;
            var altar = lastDrawnAltar;
            if (altar == null || !altar.Spawned)
                return;

            MP.WatchBegin();
            WatchAltar(altar);
            __state = altar;
        }

        private static void PostFloatMenuChosen(Thing __state)
        {
            if (__state != null)
                MP.WatchEnd();
        }

        #endregion

        #region Investigate

        private static Type localCultTrackerType;
        private static AccessTools.FieldRef<object, Pawn> trackerSeedPawn;
        private static AccessTools.FieldRef<object, Thing> trackerSeedTarget;
        private static AccessTools.FieldRef<Pawn_JobTracker, Pawn> jobTrackerPawn;
        private static JobDef investigateJob;

        private static void InitInvestigate()
        {
            var workGiverType = AccessTools.TypeByName("CultOfCthulhu.WorkGiver_Investigate");
            localCultTrackerType = AccessTools.TypeByName("CultOfCthulhu.MapComponent_LocalCultTracker");
            investigateJob = DefDatabase<JobDef>.GetNamedSilentFail("Cults_Investigate");
            if (workGiverType == null || localCultTrackerType == null || investigateJob == null)
            {
                Log.Warning("MPCompat :: CoCCults - could not find WorkGiver_Investigate/MapComponent_LocalCultTracker/Cults_Investigate, investigating will not be synced");
                return;
            }

            trackerSeedPawn = AccessTools.FieldRefAccess<Pawn>(localCultTrackerType, "CurrentSeedPawn");
            trackerSeedTarget = AccessTools.FieldRefAccess<Thing>(localCultTrackerType, "CurrentSeedTarget");
            jobTrackerPawn = AccessTools.FieldRefAccess<Pawn_JobTracker, Pawn>("pawn");

            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(workGiverType, "JobOnThing"),
                prefix: new HarmonyMethod(typeof(CoCCults), nameof(PreInvestigateJobOnThing)),
                postfix: new HarmonyMethod(typeof(CoCCults), nameof(PostInvestigateJobOnThing)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryTakeOrderedJob)),
                prefix: new HarmonyMethod(typeof(CoCCults), nameof(PreTryTakeOrderedJob)));
        }

        private static void PreInvestigateJobOnThing(Pawn pawn, ref (object tracker, Pawn pawn, Thing target)? __state)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return;
            var tracker = pawn?.MapHeld?.GetComponent(localCultTrackerType);
            if (tracker != null)
                __state = (tracker, trackerSeedPawn(tracker), trackerSeedTarget(tracker));
        }

        private static void PostInvestigateJobOnThing((object tracker, Pawn pawn, Thing target)? __state)
        {
            if (__state is not { } state)
                return;
            trackerSeedPawn(state.tracker) = state.pawn;
            trackerSeedTarget(state.tracker) = state.target;
        }

        // Runs when the synced ordered job executes on every peer; the interface-side write was undone above.
        private static void PreTryTakeOrderedJob(Pawn_JobTracker __instance, Job job)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand || job?.def != investigateJob)
                return;
            var pawn = jobTrackerPawn(__instance);
            var target = job.targetB.Thing;
            var tracker = target == null ? null : pawn?.MapHeld?.GetComponent(localCultTrackerType);
            if (tracker == null)
                return;
            trackerSeedPawn(tracker) = pawn;
            trackerSeedTarget(tracker) = target;
        }

        #endregion

        #region Spell targeters

        private static MethodInfo aspectPickLambda;
        private static AccessTools.FieldRef<object, bool> aspectFoundPawn;
        private static MethodInfo transmogrifyPickLambda;
        private static AccessTools.FieldRef<object, bool> transmogrifyFoundTarget;
        private static AccessTools.FieldRef<object, Pawn> transmogrifyPawn;
        private static Type transmogrifiedCompType;

        private static void InitSpellTargeters()
        {
            var aspectType = AccessTools.TypeByName("CultOfCthulhu.SpellWorker_AspectOfCthulhu");
            var transmogrifyType = AccessTools.TypeByName("CultOfCthulhu.SpellWorker_TransmogrifyPets");
            transmogrifiedCompType = AccessTools.TypeByName("CultOfCthulhu.CompTransmogrified");
            if (aspectType == null || transmogrifyType == null || transmogrifiedCompType == null)
            {
                Log.Warning("MPCompat :: CoCCults - could not find SpellWorker_AspectOfCthulhu/SpellWorker_TransmogrifyPets/CompTransmogrified, their targets will not be synced");
                return;
            }

            aspectPickLambda = MpMethodUtil.GetLambda(aspectType, "ApplyAspect", lambdaOrdinal: 0);
            aspectFoundPawn = AccessTools.FieldRefAccess<bool>(aspectPickLambda.DeclaringType, "foundPawn");
            transmogrifyPickLambda = MpMethodUtil.GetLambda(transmogrifyType, "Transmogrify", lambdaOrdinal: 0);
            transmogrifyFoundTarget = AccessTools.FieldRefAccess<bool>(transmogrifyPickLambda.DeclaringType, "foundTarget");
            transmogrifyPawn = AccessTools.FieldRefAccess<Pawn>(transmogrifyPickLambda.DeclaringType, "pawn");

            MP.RegisterSyncMethod(typeof(CoCCults), nameof(SyncedAspectPick));
            MP.RegisterSyncMethod(typeof(CoCCults), nameof(SyncedTransmogrifyPick));
            MpCompat.harmony.Patch(aspectPickLambda, prefix: new HarmonyMethod(typeof(CoCCults), nameof(PreAspectPick)));
            MpCompat.harmony.Patch(transmogrifyPickLambda, prefix: new HarmonyMethod(typeof(CoCCults), nameof(PreTransmogrifyPick)));
        }

        private static bool PreAspectPick(object __instance, object[] __args)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (__args[0] is LocalTargetInfo { Thing: Pawn target })
            {
                aspectFoundPawn(__instance) = true;
                SyncedAspectPick(target);
            }
            return false;
        }

        private static void SyncedAspectPick(Pawn target)
        {
            if (target == null)
                return;
            var closure = RuntimeHelpers.GetUninitializedObject(aspectPickLambda.DeclaringType);
            aspectPickLambda.Invoke(closure, [new LocalTargetInfo(target)]);
        }

        private static bool PreTransmogrifyPick(object __instance, object[] __args)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (__args[0] is LocalTargetInfo { Thing: Pawn { RaceProps.Animal: true } target }
                && target.AllComps.Any(c => transmogrifiedCompType.IsInstanceOfType(c)))
            {
                transmogrifyFoundTarget(__instance) = true;
                transmogrifyPawn(__instance) = target;
                SyncedTransmogrifyPick(target);
            }
            return false;
        }

        private static void SyncedTransmogrifyPick(Pawn target)
        {
            if (target == null)
                return;
            var closure = RuntimeHelpers.GetUninitializedObject(transmogrifyPickLambda.DeclaringType);
            transmogrifyPickLambda.Invoke(closure, [new LocalTargetInfo(target)]);
        }

        #endregion

        #region Cult naming

        private static AccessTools.FieldRef<object, Map> nameCultDialogMap;
        private static Type globalCultTrackerType;
        private static FastInvokeHandler playerCultGetter;
        private static AccessTools.FieldRef<object, string> cultName;

        private static void InitNameCult()
        {
            var dialogType = AccessTools.TypeByName("CultOfCthulhu.Dialog_NameCult");
            globalCultTrackerType ??= AccessTools.TypeByName("CultOfCthulhu.WorldComponent_GlobalCultTracker");
            cultType ??= AccessTools.TypeByName("CultOfCthulhu.Cult");
            var playerCult = globalCultTrackerType == null ? null : AccessTools.DeclaredPropertyGetter(globalCultTrackerType, "PlayerCult");
            if (dialogType == null || cultType == null || playerCult == null)
            {
                Log.Warning("MPCompat :: CoCCults - could not find Dialog_NameCult/Cult/WorldComponent_GlobalCultTracker.PlayerCult, cult names will not be synced");
                return;
            }

            nameCultDialogMap = AccessTools.FieldRefAccess<Map>(dialogType, "map");
            playerCultGetter = MethodInvoker.GetHandler(playerCult);
            cultName = AccessTools.FieldRefAccess<string>(cultType, "name");

            MP.RegisterSyncMethod(typeof(CoCCults), nameof(SyncedNameCult));

            var renameDialogType = AccessTools.TypeByName("CultOfCthulhu.Dialog_RenameCult");
            if (renameDialogType == null)
                Log.Warning("MPCompat :: CoCCults - could not find Dialog_RenameCult, cult renames will not be synced");
            else
            {
                renameCultDialogMap = AccessTools.FieldRefAccess<Map>(renameDialogType, "map");
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(renameDialogType, "OnRenamed"),
                    prefix: new HarmonyMethod(typeof(CoCCults), nameof(PreRenameCult)));
            }
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(dialogType, "DoWindowContents"),
                prefix: new HarmonyMethod(typeof(CoCCults), nameof(PreNameCultContents)),
                postfix: new HarmonyMethod(typeof(CoCCults), nameof(PostNameCultContents)));
        }

        private static AccessTools.FieldRef<object, Map> renameCultDialogMap;

        private static bool PreRenameCult(Window __instance, string name)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            var map = renameCultDialogMap(__instance);
            if (map != null)
                SyncedNameCult(map, name);
            return false;
        }

        private static object PlayerCult()
        {
            var tracker = Find.World?.GetComponent(globalCultTrackerType);
            return tracker == null ? null : playerCultGetter(tracker);
        }

        private static void PreNameCultContents(ref (object cult, string name)? __state)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return;
            var cult = PlayerCult();
            if (cult != null)
                __state = (cult, cultName(cult));
        }

        private static void PostNameCultContents(Window __instance, (object cult, string name)? __state)
        {
            if (__state is not { } state)
                return;
            var (cult, oldName) = state;
            var newName = cultName(cult);
            if (newName == oldName)
                return;

            cultName(cult) = oldName;
            SyncedNameCult(nameCultDialogMap(__instance), newName);
        }

        private static void SyncedNameCult(Map map, string name)
        {
            if (name.NullOrEmpty())
                return;
            var cult = PlayerCult();
            if (cult != null)
                cultName(cult) = name;
        }

        #endregion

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
