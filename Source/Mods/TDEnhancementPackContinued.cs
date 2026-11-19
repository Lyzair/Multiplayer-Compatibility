using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using Verse;
using RimWorld;
using Multiplayer.API;


namespace Multiplayer.Compat
{
    /// <summary>TD Enhancement Pack - Continued</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3525414162/"/>
    /// <see href="https://github.com/MemeGoddess/RimWorld-EnhancementPack"/>
    [MpCompatFor("memegoddess.tdpack")]
    class TD_Enhancement_Pack
    {
        public TD_Enhancement_Pack(ModContentPack mod)
        {
            /// Attempt to sync "Allow Harvest" Gizmo
            /// really just copied from other patches until it works X.x
            Type allowHarvest = AccessTools.TypeByName("TD_Enhancement_Pack.Zone_Growing_Extensions");
            MP.RegisterSyncMethod(allowHarvest, "ToggleHarvest");
            /// Add Building Gizmo sync
            Type allowHarvestBuilding = AccessTools.TypeByName("TD_Enhancement_Pack.Building_PlantGrower_Extensions");
            MP.RegisterSyncMethod(allowHarvestBuilding, "ToggleHarvest");
            /// Pawn "Stop" gizmo, <Postfix>b__4_0 in the 1.7 build (stops every selected pawn).
            /// Must be a SyncDelegate, not a SyncMethod: the action lambda captures nothing,
            /// so Roslyn puts it on the shared <>c class as an instance method. RegisterSyncMethod
            /// then serializes the <>c singleton as the call target and no SyncWorker exists for
            /// it - every click throws "No writer for type TD_Enhancement_Pack.StopGizmo+<>c".
            /// A SyncDelegate serializes only the captured fields (it captures none); the
            /// selection is its input and travels via SyncContext.MapSelected.
            /// Found by shape (the Postfix lambda calling Pawn_JobTracker.StopAll), not by ordinal: the
            /// generic RegisterLambdaDelegate warns on every <>c lambda, and this one is non-capturing on purpose.
            var stopGizmo = AccessTools.TypeByName("TD_Enhancement_Pack.StopGizmo");
            var stopAll = AccessTools.DeclaredMethod(typeof(Verse.AI.Pawn_JobTracker), nameof(Verse.AI.Pawn_JobTracker.StopAll));
            var stopAction = stopGizmo?.GetNestedTypes(AccessTools.all)
                .SelectMany(t => t.GetMethods(AccessTools.allDeclared))
                .FirstOrDefault(m => m.Name.StartsWith("<Postfix>") && m.GetMethodBody() != null &&
                                     PatchProcessor.ReadMethodBody(m).Any(op => op.Value is MethodInfo called && called == stopAll));
            if (stopAction == null)
                Log.Warning("MPCompat :: TD Enhancement Pack - could not find the Stop gizmo action (StopGizmo.Postfix lambda calling StopAll), the Stop gizmo stays unsynced");
            else
                MP.RegisterSyncDelegate(stopGizmo, stopAction.DeclaringType.Name, stopAction.Name).SetContext(SyncContext.MapSelected);
            /// Storage "Urgent refill" toggle
            MP.RegisterSyncMethod(AccessTools.TypeByName("TD_Enhancement_Pack.RefillZoneExtensions"), "MarkForRefill");

            PatchManageAreas();
        }

        // Manage Areas rows (sync-lint ui-write, ISSUES #342). AreaRowPatch.DoOrderButton, drawn into every allowed
        // area's row of Dialog_ManageAreas, changed saved map state on the clicking peer only:
        // - reorder up/down: MapComponent_AreaOrder.Swap (saved areaIndex) and AreaManager.SortAreas (the saved
        //   order of AllAreas) - Swap is synced (map component target, areas as arguments);
        // - the animal/mech/colonist checkboxes add the area to or remove it from the component's saved
        //   notForAnimals/notForMechs/notForColonists sets - the set edits go out as one synced setter;
        // - "clear entire area" clears the area's grid directly and then calls the synced Area.Invert twice, so
        //   the clicker ended up cleared and everyone else with the old area - the clear is synced instead (the
        //   two Invert calls each send the same idempotent clear).
        // CopyPasteAreaRow's paste (button and its float menu) writes area cells through the indexer: PasteArea is
        // synced.
        private static Type areaOrderType;
        private static FieldInfo[] areaFlagSets;
        private static AccessTools.FieldRef<Area, BoolGrid> areaInnerGrid;

        private static void PatchManageAreas()
        {
            areaOrderType = AccessTools.TypeByName("TD_Enhancement_Pack.MapComponent_AreaOrder");
            var rowPatch = AccessTools.TypeByName("TD_Enhancement_Pack.AreaRowPatch");
            var doOrderButton = rowPatch == null ? null : AccessTools.DeclaredMethod(rowPatch, "DoOrderButton");
            var swap = areaOrderType == null ? null : AccessTools.DeclaredMethod(areaOrderType, "Swap");
            if (doOrderButton == null || swap == null)
            {
                Log.Warning("MPCompat :: TD Enhancement Pack - could not find AreaRowPatch.DoOrderButton/MapComponent_AreaOrder.Swap, Manage Areas reorder and area-type toggles stay unsynced");
                return;
            }

            areaFlagSets = new[] { "notForAnimals", "notForMechs", "notForColonists" }
                .Select(name => AccessTools.DeclaredField(areaOrderType, name))
                .ToArray();
            if (areaFlagSets.Any(f => f == null))
            {
                Log.Warning("MPCompat :: TD Enhancement Pack - could not find MapComponent_AreaOrder notForAnimals/notForMechs/notForColonists, area-type toggles stay unsynced");
                areaFlagSets = null;
            }
            areaInnerGrid = AccessTools.FieldRefAccess<Area, BoolGrid>("innerGrid");

            MP.RegisterSyncMethod(swap);
            MP.RegisterSyncMethod(typeof(TD_Enhancement_Pack), nameof(SyncedSetAreaFlag));
            MP.RegisterSyncMethod(typeof(TD_Enhancement_Pack), nameof(SyncedClearArea));
            MpCompat.harmony.Patch(doOrderButton, transpiler: new HarmonyMethod(typeof(TD_Enhancement_Pack), nameof(ReplaceAreaRowWrites)));

            var pasteArea = AccessTools.DeclaredMethod(rowPatch, "PasteArea");
            if (pasteArea == null)
                Log.Warning("MPCompat :: TD Enhancement Pack - could not find AreaRowPatch.PasteArea, area paste stays unsynced");
            else
                MP.RegisterSyncMethod(pasteArea);
        }

        private static IEnumerable<CodeInstruction> ReplaceAreaRowWrites(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var setAdd = AccessTools.DeclaredMethod(typeof(HashSet<Area>), nameof(HashSet<Area>.Add));
            var setRemove = AccessTools.DeclaredMethod(typeof(HashSet<Area>), nameof(HashSet<Area>.Remove));
            var gridClear = AccessTools.DeclaredMethod(typeof(BoolGrid), nameof(BoolGrid.Clear));
            var invert = AccessTools.DeclaredMethod(typeof(Area), nameof(Area.Invert));
            var replacements = new Dictionary<MethodInfo, (MethodInfo to, int count)>
            {
                [setAdd] = (AccessTools.DeclaredMethod(typeof(TD_Enhancement_Pack), nameof(AreaSetAdd)), 0),
                [setRemove] = (AccessTools.DeclaredMethod(typeof(TD_Enhancement_Pack), nameof(AreaSetRemove)), 0),
                [gridClear] = (AccessTools.DeclaredMethod(typeof(TD_Enhancement_Pack), nameof(ClearGridOutsideMp)), 0),
                [invert] = (AccessTools.DeclaredMethod(typeof(TD_Enhancement_Pack), nameof(InvertOrSyncClear)), 0),
            };

            foreach (var ci in instr)
            {
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is MethodInfo m && replacements.TryGetValue(m, out var entry))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = entry.to;
                    replacements[m] = (entry.to, entry.count + 1);
                }

                yield return ci;
            }

            var expected = new Dictionary<MethodInfo, int> { [setAdd] = 3, [setRemove] = 3, [gridClear] = 1, [invert] = 2 };
            foreach (var pair in expected)
            {
                if (replacements[pair.Key].count != pair.Value)
                    Log.Warning($"MPCompat :: TD Enhancement Pack - expected {pair.Value} calls of {pair.Key.DeclaringType?.Name}.{pair.Key.Name} in {baseMethod.DeclaringType?.Name}:{baseMethod.Name}, replaced {replacements[pair.Key].count}");
            }
        }

        private static bool InMpInterface => MP.IsInMultiplayer && !MP.IsExecutingSyncCommand;

        private static bool AreaSetAdd(HashSet<Area> set, Area area)
        {
            if (!InMpInterface || !TrySyncAreaFlag(set, area, true))
                return set.Add(area);
            return true;
        }

        private static bool AreaSetRemove(HashSet<Area> set, Area area)
        {
            if (!InMpInterface || !TrySyncAreaFlag(set, area, false))
                return set.Remove(area);
            return true;
        }

        // A set that is not one of the component's three flag sets keeps the local edit (nothing to sync).
        private static bool TrySyncAreaFlag(HashSet<Area> set, Area area, bool add)
        {
            if (areaFlagSets == null || area?.Map == null)
                return false;

            var comp = area.Map.GetComponent(areaOrderType);
            if (comp == null)
                return false;

            for (var index = 0; index < areaFlagSets.Length; index++)
            {
                if (ReferenceEquals(areaFlagSets[index].GetValue(comp), set))
                {
                    SyncedSetAreaFlag(area, index, add);
                    return true;
                }
            }

            return false;
        }

        private static void SyncedSetAreaFlag(Area area, int setIndex, bool add)
        {
            if (area?.Map == null || areaFlagSets == null || setIndex < 0 || setIndex >= areaFlagSets.Length)
                return;

            var comp = area.Map.GetComponent(areaOrderType);
            if (comp == null || areaFlagSets[setIndex].GetValue(comp) is not HashSet<Area> set)
                return;

            if (add)
                set.Add(area);
            else
                set.Remove(area);
        }

        private static void ClearGridOutsideMp(BoolGrid grid)
        {
            if (!InMpInterface)
                grid.Clear();
        }

        private static void InvertOrSyncClear(Area area)
        {
            if (InMpInterface)
                SyncedClearArea(area);
            else
                area.Invert();
        }

        private static void SyncedClearArea(Area area)
        {
            if (area == null)
                return;

            areaInnerGrid(area).Clear();
            // Same as the mod: inverting twice is the way to mark the area's drawer and caches dirty.
            area.Invert();
            area.Invert();
        }
    }
}
