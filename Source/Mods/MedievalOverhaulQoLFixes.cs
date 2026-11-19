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
    /// <summary>Medieval Overhaul: QoL &amp; Fixes by eeg</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3796380591"/>
    // - Loading cart "next look" gizmo (Building_LoadingCart.GetGizmos lambda 3) rotates the
    //   building and resets its graphic: synced. The dev "beacon check" lambda only logs.
    // - Processor limits (CompProcessorLimits.productLimit/inputMinimum) are written every frame by
    //   Dialog_ProcessorLimits and read by the FillProcessor work giver patches (ProcessorLimitCheck),
    //   so they gate jobs: synced fields, watched around DoWindowContents.
    // - Paste settings (ThingWithComps_GetGizmos_Patch.PasteToSelection) writes the local static
    //   clipboard onto every selected processor/fuel thing: enabled processes and ingredients, fuel
    //   filter, target fuel level, limits. Replaced in the interface by a synced call carrying the
    //   selected things and the clipboard; every peer pastes with that clipboard and restores its own.
    //   Copy only fills the local clipboard.
    // Mod settings (spear reach, indoor/warmth drying, tanning liquor, cart beacon) change the
    // simulation and must match between players, like every other mod's settings.
    [MpCompatFor("eeg.medievaloverhaul.qolfixes")]
    public class MedievalOverhaulQoLFixes
    {
        private static ISyncField productLimitSyncField;
        private static ISyncField inputMinimumSyncField;
        private static FieldInfo dialogCompField;

        private static Type processDefType;
        private static FieldInfo filledField;
        private static FieldInfo processesField;
        private static FieldInfo fuelsField;
        private static FieldInfo targetFuelField;
        private static FieldInfo productLimitField;
        private static FieldInfo inputMinimumField;
        private static FastInvokeHandler pasteInto;

        public MedievalOverhaulQoLFixes(ModContentPack mod)
        {
            PatchSchematicCache();

            MpCompat.RegisterLambdaMethod("MedievalOverhaulFixes.Building_LoadingCart", nameof(Thing.GetGizmos), 3);

            var limitsType = AccessTools.TypeByName("MedievalOverhaulFixes.CompProcessorLimits");
            var dialogType = AccessTools.TypeByName("MedievalOverhaulFixes.Dialog_ProcessorLimits");
            var patchType = AccessTools.TypeByName("MedievalOverhaulFixes.ThingWithComps_GetGizmos_Patch");
            processDefType = AccessTools.TypeByName("ProcessorFramework.ProcessDef");
            if (limitsType == null || dialogType == null || patchType == null || processDefType == null)
            {
                Log.Error("MPCompat :: Medieval Overhaul QoL & Fixes - could not find type, processor limits and paste settings will not be synced.");
                return;
            }

            productLimitSyncField = MP.RegisterSyncField(limitsType, "productLimit");
            inputMinimumSyncField = MP.RegisterSyncField(limitsType, "inputMinimum");
            dialogCompField = AccessTools.DeclaredField(dialogType, "comp");
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(dialogType, nameof(Window.DoWindowContents)),
                prefix: new HarmonyMethod(typeof(MedievalOverhaulQoLFixes), nameof(PreLimitsWindow)),
                finalizer: new HarmonyMethod(typeof(MedievalOverhaulQoLFixes), nameof(PostLimitsWindow)));

            filledField = AccessTools.DeclaredField(patchType, "filled");
            processesField = AccessTools.DeclaredField(patchType, "processes");
            fuelsField = AccessTools.DeclaredField(patchType, "fuels");
            targetFuelField = AccessTools.DeclaredField(patchType, "targetFuel");
            productLimitField = AccessTools.DeclaredField(patchType, "productLimit");
            inputMinimumField = AccessTools.DeclaredField(patchType, "inputMinimum");
            pasteInto = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(patchType, "PasteInto"));
            MP.RegisterSyncMethod(typeof(MedievalOverhaulQoLFixes), nameof(SyncedPaste));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(patchType, "PasteToSelection"),
                prefix: new HarmonyMethod(typeof(MedievalOverhaulQoLFixes), nameof(PrePasteToSelection)));
        }

        private static void PreLimitsWindow(Window __instance)
        {
            if (!MP.IsInMultiplayer)
                return;
            MP.WatchBegin();
            var comp = dialogCompField.GetValue(__instance);
            if (comp == null)
                return;
            productLimitSyncField.Watch(comp);
            inputMinimumSyncField.Watch(comp);
        }

        // SchematicResearch.BenchHas / ColonyHas (whether a research bench's room holds the project's schematic book)
        // keep their answer for 250 ticks in static dictionaries stamped with TicksGame. Research's CanStartNow asks
        // them from the interface too (research tab, alerts' AnyProjectIsAvailable), so the viewing peer stored an
        // answer from an earlier tick that its own simulation then reused for up to 250 ticks, while the others
        // computed theirs at the simulation read - a different answer once a schematic book was shelved or taken in
        // between (sync-lint proof ui-state). In the interface both are answered without touching the caches.
        private static void PatchSchematicCache()
        {
            var benchHas = AccessTools.DeclaredMethod("MedievalOverhaulFixes.SchematicResearch:BenchHas", [typeof(Building_ResearchBench), typeof(ThingDef)]);
            var colonyHas = AccessTools.DeclaredMethod("MedievalOverhaulFixes.SchematicResearch:ColonyHas", [typeof(ResearchProjectDef), typeof(ThingDef)]);
            if (benchHas == null || colonyHas == null)
            {
                Log.Warning("MPCompat :: Medieval Overhaul QoL & Fixes - could not find SchematicResearch.BenchHas/ColonyHas, interface schematic checks keep filling the cache");
                return;
            }

            MpCompat.harmony.Patch(benchHas, prefix: new HarmonyMethod(typeof(MedievalOverhaulQoLFixes), nameof(PreBenchHas)));
            MpCompat.harmony.Patch(colonyHas, prefix: new HarmonyMethod(typeof(MedievalOverhaulQoLFixes), nameof(PreColonyHas)));
        }

        private static bool PreBenchHas(Building_ResearchBench __0, ThingDef __1, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            __result = BenchHoldsSchematic(__0, __1);
            return false;
        }

        private static bool PreColonyHas(ThingDef __1, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            __result = false;
            if (Current.Game == null || __1 == null)
                return false;
            foreach (var map in Find.Maps)
            {
                foreach (var building in map.listerBuildings.allBuildingsColonist)
                {
                    if (building is Building_ResearchBench bench && BenchHoldsSchematic(bench, __1))
                    {
                        __result = true;
                        return false;
                    }
                }
            }

            return false;
        }

        // SchematicResearch.BenchHas without its cache: a bookcase in the bench's room holds the schematic.
        private static bool BenchHoldsSchematic(Building_ResearchBench bench, ThingDef schematic)
        {
            if (bench == null || schematic == null || !bench.Spawned)
                return false;
            var room = bench.GetRoom(RegionType.Set_All);
            if (room == null)
                return false;
            foreach (var thing in room.ContainedAndAdjacentThings)
            {
                if (thing is not Building_Bookcase bookcase || bookcase.GetRoom(RegionType.Set_All) != room)
                    continue;
                foreach (var book in bookcase.HeldBooks)
                {
                    if (book.def == schematic)
                        return true;
                }
            }

            return false;
        }

        private static void PostLimitsWindow()
        {
            if (MP.IsInMultiplayer)
                MP.WatchEnd();
        }

        private static bool PrePasteToSelection()
        {
            if (!MP.InInterface)
                return true;
            if (!(bool)filledField.GetValue(null))
                return false;

            var targets = Find.Selector.SelectedObjectsListForReading
                .OfType<ThingWithComps>()
                .Where(t => t.Faction == Faction.OfPlayer)
                .Cast<Thing>()
                .ToList();
            if (targets.Count == 0)
                return false;

            // Flatten Dictionary<ProcessDef, List<ThingDef>> in its local iteration order; the
            // receiving side rebuilds it in the same insertion order.
            var processNames = new List<string>();
            var ingredientCounts = new List<int>();
            var ingredients = new List<ThingDef>();
            var processes = processesField.GetValue(null) as IDictionary;
            if (processes != null)
            {
                foreach (DictionaryEntry entry in processes)
                {
                    var list = (entry.Value as IEnumerable<ThingDef>)?.ToList() ?? new List<ThingDef>();
                    processNames.Add(((Def)entry.Key).defName);
                    ingredientCounts.Add(list.Count);
                    ingredients.AddRange(list);
                }
            }

            var fuels = fuelsField.GetValue(null) as List<ThingDef>;
            SyncedPaste(targets,
                (processes != null ? HasProcesses : 0) | (fuels != null ? HasFuels : 0),
                processNames, ingredientCounts, ingredients,
                fuels ?? new List<ThingDef>(),
                (float)targetFuelField.GetValue(null),
                (int)productLimitField.GetValue(null),
                (int)inputMinimumField.GetValue(null));
            return false;
        }

        private const int HasProcesses = 1;
        private const int HasFuels = 2;

        // At most 9 parameters: MP builds a Harmony MethodInvoker for every sync method, and its
        // EmitFastInt path for an argument index above 8 (ldc.i4.s) threw a NullReferenceException
        // in ILGenerator.make_room on this Mono (2026-11-03 load, the whole class failed to
        // register). The two "clipboard has X" flags therefore travel as one bit field.
        private static void SyncedPaste(List<Thing> targets, int clipboardFlags,
            List<string> processNames, List<int> ingredientCounts, List<ThingDef> ingredients,
            List<ThingDef> fuels,
            float targetFuel, int productLimit, int inputMinimum)
        {
            var hasProcesses = (clipboardFlags & HasProcesses) != 0;
            var hasFuels = (clipboardFlags & HasFuels) != 0;
            if (targets == null)
                return;

            IDictionary processes = null;
            if (hasProcesses)
            {
                processes = (IDictionary)Activator.CreateInstance(processesField.FieldType);
                var offset = 0;
                for (var i = 0; i < processNames.Count; i++)
                {
                    var count = ingredientCounts[i];
                    var list = ingredients.Skip(offset).Take(count).Where(d => d != null).ToList();
                    offset += count;
                    var processDef = GenDefDatabase.GetDefSilentFail(processDefType, processNames[i], false);
                    if (processDef != null)
                        processes[processDef] = list;
                }
            }

            // Swap the synced clipboard in, paste, then give every peer its own clipboard back.
            var oldProcesses = processesField.GetValue(null);
            var oldFuels = fuelsField.GetValue(null);
            var oldTargetFuel = targetFuelField.GetValue(null);
            var oldProductLimit = productLimitField.GetValue(null);
            var oldInputMinimum = inputMinimumField.GetValue(null);
            try
            {
                processesField.SetValue(null, processes);
                fuelsField.SetValue(null, hasFuels ? fuels.Where(d => d != null).ToList() : null);
                targetFuelField.SetValue(null, targetFuel);
                productLimitField.SetValue(null, productLimit);
                inputMinimumField.SetValue(null, inputMinimum);

                foreach (var target in targets)
                {
                    if (target is ThingWithComps thing && !thing.Destroyed && thing.Faction == Faction.OfPlayer)
                        pasteInto(null, thing);
                }
            }
            finally
            {
                processesField.SetValue(null, oldProcesses);
                fuelsField.SetValue(null, oldFuels);
                targetFuelField.SetValue(null, oldTargetFuel);
                productLimitField.SetValue(null, oldProductLimit);
                inputMinimumField.SetValue(null, oldInputMinimum);
            }
        }
    }
}
