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
    // Not synced, by design or still open: Dialog_ManageUndeadGenes edits mod settings (local per
    // player, compared on join); the Enduvia ritual reads soul files from the local disk and keeps
    // its choice in static RitualGlobalData only on the choosing peer (structural). Not audited yet:
    // the control group, shambler settings, forge and Book of the Dead ability bar dialogs.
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
    }
}
