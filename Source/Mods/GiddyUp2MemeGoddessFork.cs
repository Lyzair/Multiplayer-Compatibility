using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    // Giddy-Up 2 - this workspace's installed clone (public-git/GiddyUp2) ships packageId
    // "MemeGoddess.GiddyUp" in About.xml, NOT "Owlchemist.GiddyUp" - the packageId the
    // existing GiddyUp2.cs (above) targets. MpCompat's mod-lookup joins by exact packageId
    // (after stripping _steam/_copy suffixes only, no synonym mapping), so that patch never
    // activates against this install; it's a coverage mismatch, not a duplicate patch. This
    // class targets the packageId actually installed and covers two more unsynced
    // gizmo-action entry points that GiddyUp2.cs doesn't address.
    //
    // GiddyUpCore.RideAndRoll.Harmony.Pawn_GetGizmos.Postfix (Source/RideAndRoll/Harmony/
    // PawnGizmos.cs) adds a "Leave Rider" Command_Action whose action is
    // `() => PawnEndCurrentJob(__instance)` - PawnEndCurrentJob calls
    // pawn.jobs.EndCurrentJob(JobCondition.InterruptForced) directly. Unlike
    // Pawn_JobTracker.TryTakeOrderedJob (globally synced by MP core), EndCurrentJob is not
    // covered generically. The lambda closes over the postfix's `__instance` local -
    // RegisterLambdaDelegate, ordinal 0 (only lambda in the method).
    //
    // GiddyUp.Harmony.Patch_PawnGetGizmos.Postfix (Source/Core/Harmony/GetGizmos.cs)
    // rebinds the vanilla "Release Animals" Command_Toggle's toggleAction to
    // `() => UpdateAnimalRelease(__instance.pawn, ref __instance.animalsReleased)`.
    // UpdateAnimalRelease flips `animalsReleased` and, when releasing, calls
    // `current.jobs.EndCurrentJob(...)` on every mastered animal - also unsynced. The mod
    // even carries a commented-out `//[SyncMethod]` attribute on UpdateAnimalRelease,
    // suggesting the author intended native MP support here that was never wired up. The
    // lambda closes over `__instance` - RegisterLambdaDelegate, ordinal 0.
    //
    // Saddle Up's "Mount" gizmo (SaddleUp.Pawn_GetGizmos_SU2) calls Coordinator.MountPawn, which
    // queues the pawn on a MapComponent; Coordinator.MapComponentTick then pairs riders with mounts
    // and orders the mount jobs. MountPawn is synced, and in MP it skips its unpause-for-a-tick
    // trick. The pairing reads Find.CurrentMap and Pawn.DrawPos (the interpolated render position),
    // both client-local - the map is replaced with the component's own, DrawPos with the cell.
    [MpCompatFor("MemeGoddess.GiddyUp")]
    public class GiddyUp2MemeGoddessFork
    {
        public GiddyUp2MemeGoddessFork(ModContentPack mod)
        {
            var rideAndRollType = AccessTools.TypeByName("GiddyUpCore.RideAndRoll.Harmony.Pawn_GetGizmos");
            if (rideAndRollType == null)
                Log.Warning("MPCompat :: GiddyUp2MemeGoddessFork - could not find type GiddyUpCore.RideAndRoll.Harmony.Pawn_GetGizmos, skipping");
            else
                MpCompat.RegisterLambdaDelegate(rideAndRollType, "Postfix", 0);

            var releaseAnimalsType = AccessTools.TypeByName("GiddyUp.Harmony.Patch_PawnGetGizmos");
            if (releaseAnimalsType == null)
                Log.Warning("MPCompat :: GiddyUp2MemeGoddessFork - could not find type GiddyUp.Harmony.Patch_PawnGetGizmos, skipping");
            else
                MpCompat.RegisterLambdaDelegate(releaseAnimalsType, "Postfix", 0);

            // Float menu mount options (sync-lint ISSUES #263): Mount / Dismount / Dismount without hitching / Switch
            // mount on an animal (GiddyUp.Harmony.FloatMenuUtility.AddMountingOptions, delegates 0-3) and Mount /
            // Dismount on a mech (GiddyUpMechanoids.Utility.AddMountingOptionsMech, delegates 0-1) call GoMount /
            // Dismount / ForceMountMech / DismountMech directly - jobs started and ended, mount data and rope state
            // changed on the clicking peer only. GiddyUp2.cs registers the animal ones for Owlchemist.GiddyUp only.
            // The closures capture ExtendedPawnData (riderData / pawnData), synced by its pawn.
            var pawnDataType = AccessTools.TypeByName("GiddyUp.ExtendedPawnData");
            var getPawnData = AccessTools.DeclaredMethod(AccessTools.TypeByName("GiddyUp.StorageUtility"), "GetExtendedPawnData");
            if (pawnDataType == null || getPawnData == null)
                Log.Warning("MPCompat :: GiddyUp2MemeGoddessFork - could not find ExtendedPawnData/GetExtendedPawnData, mount float menu options stay unsynced");
            else
            {
                extendedPawnDataPawn = AccessTools.PropertyGetter(pawnDataType, "Pawn");
                getExtendedPawnData = MethodInvoker.GetHandler(getPawnData);
                MP.RegisterSyncWorker<object>(SyncExtendedPawnData, pawnDataType);

                var floatMenuType = AccessTools.TypeByName("GiddyUp.Harmony.FloatMenuUtility");
                if (floatMenuType == null)
                    Log.Warning("MPCompat :: GiddyUp2MemeGoddessFork - could not find type GiddyUp.Harmony.FloatMenuUtility, mount float menu options stay unsynced");
                else
                    MpCompat.RegisterLambdaDelegate(floatMenuType, "AddMountingOptions", 0, 1, 2, 3);

                var mechUtilityType = AccessTools.TypeByName("GiddyUpMechanoids.Utility");
                if (mechUtilityType != null && AccessTools.DeclaredMethod(mechUtilityType, "AddMountingOptionsMech") != null)
                    MpCompat.RegisterLambdaDelegate(mechUtilityType, "AddMountingOptionsMech", 0, 1);

                // Pawn table checkboxes: "Mountable by colonists" / "Mountable by slaves" (Animals tab) write
                // ExtendedPawnData.automount, "Allowed to ride" (Assign tab, and any table that lists the column, e.g. the
                // RWoM golem tab) writes canRide - both read by the simulation's auto-mount decision
                // (MountUtility.GetBestAnimal / IsMountableUtility). The clicking peer changed them alone. GiddyUp2.cs
                // syncs the two Mountable columns for Owlchemist.GiddyUp only. Synced here without the PawnTable argument
                // (none of the three uses it; MP's PawnTable worker assumes the open main tab holds it).
                foreach (var columnTypeName in new[]
                         {
                             "GiddyUpRideAndRoll.PawnColumnWorker_Mountable_Colonists",
                             "GiddyUpRideAndRoll.PawnColumnWorker_Mountable_Slaves",
                             "GiddyUpRideAndRoll.PawnColumnWorker_AllowedToRide",
                         })
                {
                    var setValue = AccessTools.DeclaredMethod(AccessTools.TypeByName(columnTypeName), "SetValue");
                    if (setValue == null)
                        Log.Warning($"MPCompat :: GiddyUp2MemeGoddessFork - could not find {columnTypeName}.SetValue, the column stays unsynced");
                    else
                        MpCompat.harmony.Patch(setValue, prefix: new HarmonyMethod(typeof(GiddyUp2MemeGoddessFork), nameof(PreColumnSetValue)));
                }
                MP.RegisterSyncMethod(typeof(GiddyUp2MemeGoddessFork), nameof(SyncedColumnSetValue));

                InitCaravanWidget(pawnDataType);

                // ExtendedDataStorage.GetExtendedPawnData creates and stores an entry for any pawn it has none for, and
                // drawing, tooltips, the pawn tables and float menus call it - so a peer's store grew with what that
                // player looked at (ISSUES #700: client 638 entries, host 627). RemountFix iterates the store in its
                // order (GoMount per mounted pawn, job ids drawn in that order), and saves differ. In the interface a
                // missing entry is answered with a default one kept outside the store; every write from the interface is
                // a synced call that looks the pawn up again in the simulation, which stores it there on every peer.
                var storageType = AccessTools.TypeByName("GiddyUp.ExtendedDataStorage");
                var getStored = storageType == null ? null : AccessTools.DeclaredMethod(storageType, "GetExtendedPawnData", new[] { typeof(Pawn) });
                extendedPawnDataCtor = AccessTools.DeclaredConstructor(pawnDataType, new[] { typeof(Pawn) });
                if (getStored == null || extendedPawnDataCtor == null || AccessTools.DeclaredField(storageType, "_extendedPawnDataStore") == null)
                    Log.Warning("MPCompat :: GiddyUp2MemeGoddessFork - could not find ExtendedDataStorage.GetExtendedPawnData/_extendedPawnDataStore, the interface keeps adding store entries");
                else
                    MpCompat.harmony.Patch(getStored, prefix: new HarmonyMethod(typeof(GiddyUp2MemeGoddessFork), nameof(PreGetExtendedPawnData)));
            }

            // No-mount / drop-animal area designators (sync-lint ISSUES #365). Designator_GU.ProcessInput >
            // SetSelectedArea creates the Area_GU (Area ctor draws an area id, Rand colour) and adds it to the
            // AreaManager on the clicking peer only, and the designator's SelectedArea is only set there - a remote
            // peer executing the synced DesignateSingleCell had no area at all. In MP the area is created by a synced
            // (map, label) call, SelectedArea resolves lazily by label on every peer, and the designator sync worker
            // carries it. GiddyUp2.cs does the same job for packageId Owlchemist.GiddyUp (fields selectedArea/areaLabel).
            var designatorType = AccessTools.TypeByName("GiddyUp.Designator_GU");
            var areaType = AccessTools.TypeByName("GiddyUp.Area_GU");
            var selectedAreaGetter = designatorType == null ? null : AccessTools.DeclaredPropertyGetter(designatorType, "SelectedArea");
            areaCtor = areaType == null ? null : AccessTools.DeclaredConstructor(areaType, [typeof(AreaManager), typeof(string)]);
            if (selectedAreaGetter == null || areaCtor == null || AccessTools.DeclaredField(designatorType, "_areaLabel") == null)
                Log.Warning("MPCompat :: GiddyUp2MemeGoddessFork - could not find Designator_GU.SelectedArea/_areaLabel or the Area_GU(AreaManager, string) constructor, area designators stay unsynced");
            else
            {
                designatorAreaLabel = AccessTools.FieldRefAccess<string>(designatorType, "_areaLabel");
                designatorSelectedArea = AccessTools.FieldRefAccess<Area>(designatorType, "<SelectedArea>k__BackingField");
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(designatorType, "ProcessInput"),
                    prefix: new HarmonyMethod(typeof(GiddyUp2MemeGoddessFork), nameof(PreDesignatorProcessInput)));
                MpCompat.harmony.Patch(selectedAreaGetter,
                    postfix: new HarmonyMethod(typeof(GiddyUp2MemeGoddessFork), nameof(PostSelectedArea)));
                MP.RegisterSyncMethod(typeof(GiddyUp2MemeGoddessFork), nameof(SyncedCreateArea));
                // Designator_GU has no parameterless constructor, its subclasses do - same as GiddyUp2.cs.
                MP.RegisterSyncWorker<Designator>(SyncGiddyUpDesignator, designatorType, isImplicit: true, shouldConstruct: true);
            }

            var coordinatorType = AccessTools.TypeByName("GiddyUpCore.SaddleUp.Coordinator");
            if (coordinatorType == null)
            {
                Log.Warning("MPCompat :: GiddyUp2MemeGoddessFork - could not find type GiddyUpCore.SaddleUp.Coordinator, skipping");
                return;
            }

            monitoredPawnsField = AccessTools.FieldRefAccess<List<Pawn>>(coordinatorType, "MonitoredPawns");
            wakeUpField = AccessTools.FieldRefAccess<bool>(coordinatorType, "WakeUp");

            var mountPawn = AccessTools.DeclaredMethod(coordinatorType, "MountPawn");
            MP.RegisterSyncMethod(mountPawn);
            MpCompat.harmony.Patch(mountPawn,
                prefix: new HarmonyMethod(typeof(GiddyUp2MemeGoddessFork), nameof(PreMountPawn)));

            var tick = AccessTools.DeclaredMethod(coordinatorType, "MapComponentTick");
            PatchingUtilities.ReplaceCurrentMapUsage(tick);

            var transpiler = new HarmonyMethod(typeof(GiddyUp2MemeGoddessFork), nameof(ReplaceDrawPos));
            var tickLambdas = coordinatorType.GetNestedTypes(AccessTools.all)
                .Prepend(coordinatorType)
                .SelectMany(AccessTools.GetDeclaredMethods)
                .Where(m => m.Name.Contains("<MapComponentTick>"));
            // The DrawPos reads sit in the MapComponentTick closures (MinBy / pairing distance), not in its body, so
            // the check is over the method and its lambdas together.
            drawPosReplaced = 0;
            foreach (var method in tickLambdas.Prepend(tick))
                MpCompat.harmony.Patch(method, transpiler: transpiler);
            if (drawPosReplaced == 0)
                Log.Warning("MPCompat :: GiddyUp2MemeGoddessFork - no DrawPos read found in Coordinator.MapComponentTick or its lambdas, mount pairing may read the render position");
        }

        private static MethodInfo extendedPawnDataPawn;
        private static FastInvokeHandler getExtendedPawnData;
        private static ConstructorInfo extendedPawnDataCtor;
        private static readonly ConditionalWeakTable<Pawn, object> interfacePawnData = new();

        private static bool PreGetExtendedPawnData(Pawn pawn, System.Collections.IDictionary ____extendedPawnDataStore, ref object __result)
        {
            if (pawn == null || !MP.IsInMultiplayer || !MP.InInterface || ____extendedPawnDataStore.Contains(pawn.thingIDNumber))
                return true;

            __result = interfacePawnData.GetValue(pawn, p => extendedPawnDataCtor.Invoke(new object[] { p }));
            return false;
        }

        private static void SyncExtendedPawnData(SyncWorker sync, ref object pawnData)
        {
            if (sync.isWriting)
                sync.Write(pawnData == null ? null : (Pawn)extendedPawnDataPawn.Invoke(pawnData, null));
            else
            {
                var pawn = sync.Read<Pawn>();
                pawnData = pawn == null ? null : getExtendedPawnData(null, pawn);
            }
        }

        private static bool PreColumnSetValue(PawnColumnWorker __instance, Pawn pawn, bool value)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            SyncedColumnSetValue(__instance, pawn, value);
            return false;
        }

        private static void SyncedColumnSetValue(PawnColumnWorker worker, Pawn pawn, bool value)
        {
            if (worker is PawnColumnWorker_Checkbox checkbox && pawn != null)
                checkbox.SetValue(pawn, value, null);
        }

        // Caravan / transporter / split-caravan dialogs (GiddyUpCaravan.Harmony.Patch_TransferableOneWayWidget, active
        // with the caravans module): AddMountSelector runs per drawn row and calls SetSelectedForCaravan, which writes
        // ExtendedPawnData.selectedForCaravan and auto-pairs riders with mounts (ReservedMount / ReservedBy) from the
        // row's CountToTransfer - on the peer that has the dialog open, every frame. The rider dropdown options
        // (HandleAnimal lambdas: pick a rider / no rider) write the same pairing. Patch_PrepareCaravan_Leave mounts each
        // rider on its ReservedMount when the caravan leaves, and Dismount / the mount jobs read the reservations, so
        // the pairing must be identical everywhere. In MP the interface only checks whether SetSelectedForCaravan would
        // change anything and sends it (with the row's synced count) as one command; the dropdown picks are commands.
        private static FastInvokeHandler setSelectedForCaravan;
        private static FastInvokeHandler selectMountRider;
        private static FastInvokeHandler clearMountRider;
        private static AccessTools.FieldRef<object, bool> selectedForCaravanField;
        private static AccessTools.FieldRef<object, Pawn> reservedMountField;
        private static AccessTools.FieldRef<object, Pawn> reservedByField;
        private static AccessTools.FieldRef<TransferableOneWay, int> transferableCountField;
        private static AccessTools.FieldRef<object, Pawn> pickNoRiderAnimal;
        private static AccessTools.FieldRef<object, Pawn> pickRiderRider;
        private static AccessTools.FieldRef<object, object> pickRiderParent;
        private static readonly Dictionary<int, float> pendingCaravanSelection = new();

        private static void InitCaravanWidget(Type pawnDataType)
        {
            var widgetType = AccessTools.TypeByName("GiddyUpCaravan.Harmony.Patch_TransferableOneWayWidget");
            var setSelected = widgetType == null ? null : AccessTools.DeclaredMethod(widgetType, "SetSelectedForCaravan");
            var select = widgetType == null ? null : AccessTools.DeclaredMethod(widgetType, "SelectMountRider");
            var clear = widgetType == null ? null : AccessTools.DeclaredMethod(widgetType, "ClearMountRider");
            if (setSelected == null || select == null || clear == null)
            {
                Log.Warning("MPCompat :: GiddyUp2MemeGoddessFork - could not find Patch_TransferableOneWayWidget.SetSelectedForCaravan/SelectMountRider/ClearMountRider, caravan rider pairing stays unsynced");
                return;
            }

            setSelectedForCaravan = MethodInvoker.GetHandler(setSelected);
            selectMountRider = MethodInvoker.GetHandler(select);
            clearMountRider = MethodInvoker.GetHandler(clear);
            selectedForCaravanField = AccessTools.FieldRefAccess<bool>(pawnDataType, "selectedForCaravan");
            reservedMountField = AccessTools.FieldRefAccess<Pawn>(pawnDataType, "_reservedMount");
            reservedByField = AccessTools.FieldRefAccess<Pawn>(pawnDataType, "_reservedBy");
            transferableCountField = AccessTools.FieldRefAccess<TransferableOneWay, int>("countToTransfer");

            MpCompat.harmony.Patch(setSelected,
                prefix: new HarmonyMethod(typeof(GiddyUp2MemeGoddessFork), nameof(PreSetSelectedForCaravan)));
            MP.RegisterSyncMethod(typeof(GiddyUp2MemeGoddessFork), nameof(SyncedSetSelectedForCaravan));

            // <HandleAnimal>b__0: "No rider" (closure: animalData, animal, trad); <HandleAnimal>b__1: pick a rider
            // (closure: rider, pawnData, CS$<>8__locals1 -> the first closure).
            var noRider = MpMethodUtil.GetLambda(widgetType, "HandleAnimal", lambdaOrdinal: 0);
            var pickRider = MpMethodUtil.GetLambda(widgetType, "HandleAnimal", lambdaOrdinal: 1);
            pickNoRiderAnimal = AccessTools.FieldRefAccess<Pawn>(noRider.DeclaringType, "animal");
            pickRiderRider = AccessTools.FieldRefAccess<Pawn>(pickRider.DeclaringType, "rider");
            pickRiderParent = AccessTools.FieldRefAccess<object>(pickRider.DeclaringType, "CS$<>8__locals1");
            MpCompat.harmony.Patch(noRider, prefix: new HarmonyMethod(typeof(GiddyUp2MemeGoddessFork), nameof(PreNoRider)));
            MpCompat.harmony.Patch(pickRider, prefix: new HarmonyMethod(typeof(GiddyUp2MemeGoddessFork), nameof(PrePickRider)));
            MP.RegisterSyncMethod(typeof(GiddyUp2MemeGoddessFork), nameof(SyncedPickRider));
        }

        private static bool PreSetSelectedForCaravan(Pawn pawn, TransferableOneWay trad, List<Pawn> pawns)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || pawn == null || trad == null)
                return true;

            // Same conditions as SetSelectedForCaravan, read only.
            var data = getExtendedPawnData(null, pawn);
            var count = trad.CountToTransfer;
            var selected = selectedForCaravanField(data);
            var mount = reservedMountField(data);
            var changes = count == 0
                ? selected || mount != null || reservedByField(data) != null
                : !selected;
            if (mount != null && (mount.Dead || mount.Downed))
                changes = true;

            if (changes)
            {
                var now = Time.realtimeSinceStartup;
                // One command per pawn until it has executed here (or a second has passed), not one per frame.
                if (!pendingCaravanSelection.TryGetValue(pawn.thingIDNumber, out var sent) || now - sent > 1f)
                {
                    pendingCaravanSelection[pawn.thingIDNumber] = now;
                    SyncedSetSelectedForCaravan(pawn, count, pawns);
                }
            }

            return false;
        }

        private static void SyncedSetSelectedForCaravan(Pawn pawn, int count, List<Pawn> pawns)
        {
            if (pawn == null)
                return;
            pendingCaravanSelection.Remove(pawn.thingIDNumber);

            // SetSelectedForCaravan reads only the row's CountToTransfer; a stand-in row carries the sent count.
            var trad = new TransferableOneWay();
            trad.things.Add(pawn);
            transferableCountField(trad) = count;
            setSelectedForCaravan(null, pawn, trad, pawns ?? new List<Pawn>());
        }

        private static bool PreNoRider(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            // The option also sets the row's count to 1; it is only offered for an animal already selected for the
            // caravan, whose (pawn) row count is 1 already.
            SyncedPickRider(pickNoRiderAnimal(__instance), null);
            return false;
        }

        private static bool PrePickRider(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            SyncedPickRider(pickNoRiderAnimal(pickRiderParent(__instance)), pickRiderRider(__instance));
            return false;
        }

        private static void SyncedPickRider(Pawn animal, Pawn rider)
        {
            if (animal == null)
                return;

            var animalData = getExtendedPawnData(null, animal);
            if (rider == null)
                clearMountRider(null, animalData);
            else
                selectMountRider(null, animalData, getExtendedPawnData(null, rider), animal, rider);
        }

        private static ConstructorInfo areaCtor;
        private static AccessTools.FieldRef<object, string> designatorAreaLabel;
        private static AccessTools.FieldRef<object, Area> designatorSelectedArea;

        private static bool PreDesignatorProcessInput(Designator __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (!__instance.CheckCanInteract())
                return false;

            var map = __instance.Map;
            var label = designatorAreaLabel(__instance);
            if (map != null && map.areaManager.GetLabeled(label) == null)
            {
                // The area appears on every peer when the command runs; SelectedArea picks it up from there.
                SyncedCreateArea(map, label);
                Find.DesignatorManager.Select(__instance);
                return false;
            }

            // The area exists: the original selects it by label and selects the designator.
            return true;
        }

        private static void PostSelectedArea(Designator __instance, ref Area __result)
        {
            if (__result != null || !MP.IsInMultiplayer)
                return;

            var map = Find.CurrentMap;
            var area = map?.areaManager.GetLabeled(designatorAreaLabel(__instance));
            if (area != null)
                __result = designatorSelectedArea(__instance) = area;
        }

        private static void SyncedCreateArea(Map map, string label)
        {
            if (map == null || label.NullOrEmpty() || map.areaManager.GetLabeled(label) != null)
                return;

            map.areaManager.areas.Add((Area)areaCtor.Invoke([map.areaManager, label]));
        }

        private static void SyncGiddyUpDesignator(SyncWorker sync, ref Designator designator)
        {
            // The label comes from the subclass constructor; only the resolved area travels.
            if (sync.isWriting)
                sync.Write(designatorSelectedArea(designator));
            else
                designatorSelectedArea(designator) = sync.Read<Area>();
        }

        private static AccessTools.FieldRef<object, List<Pawn>> monitoredPawnsField;
        private static AccessTools.FieldRef<object, bool> wakeUpField;

        private static bool PreMountPawn(object __instance, Pawn pawn)
        {
            if (!MP.IsInMultiplayer || MP.InInterface)
                return true;

            monitoredPawnsField(__instance).Add(pawn);
            wakeUpField(__instance) = true;
            return false;
        }

        private static int drawPosReplaced;

        private static Vector3 CellPos(Thing thing) => thing.Position.ToVector3Shifted();

        private static IEnumerable<CodeInstruction> ReplaceDrawPos(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            var cellPos = AccessTools.DeclaredMethod(typeof(GiddyUp2MemeGoddessFork), nameof(CellPos));

            foreach (var ci in instr)
            {
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) &&
                    ci.operand is MethodInfo { Name: "get_DrawPos" } method &&
                    typeof(Thing).IsAssignableFrom(method.DeclaringType))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = cellPos;
                    drawPosReplaced++;
                }

                yield return ci;
            }
        }
    }
}
