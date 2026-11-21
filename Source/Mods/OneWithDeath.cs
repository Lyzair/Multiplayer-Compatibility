using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace Multiplayer.Compat
{
    // One with Death (6224y.onewithdeath)
    //
    // Root cause: Building_ObeliskEntrance.GetGizmos() (in
    // OneWithDeath/Building_ObeliskEntrance.cs - the mod ships no
    // source, this is a decompile) adds a "Collapse Link" Command_Action whose action opens a
    // vanilla Dialog_MessageBox.CreateConfirmation with its confirm callback bound directly to the
    // real instance method BeginCollapsing (not a lambda). BeginCollapsing sets `isCollapsing =
    // true` and starts a real-time countdown (reads Find.TickManager.TicksGame, schedules the
    // actual pocket-dimension collapse) - Scribe-relevant simulation state - with no
    // MP.RegisterSyncMethod* anywhere, so clicking through the confirmation only starts the
    // countdown on the clicking client.
    //
    // This is one confirmed instance out of a much larger surface (Building_ControlServitor,
    // Command_BookOfTheDead's Dialog_BookOfTheDead and its many sub-dialogs, Hediff_PawnSoul,
    // Hediff_NecroticLink, Comp_Undead, PawnComp_Necromancer, etc. all add gizmos/dialog buttons
    // too) - this mod is a strong candidate for a deeper follow-up pass, not fully audited here.
    //
    // Ownerless Building_DimensionalCore: the core is meant to be created only by the summon
    // ability, which sets ownerSoulID. One spawned any other way (dev spawn, a generated map, a
    // save with such a core) keeps ownerSoulID null, and TryAutoLink (called from SpawnSetup,
    // also on load), EnsureDimensionOpen (called from GetOtherMap, which other mods call on every
    // MapPortal) and GetGizmos all key WorldComponent_CustomDimensions' dictionaries by it -
    // ArgumentNullException on spawn, on load and on every selection. An ownerless core has no
    // dimension to link, open or manage, so those three are skipped for it.
    //
    // Collapse effects drawn from the shared Rand only on the client viewing the map: during a
    // collapse, Building_ObeliskEntrance.Tick rolls `Find.CurrentMap == Map &&
    // Rand.MTBEventOccurs(2, 60, 1)` for a camera shake, and PocketDimensionMapComponent's
    // MapComponentTick returns early unless `Find.CurrentMap == map`, then rolls MTB events and
    // TriggerCollapseFX (IntRange.RandomInRange, CellFinderLoose random cells). Only the client
    // looking at the map consumes those draws, so the shared stream drifts. The map component's
    // tick does nothing but these effects past that gate, so the whole method is wrapped in
    // push/pop. The obelisk's Tick also runs Collapse() and the effecters later in the same call,
    // so only the MTB roll itself is isolated there (a push/pop around the whole Tick would let
    // the viewing client's extra draw shift Collapse()'s draws within it).
    //
    // The mod carries its own MultiplayerCompatibilityPatch, but its [StaticConstructorOnStartup]
    // returns at once unless MP.IsInMultiplayer is true at game start, which it never is - none of
    // its registrations ever run. Synced here instead (state each writes, all unsynced before):
    // - Gizmo and float-menu lambdas that capture only `this`: the heist rift's collapse confirm
    //   (EndInvasionAndRestore + clearing the squads) and its dev buttons, the dimensional storage's
    //   "Open fissure" (zeroes energy, OpenFissure) and dev fill, the abductor core's activate
    //   toggle and "Collapse portal" (Destroy), the abductor output's "Collapse portal".
    // - Methods with syncable arguments called straight from UI: necrotic orb shield AdjustSize,
    //   control servitor EjectContents/SetLinkedNecromancer, SkipToMaster, AssignGuardTarget, and
    //   the lesser-undead spawn button's TrySpawn (through a static, its Need argument may be null).
    // - Dialog_EnlargeDimension.ExecuteExpand, Dialog_ManageDimensionGrid.ExecuteChangeFloor and
    //   ExecuteToggleRoof: dialog instance methods that only touch the map's
    //   MapComponent_PersonalDimension. A prefix sends the map plus arguments to a synced static,
    //   which runs the original on an uninitialized carrier dialog holding that component.
    // - Dialog_ArmyManagement: every +/-/Min/Max button calls AddUnitToSquad/RemoveUnitFromSquad
    //   (destroys or spawns lesser undead, spends necrotic energy) or adds/removes a HeistSquad,
    //   inline in DoWindowContents, and RefreshGlobalOverseers adds trackers to the scribed
    //   persistentOverseers every frame. In MP the call sites are rerouted: unit counts are
    //   predicted locally only so the Min/Max loops end, restored after the frame, and the
    //   recorded operations are sent as one synced command per overseer. ExecuteSendArmy
    //   (StartExpedition, which draws Rand) goes through a synced static.
    // - Dialog_CorpseScanner's OK button: spends servitor energy and starts a scan that later
    //   teleports corpses. The energy spend and StartNewScan are captured while the dialog draws
    //   and sent together, with the trait/xenotype/skill filters as defs and ints.
    // - Dialog_SetRitualCounter (dev action) writes RitualTracker_GameComponent.timesRitualCompleted:
    //   sync field, watched around the dialog.
    // - Necromancy abilities live in PawnComp_Necromancer.necromancyAbilities, not in
    //   pawn.abilities, so Multiplayer's Ability reader (pawn.abilities by Id) returns null and
    //   every cast from a client (Command_Ability, the QueueCastingJob delegate, the verb's
    //   OrderForceTarget) is dropped. An explicit Ability worker (same wire format: pawn + Id) and
    //   an implicit Ability_Necromancy one fall back to that list.
    // - Control groups: Pawn_NecromancerTracker (by its pawn), UndeadControlGroup (tracker + index)
    //   and Gizmo_NecromancerControls (tracker + group) workers; the gizmo's skip/move/new-group
    //   float-menu delegates, EnrageShamblers, the group settings' MaxUndeadPerGroup setter and
    //   RedistributeExcessUndead, and Dialog_AssignUndeadToGroup's inline members.Remove/Add.
    // - Shamblers: Dialog_ShamblerSettings.TrySkipShambler (CellFinder draws) via a synced static.
    // - Lesser undead: the four Gizmo_LesserUndeadControls toggles (flip a field, then
    //   UpdateShouldFeed + EndCurrentJob on every lesser undead) through a synced static; the
    //   settings dialog's spawn limit and hunger checkboxes as watched sync fields, its area menus
    //   through a synced static.
    // - Servitor auto-transfer/direction/cancel gizmos, servitor and necrotic-energy thresholds and
    //   the unsafe-casting toggle (watched sync fields), HediffComp_NecroticLink.SetNecromancer.
    // - Forges (NecromancerForge/OverseerForge, drawn in ITab_UndeadForge): the UI writes points,
    //   experience, the upgrades dictionary and activeOverseerMods inline and calls several comp
    //   methods. In MP each draw and each reset confirmation is a scope: the comp state is captured
    //   before, minion pushes are deferred, and a change is reverted locally and sent as one synced
    //   state (experience as a delta). The overseer tab's per-frame PullUpdatesFromNecromancer
    //   (adds hediffs) is skipped in MP UI; the simulation still pulls on every push.
    // - Dialog_SoulOrbUpgrade.PerformTransfer, Dialog_DeceasedUndead.TeleportCorpse,
    //   Dialog_DimensionEffects.ExecuteChangeWeather, the dimension stabilizer upgrade and the dev
    //   dimension level, the dev pocket-map destroy, the Book of the Dead ability-bar checkboxes.
    // - Enduvia ritual: the soul choice lives in static RitualGlobalData on the choosing peer only,
    //   read by the outcome toil. When the ritual dialog opens, the choice (serialized with the
    //   mod's own soul string format) is sent as a synced command that sets the statics on every
    //   peer. A client joining while a ritual runs still lacks them (the mod keeps them unsaved).
    // - Soul and overseer ids: HediffComp_SoulID (CompPostMake and the lazy soulID getter),
    //   HediffComp_LesserUndeadSpawner.CompPostMake (SeerID) and PsychicRitualToil_ExuviaOutcome.End
    //   create them with Guid.NewGuid, so the same soul gets a different id on every peer. The ids
    //   are compared across peers: the Enduvia outcome matches every pawn's soul id against the
    //   synced SelectedSoulID (Success vs CatastrophicFailure), designators and the dimension/heist
    //   code look buildings up by ownerSoulID strings sent from the choosing client. In MP
    //   simulation the Guid is drawn from Verse.Rand instead; in the interface and outside MP it
    //   stays Guid.NewGuid. ExposeData's legacy-save fallback is left alone (a join loads the
    //   host's save, which already carries the id).
    // Not synced, by design: the colonist-bar hide toggles (Dialog_NecromancerGroupSettings,
    // Dialog_ShamblerSettings) write per-player view settings read only by the colonist bar.
    // Dialog_ManageUndeadGenes edits the undead gene add/remove lists that the raise-undead
    // abilities read in simulation, but it opens only from the mod settings window, like every
    // other simulation-relevant setting of this mod (control multiplier, ...): the join compares
    // the file, an edit mid-session is the generic settings-changed-in-play case. The settings
    // file stays compared (not on the ignored-config list). Saved-soul files on disk stay per machine.
    [MpCompatFor("6224y.onewithdeath")]
    public class OneWithDeath
    {
        private static AccessTools.FieldRef<object, string> ownerSoulIdField;
        private static Func<MapPortal, IEnumerable<Gizmo>> mapPortalGetGizmos;

        public OneWithDeath(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("OneWithDeath.Building_ObeliskEntrance");
            if (type == null)
            {
                Log.Warning("MPCompat :: OneWithDeath - could not find type OneWithDeath.Building_ObeliskEntrance, skipping");
            }
            else
            {
                MP.RegisterSyncMethod(AccessTools.Method(type, "BeginCollapsing"));
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, nameof(Thing.Tick)),
                    transpiler: new HarmonyMethod(typeof(OneWithDeath), nameof(IsolateShakeRoll)));
            }

            PatchingUtilities.PatchPushPopRand("OneWithDeath.PocketDimensionMapComponent:MapComponentTick");

            PatchOwnerlessDimensionalCore();

            PatchGizmosAndMenus();
            PatchDimensionDialogs();
            PatchArmyManagement();
            PatchCorpseScanner();
            PatchRitualCounter();

            PatchNecromancerTracker();
            PatchControlGroups();
            PatchShamblers();
            PatchLesserUndead();
            PatchEnergyGizmos();
            PatchForges();
            PatchSmallDialogs();
            PatchBookOfTheDead();
            PatchEnduviaSoul();
            PatchSoulIds();
            PatchAltarProbe();
            PatchPlacementDesignators();
            PatchStabilizerPlaceWorker();
        }

        #region Stabilizer place worker probe

        // PlaceWorker_DimensionStabilizerLimit.AllowsPlacing calls MapComponent_PersonalDimension.GetOrCreate(map),
        // which adds the component to the map when it is missing. The architect menu runs the place workers on the
        // hovered map every frame, so on a normal colony map (the stabilizer is only placeable in a dimension, the
        // next place worker rejects it) the placing peer alone appended an empty personal dimension component to
        // map.components (sync-lint ui-state). In the interface a map without the component is left to
        // PlaceWorker_OnlyInDimension.
        private static System.Type personalDimensionType;

        private static void PatchStabilizerPlaceWorker()
        {
            personalDimensionType = AccessTools.TypeByName("OneWithDeath.MapComponent_PersonalDimension");
            var method = AccessTools.DeclaredMethod("OneWithDeath.PlaceWorker_DimensionStabilizerLimit:AllowsPlacing");
            if (method == null || personalDimensionType == null)
            {
                Log.Warning("MPCompat :: OneWithDeath - could not find PlaceWorker_DimensionStabilizerLimit.AllowsPlacing, the stabilizer ghost adds a personal dimension component to a normal map on one peer");
                return;
            }

            MpCompat.harmony.Patch(method, prefix: new HarmonyMethod(typeof(OneWithDeath), nameof(PreStabilizerLimit)));
        }

        private static bool PreStabilizerLimit(object[] __args, ref AcceptanceReport __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            var map = __args[3] as Map;
            if (map == null || map.components.Any(c => personalDimensionType.IsInstanceOfType(c)))
                return true;

            __result = true;
            return false;
        }

        #endregion

        #region Altar float-menu probe, placement designators

        // WorkGiver_Altar.StartOrResumeBillJob backs a bill off (nextTickToSearchForIngredients = now + 300) when no
        // Control Servitor is in range or it holds too little energy. Unlike its final "no ingredients" branch this is
        // not gated on FloatMenuMakerMap.makingFor, so right-clicking the altar with a pawn (the float menu's work
        // giver probe) backed the bill off on the clicking peer only, whose pawns then skipped that bill for 300 ticks
        // (sync-lint ui-state). In the interface the bills' search ticks are put back after the probe.
        private static void PatchAltarProbe()
        {
            var method = AccessTools.DeclaredMethod("OneWithDeath.WorkGiver_Altar:StartOrResumeBillJob");
            if (method == null)
            {
                Log.Warning("MPCompat :: OneWithDeath - could not find WorkGiver_Altar.StartOrResumeBillJob, an altar float menu can back its bills off on one peer");
                return;
            }

            MpCompat.harmony.Patch(method,
                prefix: new HarmonyMethod(typeof(OneWithDeath), nameof(PreAltarBillProbe)),
                finalizer: new HarmonyMethod(typeof(OneWithDeath), nameof(FinalizeAltarBillProbe)));
        }

        private static void PreAltarBillProbe(IBillGiver giver, out List<(Bill bill, int tick)> __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || !MP.InInterface || giver?.BillStack == null)
                return;

            __state = new List<(Bill, int)>(giver.BillStack.Count);
            foreach (var bill in giver.BillStack)
                __state.Add((bill, bill.nextTickToSearchForIngredients));
        }

        private static Exception FinalizeAltarBillProbe(Exception __exception, List<(Bill bill, int tick)> __state)
        {
            if (__state != null)
            {
                foreach (var (bill, tick) in __state)
                    bill.nextTickToSearchForIngredients = tick;
            }

            return __exception;
        }

        // The four placement designators (Abductor Core and Rift Intake/Emitter from the dimensional core, Abductor
        // Output from the inner core) take constructor arguments, so MP's catch-all Designator worker could not
        // construct them when the placement command was read: placing one failed on every peer. They are rebuilt
        // from the core (abductor) or the owner soul id (rifts).
        private static void PatchPlacementDesignators()
        {
            foreach (var (typeName, argType) in new[]
                     {
                         ("OneWithDeath.Designator_PlaceAbductorCore", "OneWithDeath.Building_DimensionalCore"),
                         ("OneWithDeath.Designator_PlaceAbductorOutput", "OneWithDeath.Building_DimensionalCoreInner"),
                         ("OneWithDeath.Designator_PlaceRiftIntake", null),
                         ("OneWithDeath.Designator_PlaceRiftEmitter", null),
                     })
            {
                var type = AccessTools.TypeByName(typeName);
                var arg = argType == null ? typeof(string) : AccessTools.TypeByName(argType);
                var ctor = type == null || arg == null ? null : AccessTools.DeclaredConstructor(type, [arg]);
                var field = type == null ? null : AccessTools.DeclaredField(type, argType == null ? "soulID" : "core");
                if (ctor == null || field == null)
                {
                    Log.Warning($"MPCompat :: OneWithDeath - could not find {typeName}({arg?.Name}) or its field, placing it fails in MP");
                    continue;
                }

                var isSoulId = argType == null;
                MP.RegisterSyncWorker<Designator>((SyncWorker sync, ref Designator designator) =>
                {
                    if (sync.isWriting)
                    {
                        if (isSoulId)
                            sync.Write((string)field.GetValue(designator));
                        else
                            sync.Write((Thing)field.GetValue(designator));
                    }
                    else
                    {
                        object value = isSoulId ? sync.Read<string>() : sync.Read<Thing>();
                        designator = (Designator)ctor.Invoke([value]);
                    }
                }, type);
            }
        }

        #endregion

        private static readonly MethodInfo GuidNewGuid = AccessTools.DeclaredMethod(typeof(Guid), nameof(Guid.NewGuid));

        private static void PatchSoulIds()
        {
            var transpiler = new HarmonyMethod(typeof(OneWithDeath), nameof(ReplaceNewGuid));
            foreach (var name in new[]
                     {
                         "OneWithDeath.HediffComp_SoulID:get_soulID",
                         "OneWithDeath.HediffComp_SoulID:CompPostMake",
                         "OneWithDeath.HediffComp_LesserUndeadSpawner:CompPostMake",
                         "OneWithDeath.PsychicRitualToil_ExuviaOutcome:End",
                     })
            {
                var method = AccessTools.DeclaredMethod(name);
                if (method == null)
                    Log.Warning($"MPCompat :: OneWithDeath - could not find {name}, its Guid ids stay per peer");
                else
                    MpCompat.harmony.Patch(method, transpiler: transpiler);
            }
        }

        private static IEnumerable<CodeInstruction> ReplaceNewGuid(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            var replaced = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(GuidNewGuid))
                {
                    ci.operand = AccessTools.DeclaredMethod(typeof(OneWithDeath), nameof(SyncedNewGuid));
                    replaced++;
                }

                yield return ci;
            }

            if (replaced == 0)
                Log.Warning($"MPCompat :: OneWithDeath - no Guid.NewGuid call replaced in {original.FullDescription()}");
        }

        private static Guid SyncedNewGuid()
        {
            if (!MP.IsInMultiplayer || MP.InInterface)
                return Guid.NewGuid();

            var bytes = new byte[16];
            for (var i = 0; i < bytes.Length; i += 4)
                BitConverter.GetBytes(Rand.Int).CopyTo(bytes, i);
            bytes[7] = (byte)((bytes[7] & 0x0F) | 0x40); // version 4
            bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
            return new Guid(bytes);
        }

        private static void PatchOwnerlessDimensionalCore()
        {
            var type = AccessTools.TypeByName("OneWithDeath.Building_DimensionalCore");
            if (type == null)
            {
                Log.Warning("MPCompat :: OneWithDeath - could not find type OneWithDeath.Building_DimensionalCore, skipping");
                return;
            }

            ownerSoulIdField = AccessTools.FieldRefAccess<string>(type, "ownerSoulID");
            // delegateArgs is required: without it Harmony takes the open-instance stub's parameter
            // types from Func<,>'s generic arguments, return type included, and the 2-parameter
            // stub cannot bind to the 1-parameter delegate ("method arguments are incompatible").
            mapPortalGetGizmos = AccessTools.MethodDelegate<Func<MapPortal, IEnumerable<Gizmo>>>(
                AccessTools.Method(typeof(MapPortal), nameof(MapPortal.GetGizmos)), virtualCall: false,
                delegateArgs: [typeof(MapPortal)]);

            var skipIfOwnerless = new HarmonyMethod(typeof(OneWithDeath), nameof(SkipIfOwnerless));
            MpCompat.harmony.Patch(AccessTools.Method(type, "TryAutoLink"), prefix: skipIfOwnerless);
            MpCompat.harmony.Patch(AccessTools.Method(type, "EnsureDimensionOpen"), prefix: skipIfOwnerless);
            MpCompat.harmony.Patch(AccessTools.Method(type, nameof(Thing.GetGizmos)),
                prefix: new HarmonyMethod(typeof(OneWithDeath), nameof(BaseGizmosIfOwnerless)));
        }

        private static readonly MethodInfo MtbEventOccurs = AccessTools.DeclaredMethod(typeof(Rand), nameof(Rand.MTBEventOccurs), [typeof(float), typeof(float), typeof(float)]);

        private static IEnumerable<CodeInstruction> IsolateShakeRoll(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            var replaced = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(MtbEventOccurs))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = AccessTools.DeclaredMethod(typeof(OneWithDeath), nameof(MtbEventOccursIsolated));
                    replaced++;
                }

                yield return ci;
            }

            if (replaced != 1)
                Log.Warning($"MPCompat :: OneWithDeath - expected 1 Rand.MTBEventOccurs call in {original.FullDescription()}, replaced {replaced}");
        }

        private static bool MtbEventOccursIsolated(float mtb, float mtbUnit, float checkDuration)
        {
            Rand.PushState();
            try
            {
                return Rand.MTBEventOccurs(mtb, mtbUnit, checkDuration);
            }
            finally
            {
                Rand.PopState();
            }
        }

        private static bool SkipIfOwnerless(object __instance)
            => ownerSoulIdField(__instance) != null;

        private static bool BaseGizmosIfOwnerless(MapPortal __instance, ref IEnumerable<Gizmo> __result)
        {
            if (ownerSoulIdField(__instance) != null)
                return true;

            __result = mapPortalGetGizmos(__instance);
            return false;
        }

        #region Gizmos and float menus

        private static Type spawnerType;
        private static Type necroticEnergyType;
        private static FastInvokeHandler trySpawnInvoker;

        private static void PatchGizmosAndMenus()
        {
            MpCompat.RegisterLambdaMethod("OneWithDeath.Comp_DimensionalHeist", nameof(ThingComp.CompGetGizmosExtra), 2);
            MpCompat.RegisterLambdaMethod("OneWithDeath.Comp_DimensionalHeist", nameof(ThingComp.CompGetGizmosExtra), 3, 4, 5)
                .Do(m => m.SetDebugOnly());
            MpCompat.RegisterLambdaMethod("OneWithDeath.Building_DimensionalStorage", nameof(Thing.GetGizmos), 3);
            MpCompat.RegisterLambdaMethod("OneWithDeath.Building_DimensionalStorage", nameof(Thing.GetGizmos), 4)
                .Do(m => m.SetDebugOnly());
            MpCompat.RegisterLambdaMethod("OneWithDeath.Building_AbductorCore", nameof(Thing.GetFloatMenuOptions), 0, 1);
            MpCompat.RegisterLambdaMethod("OneWithDeath.Building_AbductorOutput", nameof(Thing.GetFloatMenuOptions), 0);
            // Building_DimensionalCore of an owned core (the ownerless one gets MapPortal's gizmos, BaseGizmosIfOwnerless):
            // Collapse dimension (3), the Destroy dimension confirmation's action (7; 6 only opens the dialog), Open
            // dimension (9: EnsureDimensionOpen creates/restores the pocket map), Auto-Siphon toggle (2), Remove Abductor
            // (8) and the dev energy offsets (4, 5) ran on the clicking peer only; so did the "Collapse portal" float
            // menu option (GetFloatMenuOptions 0: Destroy). Found when sync-lint stopped taking BaseGizmosIfOwnerless,
            // an argument-decided skip, for a canceller of every GetGizmos call (lint-guard).
            MpCompat.RegisterLambdaDelegate("OneWithDeath.Building_DimensionalCore", nameof(Thing.GetGizmos), 2, 3, 7, 8, 9);
            MpCompat.RegisterLambdaDelegate("OneWithDeath.Building_DimensionalCore", nameof(Thing.GetGizmos), 4, 5)
                .Do(m => m.SetDebugOnly());
            MpCompat.RegisterLambdaMethod("OneWithDeath.Building_DimensionalCore", nameof(Thing.GetFloatMenuOptions), 0);
            // Building_SoulBinder.GetGizmos: Unbind (5, this only), Recreate Body (6) and Skip Undead (7)
            // capture the looked-up existingPawn. 0/1 (channel energy) end in the synced TryTakeOrderedJob,
            // 3 only opens Dialog_BindSoulSelection (its pick is a job), 8 is the dev fill.
            MpCompat.RegisterLambdaMethod("OneWithDeath.Building_SoulBinder", nameof(Thing.GetGizmos), 5);
            MpCompat.RegisterLambdaDelegate("OneWithDeath.Building_SoulBinder", nameof(Thing.GetGizmos), 6, 7);
            MpCompat.RegisterLambdaMethod("OneWithDeath.Building_SoulBinder", nameof(Thing.GetGizmos), 8)
                .Do(m => m.SetDebugOnly());

            MP.RegisterSyncMethod(AccessTools.DeclaredMethod("OneWithDeath.Comp_NecroticOrbInterceptor:AdjustSize"));
            MP.RegisterSyncMethod(AccessTools.DeclaredMethod("OneWithDeath.Building_ControlServitor:EjectContents"));
            MP.RegisterSyncMethod(AccessTools.DeclaredMethod("OneWithDeath.Building_ControlServitor:SetLinkedNecromancer"));
            MP.RegisterSyncMethod(AccessTools.DeclaredMethod("OneWithDeath.FloatMenuOptionProvider_SkipUndeadToNecromancer:SkipToMaster"));
            MP.RegisterSyncMethod(AccessTools.DeclaredMethod("OneWithDeath.Hediff_UndeadCreature:AssignGuardTarget"));

            spawnerType = AccessTools.TypeByName("OneWithDeath.HediffComp_LesserUndeadSpawner");
            necroticEnergyType = AccessTools.TypeByName("OneWithDeath.Need_NecroticEnergy");
            var trySpawn = AccessTools.DeclaredMethod(spawnerType, "TrySpawn");
            trySpawnInvoker = MethodInvoker.GetHandler(trySpawn);
            MpCompat.harmony.Patch(trySpawn, prefix: new HarmonyMethod(typeof(OneWithDeath), nameof(PreTrySpawn)));
            MP.RegisterSyncMethod(typeof(OneWithDeath), nameof(SyncedTrySpawn));
        }

        private static bool PreTrySpawn(HediffComp __instance)
        {
            if (!MP.InInterface)
                return true;

            SyncedTrySpawn(__instance);
            return false;
        }

        private static void SyncedTrySpawn(HediffComp spawner)
        {
            var pawn = spawner?.Pawn;
            if (pawn == null)
                return;
            var need = pawn.needs?.AllNeeds.FirstOrDefault(n => necroticEnergyType.IsInstanceOfType(n));
            trySpawnInvoker(spawner, pawn, need);
        }

        #endregion

        #region Dimension dialogs (expand, floor, roof)

        private static Type enlargeDialogType;
        private static Type gridDialogType;
        private static FastInvokeHandler getOrCreateDimensionComp;
        private static MethodInfo executeExpand;
        private static MethodInfo executeChangeFloor;
        private static MethodInfo executeToggleRoof;

        private static void PatchDimensionDialogs()
        {
            enlargeDialogType = AccessTools.TypeByName("OneWithDeath.Dialog_EnlargeDimension");
            gridDialogType = AccessTools.TypeByName("OneWithDeath.Dialog_ManageDimensionGrid");
            getOrCreateDimensionComp = MethodInvoker.GetHandler(
                AccessTools.DeclaredMethod("OneWithDeath.MapComponent_PersonalDimension:GetOrCreate"));

            executeExpand = AccessTools.DeclaredMethod(enlargeDialogType, "ExecuteExpand");
            executeChangeFloor = AccessTools.DeclaredMethod(gridDialogType, "ExecuteChangeFloor");
            executeToggleRoof = AccessTools.DeclaredMethod(gridDialogType, "ExecuteToggleRoof");

            MpCompat.harmony.Patch(executeExpand, prefix: new HarmonyMethod(typeof(OneWithDeath), nameof(PreExecuteExpand)));
            MpCompat.harmony.Patch(executeChangeFloor, prefix: new HarmonyMethod(typeof(OneWithDeath), nameof(PreExecuteChangeFloor)));
            MpCompat.harmony.Patch(executeToggleRoof, prefix: new HarmonyMethod(typeof(OneWithDeath), nameof(PreExecuteToggleRoof)));

            MP.RegisterSyncMethod(typeof(OneWithDeath), nameof(SyncedExpand));
            MP.RegisterSyncMethod(typeof(OneWithDeath), nameof(SyncedChangeFloor));
            MP.RegisterSyncMethod(typeof(OneWithDeath), nameof(SyncedToggleRoof));
        }

        private static Map DialogDimensionMap(Window dialog)
            => ((MapComponent)AccessTools.Field(dialog.GetType(), "comp").GetValue(dialog))?.map;

        // An uninitialized dialog that holds only the map's dimension component - all the three
        // Execute* methods read. Its Close() finds nothing to remove on the window stack.
        private static Window DimensionCarrier(Type dialogType, Map map)
        {
            var comp = getOrCreateDimensionComp(null, map);
            if (comp == null)
                return null;
            var carrier = (Window)FormatterServices.GetUninitializedObject(dialogType);
            AccessTools.Field(dialogType, "comp").SetValue(carrier, comp);
            return carrier;
        }

        private static bool HasPendingChangeAt(Window carrier, IntVec3 gridPos)
        {
            var comp = AccessTools.Field(carrier.GetType(), "comp").GetValue(carrier);
            var pending = (IEnumerable)AccessTools.Field(comp.GetType(), "pendingChanges").GetValue(comp);
            foreach (var change in pending)
            {
                if ((IntVec3)AccessTools.Field(change.GetType(), "gridPos").GetValue(change) == gridPos)
                    return true;
            }

            return false;
        }

        private static bool PreExecuteExpand(Window __instance, IntVec3 gridPos, float energyCost)
        {
            if (!MP.InInterface)
                return true;

            SyncedExpand(DialogDimensionMap(__instance), gridPos, energyCost);
            __instance.Close();
            return false;
        }

        private static bool PreExecuteChangeFloor(Window __instance, IntVec3 gridPos, string terrainDefName, float cost)
        {
            if (!MP.InInterface)
                return true;

            SyncedChangeFloor(DialogDimensionMap(__instance), gridPos, terrainDefName, cost);
            __instance.Close();
            return false;
        }

        private static bool PreExecuteToggleRoof(Window __instance, IntVec3 gridPos, float cost)
        {
            if (!MP.InInterface)
                return true;

            SyncedToggleRoof(DialogDimensionMap(__instance), gridPos, cost);
            __instance.Close();
            return false;
        }

        private static void SyncedExpand(Map map, IntVec3 gridPos, float energyCost)
        {
            var carrier = map == null ? null : DimensionCarrier(enlargeDialogType, map);
            if (carrier == null || HasPendingChangeAt(carrier, gridPos))
                return;
            // ExecuteExpand itself does not check the energy (the dialog does, before the
            // confirmation); a second click queued before the first executed would overdraw it.
            var comp = AccessTools.Field(enlargeDialogType, "comp").GetValue(carrier);
            if ((float)AccessTools.Field(comp.GetType(), "dimensionEnergy").GetValue(comp) < energyCost)
                return;
            executeExpand.Invoke(carrier, [gridPos, energyCost]);
        }

        private static void SyncedChangeFloor(Map map, IntVec3 gridPos, string terrainDefName, float cost)
        {
            var carrier = map == null ? null : DimensionCarrier(gridDialogType, map);
            if (carrier == null || HasPendingChangeAt(carrier, gridPos))
                return;
            executeChangeFloor.Invoke(carrier, [gridPos, terrainDefName, cost]);
        }

        private static void SyncedToggleRoof(Map map, IntVec3 gridPos, float cost)
        {
            var carrier = map == null ? null : DimensionCarrier(gridDialogType, map);
            if (carrier == null || HasPendingChangeAt(carrier, gridPos))
                return;
            executeToggleRoof.Invoke(carrier, [gridPos, cost]);
        }

        #endregion

        #region Army management (dimensional heist)

        private const int OpAddUnit = 0;
        private const int OpRemoveUnit = 1;
        private const int OpAddSquad = 2;
        private const int OpRemoveLastSquad = 3;
        private const int MaxSquads = 3;

        private static Type armyDialogType;
        private static Type heistSquadType;
        private static MethodInfo addUnitToSquad;
        private static MethodInfo removeUnitFromSquad;
        private static MethodInfo refreshGlobalOverseers;
        private static MethodInfo executeSendArmy;
        private static AccessTools.FieldRef<object, ThingComp> armyHeistCompField;
        private static AccessTools.FieldRef<object, List<Pawn>> armyGlobalOverseersField;
        private static AccessTools.FieldRef<object, int> squadCurrentCount;
        private static AccessTools.FieldRef<object, int> squadMaxCapacity;
        private static FieldInfo persistentOverseersField;
        private static FieldInfo trackerOverseerField;
        private static FieldInfo trackerSquadsField;
        private static FieldInfo heistStateField;
        private static FieldInfo undeadOverseerDefField;
        private static MethodInfo maxLesserUndeadGetter;

        // Per-frame capture while an army dialog draws in MP.
        private static Window drawingArmyDialog;
        private static readonly Dictionary<object, int> predictedSquads = new();
        private static readonly List<(Pawn overseer, List<int> ops)> pendingArmyOps = [];
        private static float lastArmyRefreshSent = -100f;

        private static void PatchArmyManagement()
        {
            armyDialogType = AccessTools.TypeByName("OneWithDeath.Dialog_ArmyManagement");
            heistSquadType = AccessTools.TypeByName("OneWithDeath.HeistSquad");
            var trackerType = AccessTools.TypeByName("OneWithDeath.OverseerSquadTracker");
            var heistCompType = AccessTools.TypeByName("OneWithDeath.Comp_DimensionalHeist");

            addUnitToSquad = AccessTools.DeclaredMethod(armyDialogType, "AddUnitToSquad");
            removeUnitFromSquad = AccessTools.DeclaredMethod(armyDialogType, "RemoveUnitFromSquad");
            refreshGlobalOverseers = AccessTools.DeclaredMethod(armyDialogType, "RefreshGlobalOverseers");
            executeSendArmy = AccessTools.DeclaredMethod(armyDialogType, "ExecuteSendArmy");
            armyHeistCompField = AccessTools.FieldRefAccess<ThingComp>(armyDialogType, "heistComp");
            armyGlobalOverseersField = AccessTools.FieldRefAccess<List<Pawn>>(armyDialogType, "globalOverseers");
            squadCurrentCount = AccessTools.FieldRefAccess<int>(heistSquadType, "currentCount");
            squadMaxCapacity = AccessTools.FieldRefAccess<int>(heistSquadType, "maxCapacity");
            persistentOverseersField = AccessTools.Field(heistCompType, "persistentOverseers");
            trackerOverseerField = AccessTools.Field(trackerType, "overseer");
            trackerSquadsField = AccessTools.Field(trackerType, "squads");
            heistStateField = AccessTools.Field(heistCompType, "state");
            undeadOverseerDefField = AccessTools.Field("OneWithDeath.MyModDefs:UndeadOverseer");
            maxLesserUndeadGetter = AccessTools.PropertyGetter(spawnerType, "MaxLesserUndead");

            var type = typeof(OneWithDeath);
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(armyDialogType, nameof(Window.DoWindowContents)),
                prefix: new HarmonyMethod(type, nameof(PreArmyDraw)),
                finalizer: new HarmonyMethod(type, nameof(FinalizeArmyDraw)),
                transpiler: new HarmonyMethod(type, nameof(RerouteArmyCalls)));
            MpCompat.harmony.Patch(refreshGlobalOverseers, prefix: new HarmonyMethod(type, nameof(PreRefreshGlobalOverseers)));
            MpCompat.harmony.Patch(executeSendArmy, prefix: new HarmonyMethod(type, nameof(PreExecuteSendArmy)));

            MP.RegisterSyncMethod(type, nameof(SyncedArmyRefresh));
            MP.RegisterSyncMethod(type, nameof(SyncedArmyOps));
            MP.RegisterSyncMethod(type, nameof(SyncedSendArmy));
        }

        private static IEnumerable<CodeInstruction> RerouteArmyCalls(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            var listType = typeof(List<>).MakeGenericType(heistSquadType);
            var listAdd = AccessTools.DeclaredMethod(listType, nameof(List<object>.Add));
            var listRemoveAt = AccessTools.DeclaredMethod(listType, nameof(List<object>.RemoveAt));
            int removes = 0, adds = 0, squadAdds = 0, squadRemoves = 0;

            foreach (var ci in instr)
            {
                if (ci.Calls(removeUnitFromSquad))
                {
                    // Call sites in order: squad "-" (empties the last squad), the per-frame clamp to
                    // a lowered capacity, "Min", unit "-". The clamp is applied by the synced
                    // command instead, so it never runs from the UI in MP.
                    ci.opcode = OpCodes.Call;
                    ci.operand = AccessTools.DeclaredMethod(typeof(OneWithDeath),
                        removes == 1 ? nameof(ArmyClampHook) : nameof(ArmyRemoveUnitHook));
                    removes++;
                }
                else if (ci.Calls(addUnitToSquad))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = AccessTools.DeclaredMethod(typeof(OneWithDeath), nameof(ArmyAddUnitHook));
                    adds++;
                }
                else if (ci.Calls(listAdd))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = AccessTools.DeclaredMethod(typeof(OneWithDeath), nameof(ArmyAddSquadHook));
                    squadAdds++;
                }
                else if (ci.Calls(listRemoveAt))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = AccessTools.DeclaredMethod(typeof(OneWithDeath), nameof(ArmyRemoveSquadHook));
                    squadRemoves++;
                }

                yield return ci;
            }

            if (removes != 4 || adds != 2 || squadAdds != 1 || squadRemoves != 1)
                Log.Warning($"MPCompat :: OneWithDeath - expected 4/2/1/1 RemoveUnitFromSquad/AddUnitToSquad/squad Add/RemoveAt calls in {original.FullDescription()}, found {removes}/{adds}/{squadAdds}/{squadRemoves}");
        }

        private static bool CapturingArmy => drawingArmyDialog != null && MP.InInterface;

        private static void PreArmyDraw(Window __instance)
        {
            if (MP.IsInMultiplayer)
                drawingArmyDialog = __instance;
        }

        private static Exception FinalizeArmyDraw(Exception __exception)
        {
            if (drawingArmyDialog == null)
                return __exception;

            var dialog = drawingArmyDialog;
            drawingArmyDialog = null;

            foreach (var predicted in predictedSquads)
                squadCurrentCount(predicted.Key) = predicted.Value;
            predictedSquads.Clear();

            if (pendingArmyOps.Count > 0)
            {
                var comp = armyHeistCompField(dialog);
                var pending = pendingArmyOps.ToList();
                pendingArmyOps.Clear();
                if (__exception == null && MP.InInterface)
                {
                    foreach (var (overseer, ops) in pending)
                        SyncedArmyOps(comp, overseer, ops.ToArray());
                }
            }

            return __exception;
        }

        private static object FindTracker(ThingComp comp, Pawn overseer)
        {
            foreach (var tracker in (IEnumerable)persistentOverseersField.GetValue(comp))
            {
                if (trackerOverseerField.GetValue(tracker) == overseer)
                    return tracker;
            }

            return null;
        }

        private static IList TrackerSquads(object tracker) => (IList)trackerSquadsField.GetValue(tracker);

        private static void RecordArmyOp(Pawn overseer, int squadIndex, int kind)
        {
            var entry = pendingArmyOps.FirstOrDefault(e => e.overseer == overseer);
            if (entry.ops == null)
            {
                entry = (overseer, []);
                pendingArmyOps.Add(entry);
            }

            entry.ops.Add((squadIndex << 2) | kind);
        }

        private static void PredictSquadCount(object squad, int newCount)
        {
            if (!predictedSquads.ContainsKey(squad))
                predictedSquads[squad] = squadCurrentCount(squad);
            squadCurrentCount(squad) = newCount;
        }

        private static int SquadIndexInDialog(Pawn overseer, object squad)
        {
            var tracker = FindTracker(armyHeistCompField(drawingArmyDialog), overseer);
            return tracker == null ? -1 : TrackerSquads(tracker).IndexOf(squad);
        }

        private static void ArmyRemoveUnitHook(Window dialog, Pawn overseer, object squad, object spawner)
        {
            if (!CapturingArmy)
            {
                removeUnitFromSquad.Invoke(dialog, [overseer, squad, spawner]);
                return;
            }

            var count = squadCurrentCount(squad);
            var index = SquadIndexInDialog(overseer, squad);
            if (count <= 0 || index < 0)
                return;
            PredictSquadCount(squad, count - 1);
            RecordArmyOp(overseer, index, OpRemoveUnit);
        }

        private static void ArmyClampHook(Window dialog, Pawn overseer, object squad, object spawner)
        {
            if (!CapturingArmy)
                removeUnitFromSquad.Invoke(dialog, [overseer, squad, spawner]);
        }

        private static void ArmyAddUnitHook(Window dialog, Pawn overseer, object squad, object spawner)
        {
            if (!CapturingArmy)
            {
                addUnitToSquad.Invoke(dialog, [overseer, squad, spawner]);
                return;
            }

            // Predicted as if the add succeeds, so the Max loop ends at capacity; the synced
            // AddUnitToSquad checks the energy and spare undead for real and may do less.
            var count = squadCurrentCount(squad);
            var index = SquadIndexInDialog(overseer, squad);
            if (count >= squadMaxCapacity(squad) || index < 0)
                return;
            PredictSquadCount(squad, count + 1);
            RecordArmyOp(overseer, index, OpAddUnit);
        }

        private static void ArmyAddSquadHook(object list, object squad)
        {
            if (!CapturingArmy)
            {
                ((IList)list).Add(squad);
                return;
            }

            var overseer = OverseerOfSquadList(list);
            if (overseer != null)
                RecordArmyOp(overseer, 0, OpAddSquad);
        }

        private static void ArmyRemoveSquadHook(object list, int index)
        {
            if (!CapturingArmy)
            {
                ((IList)list).RemoveAt(index);
                return;
            }

            var overseer = OverseerOfSquadList(list);
            if (overseer != null)
                RecordArmyOp(overseer, index, OpRemoveLastSquad);
        }

        private static Pawn OverseerOfSquadList(object list)
        {
            foreach (var tracker in (IEnumerable)persistentOverseersField.GetValue(armyHeistCompField(drawingArmyDialog)))
            {
                if (trackerSquadsField.GetValue(tracker) == list)
                    return (Pawn)trackerOverseerField.GetValue(tracker);
            }

            return null;
        }

        private static List<Pawn> LivingOverseers()
        {
            var def = (HediffDef)undeadOverseerDefField.GetValue(null);
            return PawnsFinder.AllMapsWorldAndTemporary_Alive
                .Where(p => p is { Dead: false } && p.Faction == Faction.OfPlayer && p.health.hediffSet.HasHediff(def))
                .ToList();
        }

        // The original adds a tracker per overseer to the scribed persistentOverseers and drops
        // dead ones, every frame, on the viewing client only. In MP the dialog still gets its
        // local overseer list; the tracker list changes only through a synced refresh.
        private static bool PreRefreshGlobalOverseers(Window __instance)
        {
            if (!MP.InInterface)
                return true;

            var comp = armyHeistCompField(__instance);
            var overseers = LivingOverseers();
            armyGlobalOverseersField(__instance) = overseers;

            var trackers = ((IEnumerable)persistentOverseersField.GetValue(comp)).Cast<object>().ToList();
            var known = trackers.Select(t => trackerOverseerField.GetValue(t) as Pawn).ToList();
            var stale = known.Any(p => p == null || p.Dead || p.Destroyed);
            var missing = overseers.Any(p => !known.Contains(p));
            if ((stale || missing) && Time.realtimeSinceStartup - lastArmyRefreshSent > 1f)
            {
                lastArmyRefreshSent = Time.realtimeSinceStartup;
                SyncedArmyRefresh(comp);
            }

            return false;
        }

        private static Window ArmyCarrier(ThingComp comp)
        {
            var carrier = (Window)FormatterServices.GetUninitializedObject(armyDialogType);
            armyHeistCompField(carrier) = comp;
            armyGlobalOverseersField(carrier) = [];
            return carrier;
        }

        private static void SyncedArmyRefresh(ThingComp comp)
        {
            if (comp != null)
                refreshGlobalOverseers.Invoke(ArmyCarrier(comp), []);
        }

        private static object SquadSpawner(Pawn overseer)
        {
            var def = (HediffDef)undeadOverseerDefField.GetValue(null);
            return (overseer.health.hediffSet.GetFirstHediffOfDef(def) as HediffWithComps)?.comps
                .FirstOrDefault(c => spawnerType.IsInstanceOfType(c));
        }

        private static void SyncedArmyOps(ThingComp comp, Pawn overseer, int[] ops)
        {
            if (comp == null || overseer == null || ops == null)
                return;

            var carrier = ArmyCarrier(comp);
            refreshGlobalOverseers.Invoke(carrier, []);
            var tracker = FindTracker(comp, overseer);
            if (tracker == null)
                return;

            var squads = TrackerSquads(tracker);
            var spawner = SquadSpawner(overseer);
            var capacity = spawner == null ? 0 : (int)maxLesserUndeadGetter.Invoke(spawner, []);

            // What the dialog does every frame: squads follow the overseer's current capacity.
            foreach (var squad in squads)
            {
                squadMaxCapacity(squad) = capacity;
                while (squadCurrentCount(squad) > capacity)
                    removeUnitFromSquad.Invoke(carrier, [overseer, squad, spawner]);
            }

            foreach (var op in ops)
            {
                var index = op >> 2;
                switch (op & 3)
                {
                    case OpAddUnit when index < squads.Count:
                        addUnitToSquad.Invoke(carrier, [overseer, squads[index], spawner]);
                        break;
                    case OpRemoveUnit when index < squads.Count:
                        removeUnitFromSquad.Invoke(carrier, [overseer, squads[index], spawner]);
                        break;
                    case OpAddSquad when squads.Count < MaxSquads:
                    {
                        var squad = Activator.CreateInstance(heistSquadType);
                        squadMaxCapacity(squad) = capacity;
                        squads.Add(squad);
                        break;
                    }
                    case OpRemoveLastSquad when squads.Count > 0:
                    {
                        var squad = squads[squads.Count - 1];
                        while (squadCurrentCount(squad) > 0)
                            removeUnitFromSquad.Invoke(carrier, [overseer, squad, spawner]);
                        squads.RemoveAt(squads.Count - 1);
                        break;
                    }
                }
            }
        }

        private static bool PreExecuteSendArmy(Window __instance, int totalUnits, float totalCombatPower, float chance)
        {
            if (!MP.InInterface)
                return true;

            SyncedSendArmy(armyHeistCompField(__instance), totalUnits, totalCombatPower, chance);
            return false;
        }

        private static void SyncedSendArmy(ThingComp comp, int totalUnits, float totalCombatPower, float chance)
        {
            // Only from an open fissure (HeistState.FissureActive), so a second confirm queued
            // before the first executed does not start the expedition twice.
            if (comp == null || Convert.ToInt32(heistStateField.GetValue(comp)) != 1)
                return;
            executeSendArmy.Invoke(ArmyCarrier(comp), [totalUnits, totalCombatPower, chance]);
        }

        #endregion

        #region Corpse scanner

        private static Type scannerDialogType;
        private static Type energyTransferType;
        private static Type scannerMapCompType;
        private static Type skillOperatorType;
        private static Type traitComparerType;
        private static MethodInfo startNewScan;
        private static MethodInfo addEnergy;
        private static PropertyInfo storedEnergy;
        private static Thing drawingScannerServitor;
        private static float pendingScanCost;

        private static void PatchCorpseScanner()
        {
            scannerDialogType = AccessTools.TypeByName("OneWithDeath.Dialog_CorpseScanner");
            energyTransferType = AccessTools.TypeByName("OneWithDeath.CompEnergyTransfer");
            scannerMapCompType = AccessTools.TypeByName("OneWithDeath.CorpseScanner_MapComponent");
            skillOperatorType = AccessTools.TypeByName("OneWithDeath.SkillOperator");
            traitComparerType = AccessTools.TypeByName("OneWithDeath.TraitComparer");
            startNewScan = AccessTools.DeclaredMethod(scannerMapCompType, "StartNewScan");
            addEnergy = AccessTools.DeclaredMethod(energyTransferType, "AddEnergy");
            storedEnergy = AccessTools.DeclaredProperty(energyTransferType, "StoredEnergy");

            var type = typeof(OneWithDeath);
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(scannerDialogType, nameof(Window.DoWindowContents)),
                prefix: new HarmonyMethod(type, nameof(PreScannerDraw)),
                finalizer: new HarmonyMethod(type, nameof(FinalizeScannerDraw)));
            MpCompat.harmony.Patch(addEnergy, prefix: new HarmonyMethod(type, nameof(PreAddEnergy)));
            MpCompat.harmony.Patch(startNewScan, prefix: new HarmonyMethod(type, nameof(PreStartNewScan)));
            MP.RegisterSyncMethod(type, nameof(SyncedCorpseScan));
        }

        private static void PreScannerDraw(Window __instance)
        {
            if (!MP.InInterface)
                return;
            drawingScannerServitor = (Thing)AccessTools.Field(scannerDialogType, "servitor").GetValue(__instance);
            pendingScanCost = 0f;
        }

        private static Exception FinalizeScannerDraw(Exception __exception)
        {
            drawingScannerServitor = null;
            pendingScanCost = 0f;
            return __exception;
        }

        // The OK button spends the servitor's energy right before StartNewScan; both are applied
        // by SyncedCorpseScan instead.
        private static bool PreAddEnergy(float amount)
        {
            if (drawingScannerServitor == null || !MP.InInterface || amount >= 0f)
                return true;
            pendingScanCost -= amount;
            return false;
        }

        private static bool PreStartNewScan(IEnumerable<Trait> traits, IEnumerable<XenotypeDef> xenotypes, IDictionary skills, bool and1, bool and2, Area area)
        {
            if (drawingScannerServitor == null || !MP.InInterface)
                return true;

            var traitList = traits?.ToList() ?? [];
            var skillDefs = new List<SkillDef>();
            var skillOps = new List<int>();
            var skillLevels = new List<int>();
            if (skills != null)
            {
                foreach (DictionaryEntry entry in skills)
                {
                    var value = entry.Value;
                    skillDefs.Add((SkillDef)entry.Key);
                    skillOps.Add(Convert.ToInt32(AccessTools.Field(value.GetType(), "Item1").GetValue(value)));
                    skillLevels.Add((int)AccessTools.Field(value.GetType(), "Item2").GetValue(value));
                }
            }

            SyncedCorpseScan(drawingScannerServitor, pendingScanCost,
                traitList.Select(t => t.def).ToList(), traitList.Select(t => t.Degree).ToList(),
                xenotypes?.ToList() ?? [], skillDefs, skillOps, skillLevels, and1, and2, area);
            pendingScanCost = 0f;
            return false;
        }

        private static void SyncedCorpseScan(Thing servitor, float cost, List<TraitDef> traitDefs, List<int> traitDegrees,
            List<XenotypeDef> xenotypes, List<SkillDef> skillDefs, List<int> skillOps, List<int> skillLevels,
            bool and1, bool and2, Area area)
        {
            if (servitor is not ThingWithComps { Spawned: true } building || area == null)
                return;

            var energy = building.AllComps.FirstOrDefault(c => energyTransferType.IsInstanceOfType(c));
            var scanner = building.Map.components.FirstOrDefault(c => scannerMapCompType.IsInstanceOfType(c));
            if (energy == null || scanner == null || (float)storedEnergy.GetValue(energy) < cost)
                return;

            var traits = new HashSet<Trait>((IEqualityComparer<Trait>)Activator.CreateInstance(traitComparerType));
            for (var i = 0; i < traitDefs.Count && i < traitDegrees.Count; i++)
            {
                if (traitDefs[i] != null)
                    traits.Add(new Trait(traitDefs[i], traitDegrees[i]));
            }

            var tupleType = typeof(ValueTuple<,>).MakeGenericType(skillOperatorType, typeof(int));
            var skills = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(SkillDef), tupleType));
            for (var i = 0; i < skillDefs.Count && i < skillOps.Count && i < skillLevels.Count; i++)
            {
                if (skillDefs[i] != null)
                    skills[skillDefs[i]] = Activator.CreateInstance(tupleType, Enum.ToObject(skillOperatorType, skillOps[i]), skillLevels[i]);
            }

            if (cost > 0f)
                addEnergy.Invoke(energy, [-cost]);
            startNewScan.Invoke(scanner, [traits, new HashSet<XenotypeDef>(xenotypes.Where(x => x != null)), skills, and1, and2, area]);
        }

        #endregion

        #region Ritual counter (dev)

        private static ISyncField ritualCounterField;
        private static Type ritualTrackerType;

        private static void PatchRitualCounter()
        {
            ritualTrackerType = AccessTools.TypeByName("OneWithDeath.RitualTracker_GameComponent");
            ritualCounterField = MP.RegisterSyncField(ritualTrackerType, "timesRitualCompleted");
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("OneWithDeath.Dialog_SetRitualCounter:DoWindowContents"),
                prefix: new HarmonyMethod(typeof(OneWithDeath), nameof(PreRitualCounterDraw)),
                postfix: new HarmonyMethod(typeof(OneWithDeath), nameof(PostRitualCounterDraw)));
        }

        private static void PreRitualCounterDraw(ref bool __state)
        {
            if (!MP.IsInMultiplayer)
                return;
            var tracker = Current.Game?.components.FirstOrDefault(c => ritualTrackerType.IsInstanceOfType(c));
            if (tracker == null)
                return;
            MP.WatchBegin();
            ritualCounterField.Watch(tracker);
            __state = true;
        }

        private static void PostRitualCounterDraw(bool __state)
        {
            if (__state)
                MP.WatchEnd();
        }

        #endregion
        #region Necromancer tracker and necromancy abilities

        private static Type trackerType;
        private static Type necroCompType;
        private static Type necroImplantType;
        private static Type necromancyAbilityType;
        private static FieldInfo trackerPawnField;
        private static FieldInfo trackerControlGroupsField;
        private static FieldInfo necroCompTrackerField;
        private static FieldInfo necroCompAbilitiesField;
        private static FieldInfo implantTrackerField;

        private static void PatchNecromancerTracker()
        {
            trackerType = AccessTools.TypeByName("OneWithDeath.Pawn_NecromancerTracker");
            necroCompType = AccessTools.TypeByName("OneWithDeath.PawnComp_Necromancer");
            necroImplantType = AccessTools.TypeByName("OneWithDeath.Hediff_NecromancerImplant");
            necromancyAbilityType = AccessTools.TypeByName("OneWithDeath.Ability_Necromancy");
            trackerPawnField = AccessTools.Field(trackerType, "pawn");
            trackerControlGroupsField = AccessTools.Field(trackerType, "controlGroups");
            necroCompTrackerField = AccessTools.Field(necroCompType, "tracker");
            necroCompAbilitiesField = AccessTools.Field(necroCompType, "necromancyAbilities");
            implantTrackerField = AccessTools.Field(necroImplantType, "tracker");

            MP.RegisterSyncWorker<object>(SyncNecromancerTracker, trackerType);
            MP.RegisterSyncWorker<Ability>(SyncAbility);
            MP.RegisterSyncWorker<object>(SyncNecromancyAbility, necromancyAbilityType, isImplicit: true);
        }

        private static object TrackerOf(Pawn pawn)
        {
            if (pawn == null)
                return null;
            var comp = pawn.AllComps.FirstOrDefault(c => necroCompType.IsInstanceOfType(c));
            var tracker = comp == null ? null : necroCompTrackerField.GetValue(comp);
            if (tracker != null)
                return tracker;
            var implant = pawn.health?.hediffSet?.hediffs.FirstOrDefault(h => necroImplantType.IsInstanceOfType(h));
            return implant == null ? null : implantTrackerField.GetValue(implant);
        }

        private static Pawn TrackerPawn(object tracker) => tracker == null ? null : (Pawn)trackerPawnField.GetValue(tracker);

        private static IList ControlGroups(object tracker) => tracker == null ? null : (IList)trackerControlGroupsField.GetValue(tracker);

        private static void SyncNecromancerTracker(SyncWorker sync, ref object tracker)
        {
            if (sync.isWriting)
                sync.Write(TrackerPawn(tracker));
            else
                tracker = TrackerOf(sync.Read<Pawn>());
        }

        private static Ability FindAbility(Pawn pawn, int id)
        {
            if (pawn == null)
                return null;
            var ability = pawn.abilities?.AllAbilitiesForReading.Find(a => a.Id == id);
            if (ability != null)
                return ability;
            var comp = pawn.AllComps.FirstOrDefault(c => necroCompType.IsInstanceOfType(c));
            if (comp == null || necroCompAbilitiesField.GetValue(comp) is not IEnumerable abilities)
                return null;
            return abilities.Cast<Ability>().FirstOrDefault(a => a != null && a.Id == id);
        }

        private static void SyncAbility(SyncWorker sync, ref Ability ability)
        {
            if (sync.isWriting)
            {
                sync.Write(ability?.pawn);
                sync.Write(ability?.Id ?? -1);
            }
            else
            {
                var pawn = sync.Read<Pawn>();
                var id = sync.Read<int>();
                ability = FindAbility(pawn, id);
            }
        }

        // Runs after Multiplayer's own Ability worker, which cannot find these abilities.
        private static void SyncNecromancyAbility(SyncWorker sync, ref object ability)
        {
            if (sync.isWriting)
            {
                sync.Write(((Ability)ability)?.pawn);
                sync.Write(((Ability)ability)?.Id ?? -1);
            }
            else
            {
                var pawn = sync.Read<Pawn>();
                var id = sync.Read<int>();
                ability = FindAbility(pawn, id);
            }
        }

        #endregion

        #region Control groups

        private static Type controlGroupType;
        private static Type controlsGizmoType;
        private static FieldInfo groupTrackerField;
        private static FieldInfo groupMembersField;
        private static FieldInfo gizmoTrackerField;
        private static FieldInfo gizmoGroupField;
        private static FieldInfo assignDialogTrackerField;
        private static Window drawingAssignDialog;

        private static void PatchControlGroups()
        {
            controlGroupType = AccessTools.Inner(trackerType, "UndeadControlGroup");
            controlsGizmoType = AccessTools.TypeByName("OneWithDeath.Gizmo_NecromancerControls");
            groupTrackerField = AccessTools.Field(controlGroupType, "tracker");
            groupMembersField = AccessTools.Field(controlGroupType, "members");
            gizmoTrackerField = AccessTools.Field(controlsGizmoType, "tracker");
            gizmoGroupField = AccessTools.Field(controlsGizmoType, "group");

            MP.RegisterSyncWorker<object>(SyncControlGroup, controlGroupType);
            MP.RegisterSyncWorker<object>(SyncNecromancerControlsGizmo, controlsGizmoType);

            // Ordinals 1-3: "Skip undead to necromancer", "Move to <new group>", "Move to <existing group>";
            // 0 only opens the group settings dialog.
            MpCompat.RegisterLambdaDelegate(controlsGizmoType, nameof(Gizmo.GizmoOnGUI), 1, 2, 3);

            MP.RegisterSyncMethod(AccessTools.PropertySetter(controlGroupType, "MaxUndeadPerGroup"));
            MP.RegisterSyncMethod(AccessTools.DeclaredMethod(controlGroupType, "RedistributeExcessUndead"));

            var assignDialogType = AccessTools.TypeByName("OneWithDeath.Dialog_AssignUndeadToGroup");
            assignDialogTrackerField = AccessTools.Field(assignDialogType, "tracker");
            var type = typeof(OneWithDeath);
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(assignDialogType, nameof(Window.DoWindowContents)),
                prefix: new HarmonyMethod(type, nameof(PreAssignDraw)),
                finalizer: new HarmonyMethod(type, nameof(FinalizeAssignDraw)),
                transpiler: new HarmonyMethod(type, nameof(RerouteAssignMembers)));
            MP.RegisterSyncMethod(type, nameof(SyncedAssignToGroup));
        }

        private static void SyncControlGroup(SyncWorker sync, ref object group)
        {
            if (sync.isWriting)
            {
                var tracker = group == null ? null : groupTrackerField.GetValue(group);
                sync.Write(TrackerPawn(tracker));
                sync.Write(tracker == null ? -1 : ControlGroups(tracker).IndexOf(group));
            }
            else
            {
                var groups = ControlGroups(TrackerOf(sync.Read<Pawn>()));
                var index = sync.Read<int>();
                group = groups != null && index >= 0 && index < groups.Count ? groups[index] : null;
            }
        }

        private static void SyncNecromancerControlsGizmo(SyncWorker sync, ref object gizmo)
        {
            if (sync.isWriting)
            {
                var tracker = gizmoTrackerField.GetValue(gizmo);
                sync.Write(TrackerPawn(tracker));
                sync.Write(tracker == null ? -1 : ControlGroups(tracker).IndexOf(gizmoGroupField.GetValue(gizmo)));
            }
            else
            {
                var tracker = TrackerOf(sync.Read<Pawn>());
                var groups = ControlGroups(tracker);
                var index = sync.Read<int>();
                gizmo = groups != null && index >= 0 && index < groups.Count
                    ? Activator.CreateInstance(controlsGizmoType, tracker, groups[index])
                    : null;
            }
        }

        private static IEnumerable<CodeInstruction> RerouteAssignMembers(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            var listRemove = AccessTools.DeclaredMethod(typeof(List<Pawn>), nameof(List<Pawn>.Remove));
            var listAdd = AccessTools.DeclaredMethod(typeof(List<Pawn>), nameof(List<Pawn>.Add));
            int removes = 0, adds = 0;

            foreach (var ci in instr)
            {
                if (ci.Calls(listRemove))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = AccessTools.DeclaredMethod(typeof(OneWithDeath), nameof(AssignRemoveHook));
                    removes++;
                }
                else if (ci.Calls(listAdd))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = AccessTools.DeclaredMethod(typeof(OneWithDeath), nameof(AssignAddHook));
                    adds++;
                }

                yield return ci;
            }

            if (removes != 1 || adds != 1)
                Log.Warning($"MPCompat :: OneWithDeath - expected 1/1 members Remove/Add calls in {original.FullDescription()}, found {removes}/{adds}");
        }

        private static void PreAssignDraw(Window __instance)
        {
            if (MP.IsInMultiplayer)
                drawingAssignDialog = __instance;
        }

        private static Exception FinalizeAssignDraw(Exception __exception)
        {
            drawingAssignDialog = null;
            return __exception;
        }

        private static bool AssignRemoveHook(List<Pawn> members, Pawn pawn)
        {
            if (drawingAssignDialog == null || !MP.InInterface)
                return members.Remove(pawn);
            return false;
        }

        private static void AssignAddHook(List<Pawn> members, Pawn pawn)
        {
            if (drawingAssignDialog == null || !MP.InInterface)
            {
                members.Add(pawn);
                return;
            }

            var tracker = assignDialogTrackerField.GetValue(drawingAssignDialog);
            var groups = ControlGroups(tracker);
            if (groups == null)
                return;
            for (var i = 0; i < groups.Count; i++)
            {
                if (groupMembersField.GetValue(groups[i]) == members)
                {
                    SyncedAssignToGroup(TrackerPawn(tracker), i, pawn);
                    return;
                }
            }
        }

        private static void SyncedAssignToGroup(Pawn trackerPawn, int groupIndex, Pawn undead)
        {
            var groups = ControlGroups(TrackerOf(trackerPawn));
            if (groups == null || undead == null || groupIndex < 0 || groupIndex >= groups.Count)
                return;
            foreach (var group in groups)
                ((List<Pawn>)groupMembersField.GetValue(group)).Remove(undead);
            ((List<Pawn>)groupMembersField.GetValue(groups[groupIndex])).Add(undead);
        }

        #endregion

        #region Shamblers

        private static Type shamblerDialogType;
        private static MethodInfo trySkipShambler;

        private static void PatchShamblers()
        {
            MP.RegisterSyncMethod(AccessTools.DeclaredMethod(trackerType, "EnrageShamblers"));

            shamblerDialogType = AccessTools.TypeByName("OneWithDeath.Dialog_ShamblerSettings");
            trySkipShambler = AccessTools.DeclaredMethod(shamblerDialogType, "TrySkipShambler");
            MpCompat.harmony.Patch(trySkipShambler, prefix: new HarmonyMethod(typeof(OneWithDeath), nameof(PreTrySkipShambler)));
            MP.RegisterSyncMethod(typeof(OneWithDeath), nameof(SyncedSkipShambler));
        }

        private static bool PreTrySkipShambler(Pawn shambler)
        {
            if (!MP.InInterface)
                return true;
            SyncedSkipShambler(shambler);
            return false;
        }

        // TrySkipShambler reads no dialog state, so an uninitialized dialog is enough to call it.
        private static void SyncedSkipShambler(Pawn shambler)
        {
            if (shambler is not { Spawned: true, Dead: false })
                return;
            trySkipShambler.Invoke(FormatterServices.GetUninitializedObject(shamblerDialogType), [shambler]);
        }

        #endregion

        #region Lesser undead

        private static readonly string[] LesserUndeadToggleFields = ["hungerMode", "autoSpawnMode", "buff", "guard"];
        private static readonly string[] LesserUndeadSettingFields =
        [
            "autoSpawnTarget",
            "humanMeat", "humanBones", "humanOnlyCorpses",
            "entityMeat", "entityBones", "entityOnlyCorpses",
            "animalMeat", "animalBones", "animalOnlyCorpses",
        ];

        private static Type lesserUndeadControlsType;
        private static Type lesserUndeadHediffType;
        private static Type lesserUndeadSettingsType;
        private static MethodInfo handleInteraction;
        private static FieldInfo controlsCompField;
        private static FieldInfo settingsCompField;
        private static FieldInfo lesserUndeadOverseerField;
        private static MethodInfo updateShouldFeed;
        private static ISyncField[] lesserUndeadSettingSyncFields;
        private static HashSet<string> gnawerAreaLambdas;

        private static void PatchLesserUndead()
        {
            lesserUndeadControlsType = AccessTools.TypeByName("OneWithDeath.Gizmo_LesserUndeadControls");
            lesserUndeadHediffType = AccessTools.TypeByName("OneWithDeath.Hediff_LesserUndead");
            lesserUndeadSettingsType = AccessTools.TypeByName("OneWithDeath.Dialog_LesserUndeadSettings");
            handleInteraction = AccessTools.DeclaredMethod(lesserUndeadControlsType, "HandleInteraction");
            controlsCompField = AccessTools.Field(lesserUndeadControlsType, "comp");
            settingsCompField = AccessTools.Field(lesserUndeadSettingsType, "comp");
            lesserUndeadOverseerField = AccessTools.Field(lesserUndeadHediffType, "overseer");
            updateShouldFeed = AccessTools.DeclaredMethod(lesserUndeadHediffType, "UpdateShouldFeed");

            var type = typeof(OneWithDeath);
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(lesserUndeadControlsType, nameof(Gizmo.GizmoOnGUI)),
                transpiler: new HarmonyMethod(type, nameof(RerouteLesserUndeadToggles)));
            MP.RegisterSyncMethod(type, nameof(SyncedLesserUndeadToggle));

            lesserUndeadSettingSyncFields = LesserUndeadSettingFields.Select(f => MP.RegisterSyncField(spawnerType, f)).ToArray();
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(lesserUndeadSettingsType, nameof(Window.DoWindowContents)),
                prefix: new HarmonyMethod(type, nameof(PreLesserUndeadSettingsDraw)),
                finalizer: new HarmonyMethod(type, nameof(FinalizeWatchEnd)));

            // Ordinals: 0 lesser undead "Unrestricted", 1 lesser undead area, 2 gnawer "Unrestricted", 3 gnawer area.
            var areaPrefix = new HarmonyMethod(type, nameof(PreLesserUndeadAreaOption));
            foreach (var method in MpMethodUtil.GetLambda(lesserUndeadSettingsType, nameof(Window.DoWindowContents), MethodType.Normal, null, 0, 1, 2, 3))
                MpCompat.harmony.Patch(method, prefix: areaPrefix);
            gnawerAreaLambdas = [..MpMethodUtil.GetLambda(lesserUndeadSettingsType, nameof(Window.DoWindowContents), MethodType.Normal, null, 2, 3).Select(LambdaKey)];
            MP.RegisterSyncMethod(type, nameof(SyncedLesserUndeadArea));
        }

        private static IEnumerable<CodeInstruction> RerouteLesserUndeadToggles(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            var replaced = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(handleInteraction))
                {
                    yield return new CodeInstruction(OpCodes.Ldc_I4, replaced).MoveLabelsFrom(ci);
                    ci.opcode = OpCodes.Call;
                    ci.operand = AccessTools.DeclaredMethod(typeof(OneWithDeath), nameof(LesserUndeadToggleHook));
                    replaced++;
                }

                yield return ci;
            }

            if (replaced != LesserUndeadToggleFields.Length)
                Log.Warning($"MPCompat :: OneWithDeath - expected {LesserUndeadToggleFields.Length} HandleInteraction calls in {original.FullDescription()}, replaced {replaced}");
        }

        private static void LesserUndeadToggleHook(Gizmo gizmo, Rect rect, ref bool state, string tooltip, int index)
        {
            if (!MP.IsInMultiplayer)
            {
                object[] args = [rect, state, tooltip];
                handleInteraction.Invoke(gizmo, args);
                state = (bool)args[1];
                return;
            }

            if (Mouse.IsOver(rect))
            {
                Widgets.DrawHighlight(rect);
                TooltipHandler.TipRegion(rect, tooltip + "\nStatus: " + (state ? "ON" : "OFF"));
            }

            if (!Widgets.ButtonInvisible(rect))
                return;
            SoundDefOf.Tick_High.PlayOneShotOnCamera();
            SyncedLesserUndeadToggle((HediffComp)controlsCompField.GetValue(gizmo), index);
        }

        private static void SyncedLesserUndeadToggle(HediffComp spawner, int index)
        {
            if (spawner == null || index < 0 || index >= LesserUndeadToggleFields.Length)
                return;

            var field = AccessTools.Field(spawnerType, LesserUndeadToggleFields[index]);
            field.SetValue(spawner, !(bool)field.GetValue(spawner));

            var pawn = spawner.Pawn;
            if (pawn?.Map == null)
                return;
            foreach (var other in pawn.Map.mapPawns.AllPawnsSpawned.ToList())
            {
                var hediff = other.health?.hediffSet?.hediffs.FirstOrDefault(h => lesserUndeadHediffType.IsInstanceOfType(h));
                if (hediff == null || lesserUndeadOverseerField.GetValue(hediff) != pawn)
                    continue;
                updateShouldFeed.Invoke(hediff, []);
                other.jobs?.EndCurrentJob(JobCondition.InterruptForced);
            }
        }

        private static void PreLesserUndeadSettingsDraw(Window __instance, ref bool __state)
        {
            if (!MP.IsInMultiplayer)
                return;
            var comp = settingsCompField.GetValue(__instance);
            if (comp == null)
                return;
            MP.WatchBegin();
            foreach (var field in lesserUndeadSettingSyncFields)
                field.Watch(comp);
            __state = true;
        }

        private static Exception FinalizeWatchEnd(Exception __exception, bool __state)
        {
            if (__state)
                MP.WatchEnd();
            return __exception;
        }

        private static bool PreLesserUndeadAreaOption(object __instance, MethodBase __originalMethod)
        {
            if (!MP.InInterface)
                return true;

            var dialog = __instance as Window ?? AccessTools.Field(__instance.GetType(), "<>4__this").GetValue(__instance) as Window;
            // The area lambdas' closure holds one Area: "area" in the Workshop build, "area2" for the gnawer
            // lambdas in a rebuild from decompiled source - found by type, not by name. The "Unrestricted"
            // lambdas sit on the dialog itself and have none.
            var areaField = __instance is Window ? null : AccessTools.GetDeclaredFields(__instance.GetType())
                .FirstOrDefault(f => typeof(Area).IsAssignableFrom(f.FieldType));
            var area = areaField == null ? null : (Area)areaField.GetValue(__instance);
            SyncedLesserUndeadArea(dialog == null ? null : (HediffComp)settingsCompField.GetValue(dialog), area,
                gnawerAreaLambdas.Contains(LambdaKey(__originalMethod)));
            return false;
        }

        private static string LambdaKey(MethodBase method) => method.DeclaringType?.FullName + "::" + method.Name;

        private static void SyncedLesserUndeadArea(HediffComp spawner, Area area, bool gnawer)
        {
            if (spawner == null)
                return;
            if (gnawer)
            {
                AccessTools.Field(spawnerType, "gnawerArea").SetValue(spawner, area);
                var gnawerPawn = (Pawn)AccessTools.Field(spawnerType, "activeGnawer").GetValue(spawner);
                if (gnawerPawn?.playerSettings != null)
                    gnawerPawn.playerSettings.AreaRestrictionInPawnCurrentMap = area;
                return;
            }

            AccessTools.Field(spawnerType, "selectedArea").SetValue(spawner, area);
            foreach (var pawn in (List<Pawn>)AccessTools.Field(spawnerType, "activeLesserUndead").GetValue(spawner))
            {
                if (pawn?.playerSettings != null)
                    pawn.playerSettings.AreaRestrictionInPawnCurrentMap = area;
            }
        }

        #endregion

        #region Energy gizmos and servitor toggles

        private static ISyncField servitorThresholdField;
        private static ISyncField spawnerThresholdField;
        private static ISyncField unsafeCastingField;
        private static FieldInfo servitorGizmoServitorField;
        private static FieldInfo needGizmoNeedField;
        private static FieldInfo undeadOverseerHediffDefField;

        private static void PatchEnergyGizmos()
        {
            const string servitor = "OneWithDeath.Building_ControlServitor";
            // Ordinals: 1 auto-transfer toggle, 2 transfer direction, 7 cancel the pending entry; 3 dev fill energy.
            MpCompat.RegisterLambdaMethod(servitor, nameof(Thing.GetGizmos), 1, 2, 7);
            MpCompat.RegisterLambdaMethod(servitor, nameof(Thing.GetGizmos), 3).SetDebugOnly();

            MP.RegisterSyncMethod(AccessTools.DeclaredMethod("OneWithDeath.HediffComp_NecroticLink:SetNecromancer"));

            var servitorType = AccessTools.TypeByName(servitor);
            servitorThresholdField = MP.RegisterSyncField(servitorType, "energyThreshold");
            spawnerThresholdField = MP.RegisterSyncField(spawnerType, "energyThreshold");
            unsafeCastingField = MP.RegisterSyncField(necroticEnergyType, "unsafeCastingAllowed");

            var servitorGizmoType = AccessTools.TypeByName("OneWithDeath.Gizmo_ServitorEnergy");
            var needGizmoType = AccessTools.TypeByName("OneWithDeath.Gizmo_NecroticEnergyNeed");
            servitorGizmoServitorField = AccessTools.Field(servitorGizmoType, "servitor");
            needGizmoNeedField = AccessTools.Field(needGizmoType, "need");
            undeadOverseerHediffDefField = AccessTools.Field("OneWithDeath.MyModDefs:UndeadOverseer");

            var type = typeof(OneWithDeath);
            var watchEnd = new HarmonyMethod(type, nameof(FinalizeWatchEnd));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(servitorGizmoType, nameof(Gizmo.GizmoOnGUI)),
                prefix: new HarmonyMethod(type, nameof(PreServitorEnergyGizmo)), finalizer: watchEnd);
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(needGizmoType, nameof(Gizmo.GizmoOnGUI)),
                prefix: new HarmonyMethod(type, nameof(PreNecroticEnergyGizmo)), finalizer: watchEnd);
        }

        private static void PreServitorEnergyGizmo(Gizmo __instance, ref bool __state)
        {
            if (!MP.IsInMultiplayer)
                return;
            var building = servitorGizmoServitorField.GetValue(__instance);
            if (building == null)
                return;
            MP.WatchBegin();
            servitorThresholdField.Watch(building);
            __state = true;
        }

        private static void PreNecroticEnergyGizmo(Gizmo __instance, ref bool __state)
        {
            if (!MP.IsInMultiplayer)
                return;
            if (needGizmoNeedField.GetValue(__instance) is not Need need)
                return;
            MP.WatchBegin();
            unsafeCastingField.Watch(need);
            var hediff = need.pawn?.health?.hediffSet?.GetFirstHediffOfDef((HediffDef)undeadOverseerHediffDefField.GetValue(null)) as HediffWithComps;
            var spawner = hediff?.comps?.FirstOrDefault(c => spawnerType.IsInstanceOfType(c));
            if (spawner != null)
                spawnerThresholdField.Watch(spawner);
            __state = true;
        }

        #endregion

        #region Forges

        private static Type forgeCompType;
        private static FieldInfo forgeExperienceField;
        private static FieldInfo forgeLevelField;
        private static FieldInfo forgePointsField;
        private static FieldInfo forgePointWasterField;
        private static FieldInfo forgeUpgradesField;
        private static FieldInfo forgeModsField;
        private static MethodInfo pushUpdatesToAllMinions;

        private static object forgeScopeComp;
        private static ForgeState forgeSnapshot;
        private static bool forgePushRequested;

        private sealed class ForgeState
        {
            public long experience;
            public int level;
            public int points;
            public int pointWaster;
            public List<string> upgradeKeys;
            public List<int> upgradeValues;
            public List<string> mods;

            public bool SameAs(ForgeState other) =>
                experience == other.experience && level == other.level && points == other.points &&
                pointWaster == other.pointWaster && upgradeKeys.SequenceEqual(other.upgradeKeys) &&
                upgradeValues.SequenceEqual(other.upgradeValues) && mods.SequenceEqual(other.mods);
        }

        private static void PatchForges()
        {
            forgeCompType = AccessTools.TypeByName("OneWithDeath.HediffComp_UndeadForge");
            forgeExperienceField = AccessTools.Field(forgeCompType, "experience");
            forgeLevelField = AccessTools.Field(forgeCompType, "level");
            forgePointsField = AccessTools.Field(forgeCompType, "points");
            forgePointWasterField = AccessTools.Field(forgeCompType, "pointWasterLevel");
            forgeUpgradesField = AccessTools.Field(forgeCompType, "upgrades");
            forgeModsField = AccessTools.Field(forgeCompType, "activeOverseerMods");
            pushUpdatesToAllMinions = AccessTools.DeclaredMethod(forgeCompType, "PushUpdatesToAllMinions");

            var type = typeof(OneWithDeath);
            var finalizer = new HarmonyMethod(type, nameof(FinalizeForgeScope));
            var necroForge = AccessTools.TypeByName("OneWithDeath.NecromancerForge");
            var overseerForge = AccessTools.TypeByName("OneWithDeath.OverseerForge");
            foreach (var forge in new[] { necroForge, overseerForge })
            {
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(forge, "Draw"),
                    prefix: new HarmonyMethod(type, nameof(PreForgeDraw)), finalizer: finalizer);
            }

            // The reset confirmations run later from a Dialog_MessageBox: NecromancerForge.TryResetPoints
            // lambda 0 and OverseerForge.Draw lambda 0.
            var lambdaPrefix = new HarmonyMethod(type, nameof(PreForgeLambda));
            MpCompat.harmony.Patch(MpMethodUtil.GetLambda(necroForge, "TryResetPoints", MethodType.Normal, null, 0),
                prefix: lambdaPrefix, finalizer: finalizer);
            MpCompat.harmony.Patch(MpMethodUtil.GetLambda(overseerForge, "Draw", MethodType.Normal, null, 0),
                prefix: lambdaPrefix, finalizer: finalizer);

            MpCompat.harmony.Patch(pushUpdatesToAllMinions, prefix: new HarmonyMethod(type, nameof(PrePushUpdatesToAllMinions)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(forgeCompType, "PullUpdatesFromNecromancer"),
                prefix: new HarmonyMethod(type, nameof(PrePullUpdatesFromNecromancer)));
            MP.RegisterSyncMethod(type, nameof(SyncedForgeState));
        }

        private static ForgeState CaptureForge(object comp)
        {
            var upgrades = (Dictionary<string, int>)forgeUpgradesField.GetValue(comp) ?? [];
            return new ForgeState
            {
                experience = (long)forgeExperienceField.GetValue(comp),
                level = (int)forgeLevelField.GetValue(comp),
                points = (int)forgePointsField.GetValue(comp),
                pointWaster = (int)forgePointWasterField.GetValue(comp),
                upgradeKeys = upgrades.Keys.ToList(),
                upgradeValues = upgrades.Values.ToList(),
                mods = ((HashSet<string>)forgeModsField.GetValue(comp) ?? []).ToList(),
            };
        }

        private static void ApplyForge(object comp, ForgeState state)
        {
            forgeExperienceField.SetValue(comp, state.experience);
            forgeLevelField.SetValue(comp, state.level);
            forgePointsField.SetValue(comp, state.points);
            forgePointWasterField.SetValue(comp, state.pointWaster);

            var upgrades = (Dictionary<string, int>)forgeUpgradesField.GetValue(comp);
            if (upgrades == null)
                forgeUpgradesField.SetValue(comp, upgrades = new Dictionary<string, int>());
            upgrades.Clear();
            for (var i = 0; i < state.upgradeKeys.Count && i < state.upgradeValues.Count; i++)
                upgrades[state.upgradeKeys[i]] = state.upgradeValues[i];

            var mods = (HashSet<string>)forgeModsField.GetValue(comp);
            if (mods == null)
                forgeModsField.SetValue(comp, mods = new HashSet<string>());
            mods.Clear();
            foreach (var mod in state.mods)
                mods.Add(mod);
        }

        private static bool BeginForgeScope(object comp)
        {
            if (comp == null || forgeScopeComp != null || !MP.IsInMultiplayer || !MP.InInterface)
                return false;
            forgeScopeComp = comp;
            forgeSnapshot = CaptureForge(comp);
            forgePushRequested = false;
            return true;
        }

        private static void PreForgeDraw(HediffComp hediff, ref bool __state) => __state = BeginForgeScope(hediff);

        private static void PreForgeLambda(object __instance, ref bool __state)
            => __state = BeginForgeScope(AccessTools.Field(__instance.GetType(), "hediff")?.GetValue(__instance));

        private static Exception FinalizeForgeScope(Exception __exception, bool __state)
        {
            if (!__state)
                return __exception;

            var comp = forgeScopeComp;
            var before = forgeSnapshot;
            var push = forgePushRequested;
            forgeScopeComp = null;
            forgeSnapshot = null;
            forgePushRequested = false;

            var after = CaptureForge(comp);
            if (after.SameAs(before) && !push)
                return __exception;

            ApplyForge(comp, before);
            if (__exception == null)
            {
                SyncedForgeState((HediffComp)comp, after.experience - before.experience, after.level, after.points,
                    after.pointWaster, after.upgradeKeys, after.upgradeValues, after.mods, push);
            }

            return __exception;
        }

        private static bool PrePushUpdatesToAllMinions(object __instance)
        {
            if (forgeScopeComp == null || __instance != forgeScopeComp)
                return true;
            forgePushRequested = true;
            return false;
        }

        private static bool PrePullUpdatesFromNecromancer() => forgeScopeComp == null;

        private static void SyncedForgeState(HediffComp comp, long experienceDelta, int level, int points, int pointWaster,
            List<string> upgradeKeys, List<int> upgradeValues, List<string> mods, bool push)
        {
            if (comp == null || !forgeCompType.IsInstanceOfType(comp))
                return;
            ApplyForge(comp, new ForgeState
            {
                experience = Math.Max(0L, (long)forgeExperienceField.GetValue(comp) + experienceDelta),
                level = level,
                points = points,
                pointWaster = pointWaster,
                upgradeKeys = upgradeKeys ?? [],
                upgradeValues = upgradeValues ?? [],
                mods = mods ?? [],
            });
            if (push)
                pushUpdatesToAllMinions.Invoke(comp, []);
        }

        #endregion

        #region Soul orb, corpse teleport, weather, stabilizer, dev pocket map

        private static Type soulOrbDialogType;
        private static Type storedSoulCompType;
        private static Type deceasedDialogType;
        private static Type dimensionStatusType;
        private static MethodInfo performTransfer;
        private static MethodInfo teleportCorpse;
        private static ISyncField dimensionLevelField;

        private static void PatchSmallDialogs()
        {
            var type = typeof(OneWithDeath);

            soulOrbDialogType = AccessTools.TypeByName("OneWithDeath.Dialog_SoulOrbUpgrade");
            storedSoulCompType = AccessTools.TypeByName("OneWithDeath.CompStoredSoul");
            performTransfer = AccessTools.DeclaredMethod(soulOrbDialogType, "PerformTransfer");
            MpCompat.harmony.Patch(performTransfer, prefix: new HarmonyMethod(type, nameof(PrePerformTransfer)));
            MP.RegisterSyncMethod(type, nameof(SyncedPerformTransfer));

            deceasedDialogType = AccessTools.TypeByName("OneWithDeath.Dialog_DeceasedUndead");
            teleportCorpse = AccessTools.DeclaredMethod(deceasedDialogType, "TeleportCorpse");
            MpCompat.harmony.Patch(teleportCorpse, prefix: new HarmonyMethod(type, nameof(PreTeleportCorpse)));
            MP.RegisterSyncMethod(type, nameof(SyncedTeleportCorpse));

            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("OneWithDeath.Dialog_DimensionEffects:ExecuteChangeWeather"),
                prefix: new HarmonyMethod(type, nameof(PreChangeWeather)));
            MP.RegisterSyncMethod(type, nameof(SyncedChangeWeather));

            // Ordinal 1: the stabilizer limit upgrade confirmation (0 and 2 are predicates).
            dimensionStatusType = AccessTools.TypeByName("OneWithDeath.Dialog_DimensionStatus");
            MpCompat.harmony.Patch(MpMethodUtil.GetLambda(dimensionStatusType, nameof(Window.DoWindowContents), MethodType.Normal, null, 1),
                prefix: new HarmonyMethod(type, nameof(PreStabilizerUpgrade)));
            MP.RegisterSyncMethod(type, nameof(SyncedStabilizerUpgrade));
            dimensionLevelField = MP.RegisterSyncField(trackerType, "dimensionLevel");
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(dimensionStatusType, nameof(Window.DoWindowContents)),
                prefix: new HarmonyMethod(type, nameof(PreDimensionStatusDraw)),
                finalizer: new HarmonyMethod(type, nameof(FinalizeWatchEnd)));
            // The status window also stores its recomputed "available points" into the tracker every frame while
            // open (necroTracker.dimensionPoints), on the viewing peer only; simulation keeps its own count (kill XP,
            // pocket map creation/destruction, external save restore). Keep the drawn value local.
            dimensionPointsField = AccessTools.DeclaredField(trackerType, "dimensionPoints");
            dimensionStatusTrackerField = AccessTools.DeclaredField(dimensionStatusType, "necroTracker");
            if (dimensionPointsField == null || dimensionStatusTrackerField == null)
                Log.Warning("MPCompat :: OneWithDeath - could not find Pawn_NecromancerTracker.dimensionPoints or Dialog_DimensionStatus.necroTracker, the status window rewrites the points on the viewing peer");
            else
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(dimensionStatusType, nameof(Window.DoWindowContents)),
                    prefix: new HarmonyMethod(typeof(DimensionPointsPatch), nameof(DimensionPointsPatch.Prefix)),
                    finalizer: new HarmonyMethod(typeof(DimensionPointsPatch), nameof(DimensionPointsPatch.Finalizer)));

            MP.RegisterSyncMethod(AccessTools.DeclaredMethod("OneWithDeath.Dialog_SetRitualCounter:ExecuteDestruction")).SetDebugOnly();
        }

        private static bool PrePerformTransfer(Window __instance, int upgradeChoice)
        {
            if (!MP.InInterface)
                return true;
            SyncedPerformTransfer((Pawn)AccessTools.Field(soulOrbDialogType, "consumer").GetValue(__instance),
                (Thing)AccessTools.Field(soulOrbDialogType, "orb").GetValue(__instance), upgradeChoice);
            return false;
        }

        private static void SyncedPerformTransfer(Pawn consumer, Thing orb, int upgradeChoice)
        {
            if (consumer == null || orb is not ThingWithComps { Destroyed: false } orbThing)
                return;
            var orbData = orbThing.AllComps.FirstOrDefault(c => storedSoulCompType.IsInstanceOfType(c));
            if (orbData == null)
                return;
            var carrier = FormatterServices.GetUninitializedObject(soulOrbDialogType);
            AccessTools.Field(soulOrbDialogType, "consumer").SetValue(carrier, consumer);
            AccessTools.Field(soulOrbDialogType, "orb").SetValue(carrier, orb);
            AccessTools.Field(soulOrbDialogType, "orbData").SetValue(carrier, orbData);
            performTransfer.Invoke(carrier, [upgradeChoice]);
        }

        private static bool PreTeleportCorpse(Window __instance, Corpse corpse)
        {
            if (!MP.InInterface)
                return true;
            SyncedTeleportCorpse(TrackerPawn(AccessTools.Field(deceasedDialogType, "tracker").GetValue(__instance)), corpse);
            return false;
        }

        private static void SyncedTeleportCorpse(Pawn necromancer, Corpse corpse)
        {
            var tracker = TrackerOf(necromancer);
            if (tracker == null || corpse is not { Spawned: true })
                return;
            var carrier = FormatterServices.GetUninitializedObject(deceasedDialogType);
            AccessTools.Field(deceasedDialogType, "tracker").SetValue(carrier, tracker);
            teleportCorpse.Invoke(carrier, [corpse]);
        }

        private static bool PreChangeWeather(Window __instance, WeatherDef weather)
        {
            if (!MP.InInterface)
                return true;
            SyncedChangeWeather((Map)AccessTools.Field(__instance.GetType(), "dimMap").GetValue(__instance), weather);
            __instance.Close();
            return false;
        }

        private static void SyncedChangeWeather(Map map, WeatherDef weather)
        {
            if (map != null && weather != null)
                map.weatherManager.TransitionTo(weather);
        }

        private static bool PreStabilizerUpgrade(Window __instance)
        {
            if (!MP.InInterface)
                return true;
            SyncedStabilizerUpgrade((Map)AccessTools.Field(dimensionStatusType, "dimMap").GetValue(__instance));
            return false;
        }

        private static void SyncedStabilizerUpgrade(Map map)
        {
            var comp = map == null ? null : getOrCreateDimensionComp(null, map);
            if (comp == null)
                return;
            var field = AccessTools.Field(comp.GetType(), "unlockedStabilizerLimit");
            field.SetValue(comp, (int)field.GetValue(comp) + 1);
        }

        private static FieldInfo dimensionPointsField;
        private static FieldInfo dimensionStatusTrackerField;

        // Own class: Harmony requires every patch class on one method to agree on the __state type, and
        // PreDimensionStatusDraw/FinalizeWatchEnd (this class, same method) use a bool.
        private static class DimensionPointsPatch
        {
            public static void Prefix(Window __instance, out (object tracker, int points)? __state)
            {
                __state = null;
                if (!MP.IsInMultiplayer)
                    return;
                var tracker = dimensionStatusTrackerField.GetValue(__instance);
                if (tracker != null)
                    __state = (tracker, (int)dimensionPointsField.GetValue(tracker));
            }

            public static Exception Finalizer(Exception __exception, (object tracker, int points)? __state)
            {
                if (__state is { } state)
                    dimensionPointsField.SetValue(state.tracker, state.points);
                return __exception;
            }
        }

        private static void PreDimensionStatusDraw(Window __instance, ref bool __state)
        {
            if (!MP.IsInMultiplayer)
                return;
            var tracker = AccessTools.Field(dimensionStatusType, "necroTracker").GetValue(__instance);
            if (tracker == null)
                return;
            MP.WatchBegin();
            dimensionLevelField.Watch(tracker);
            __state = true;
        }

        #endregion

        #region Book of the Dead ability bar

        private static FieldInfo bookPawnField;
        private static FieldInfo trackerAbilitiesInBarField;
        private static Pawn drawingBookPawn;

        private static void PatchBookOfTheDead()
        {
            var bookType = AccessTools.TypeByName("OneWithDeath.Dialog_BookOfTheDead");
            bookPawnField = AccessTools.Field(bookType, "pawn");
            trackerAbilitiesInBarField = AccessTools.Field(trackerType, "abilitiesInBar");

            var type = typeof(OneWithDeath);
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(bookType, nameof(Window.DoWindowContents)),
                prefix: new HarmonyMethod(type, nameof(PreBookDraw)),
                finalizer: new HarmonyMethod(type, nameof(FinalizeBookDraw)),
                transpiler: new HarmonyMethod(type, nameof(RerouteAbilityBar)));
            MP.RegisterSyncMethod(type, nameof(SyncedSetAbilityInBar));
        }

        private static IEnumerable<CodeInstruction> RerouteAbilityBar(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            var listAdd = AccessTools.DeclaredMethod(typeof(List<string>), nameof(List<string>.Add));
            var listRemove = AccessTools.DeclaredMethod(typeof(List<string>), nameof(List<string>.Remove));
            int adds = 0, removes = 0;

            foreach (var ci in instr)
            {
                if (ci.Calls(listAdd))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = AccessTools.DeclaredMethod(typeof(OneWithDeath), nameof(AbilityBarAddHook));
                    adds++;
                }
                else if (ci.Calls(listRemove))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = AccessTools.DeclaredMethod(typeof(OneWithDeath), nameof(AbilityBarRemoveHook));
                    removes++;
                }

                yield return ci;
            }

            if (adds != 1 || removes != 1)
                Log.Warning($"MPCompat :: OneWithDeath - expected 1/1 abilitiesInBar Add/Remove calls in {original.FullDescription()}, found {adds}/{removes}");
        }

        private static void PreBookDraw(Window __instance)
        {
            if (MP.IsInMultiplayer)
                drawingBookPawn = (Pawn)bookPawnField.GetValue(__instance);
        }

        private static Exception FinalizeBookDraw(Exception __exception)
        {
            drawingBookPawn = null;
            return __exception;
        }

        private static void AbilityBarAddHook(List<string> list, string defName)
        {
            if (drawingBookPawn == null || !MP.InInterface)
                list.Add(defName);
            else
                SyncedSetAbilityInBar(drawingBookPawn, defName, true);
        }

        private static bool AbilityBarRemoveHook(List<string> list, string defName)
        {
            if (drawingBookPawn == null || !MP.InInterface)
                return list.Remove(defName);
            SyncedSetAbilityInBar(drawingBookPawn, defName, false);
            return false;
        }

        private static void SyncedSetAbilityInBar(Pawn pawn, string defName, bool inBar)
        {
            var tracker = TrackerOf(pawn);
            if (tracker == null || defName == null)
                return;
            var bar = (List<string>)trackerAbilitiesInBarField.GetValue(tracker);
            if (bar == null)
                trackerAbilitiesInBarField.SetValue(tracker, bar = []);
            if (!inBar)
                bar.Remove(defName);
            else if (!bar.Contains(defName))
                bar.Add(defName);
        }

        #endregion

        #region Enduvia saved-soul choice

        private static Type ritualGlobalDataType;
        private static Type soulDataType;
        private static MethodInfo serializeSoul;
        private static MethodInfo deserializeSoul;

        private static void PatchEnduviaSoul()
        {
            ritualGlobalDataType = AccessTools.TypeByName("OneWithDeath.RitualGlobalData");
            soulDataType = AccessTools.TypeByName("OneWithDeath.SoulData");
            var serializer = AccessTools.TypeByName("OneWithDeath.NecromancerSerializer");
            serializeSoul = AccessTools.DeclaredMethod(serializer, "SerializeToString", [soulDataType]);
            deserializeSoul = AccessTools.DeclaredMethod(serializer, "DeserializeFromString", [typeof(string), typeof(Pawn)]);

            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("OneWithDeath.Comp_RitualTarget_Enduvia:StartRitual"),
                prefix: new HarmonyMethod(typeof(OneWithDeath), nameof(PreEnduviaStartRitual)));
            MP.RegisterSyncMethod(typeof(OneWithDeath), nameof(SyncedEnduviaSoul));
        }

        private static object RitualStatic(string name) => AccessTools.Field(ritualGlobalDataType, name).GetValue(null);

        private static void SetRitualStatic(string name, object value) => AccessTools.Field(ritualGlobalDataType, name).SetValue(null, value);

        private static void PreEnduviaStartRitual(PsychicRitualDef ritualDef)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return;

            var soul = RitualStatic("SoulWithActiveTraitsOnly");
            string soulString = null;
            try
            {
                if (soul != null)
                    soulString = (string)serializeSoul.Invoke(null, [soul]);
            }
            catch (Exception e)
            {
                Log.Error($"MPCompat :: OneWithDeath - could not serialize the Enduvia soul choice: {e}");
            }

            var context = ritualDef?.FindCandidatePool()?.AllCandidatePawns?.FirstOrDefault(p => p != null && p.RaceProps.Humanlike)
                          ?? PawnsFinder.AllMaps_FreeColonists.FirstOrDefault(p => p.RaceProps.Humanlike);
            SyncedEnduviaSoul((bool)RitualStatic("NoSoulRitual"), (string)RitualStatic("SelectedSoulID"), soulString,
                (List<string>)RitualStatic("TraitDefNamesToDiscard") ?? [], context);
        }

        private static void SyncedEnduviaSoul(bool noSoul, string soulId, string soulString, List<string> traitsToDiscard, Pawn context)
        {
            object soul = null;
            if (!string.IsNullOrEmpty(soulString) && context != null)
            {
                try
                {
                    soul = deserializeSoul.Invoke(null, [soulString, context]);
                }
                catch (Exception e)
                {
                    Log.Error($"MPCompat :: OneWithDeath - could not read the synced Enduvia soul choice: {e}");
                }
            }

            SetRitualStatic("NoSoulRitual", noSoul);
            SetRitualStatic("SelectedSoulID", soulId);
            SetRitualStatic("SoulWithActiveTraitsOnly", soul);
            SetRitualStatic("TraitDefNamesToDiscard", traitsToDiscard is { Count: > 0 } ? traitsToDiscard : null);
        }

        #endregion

    }
}
