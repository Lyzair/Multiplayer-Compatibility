using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Alpha Memes by Sarg Bjornson, Helixien, Cassie, Luizi</summary>
    /// <see href="https://github.com/juanosarg/AlphaMemes"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2661356814"/>
    [MpCompatFor("Sarg.AlphaMemes")]
    internal class AlphaMemes
    {
        #region Fields

        private static Type thoughtCatharsisType;

        // Begin ritual dialog stuff selector
        // Last processed precept
        private static Precept_Ritual lastPrecept;

        // The type of the behavior worker
        private static Type funeralFrameworkBehaviorWorkerType;

        // Funeral's RitualBehaviorWorker field access
        private static AccessTools.FieldRef<RitualBehaviorWorker, ThingDef> funeralFrameworkBehaviorWorkerStuffToUseField;
        private static AccessTools.FieldRef<RitualBehaviorWorker, int> funeralFrameworkBehaviorWorkerStuffCountField;

        #endregion

        #region Main patch

        public AlphaMemes(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(LatePatch);
            MpCompatPatchLoader.LoadPatch(this);

            #region Gizmos

            {
                // For both of the methods, the corpse argument
                // is inaccessible. Transform the argument and
                // sync the corpse differently properly.
                var type = AccessTools.TypeByName("AlphaMemes.Comp_CorpseContainer");
                var corpseContainterCompCorpseField = AccessTools.FieldRefAccess<Corpse>(type, "innerCorpse");
                MP.RegisterSyncMethod(AccessTools.DeclaredMethod(type, "RemoveCorpse"))
                    .CancelIfAnyArgNull()
                    .TransformArgument(0, Serializer.New(
                        (Corpse _, object instance, object[] _) => (ThingComp)instance,
                        comp => corpseContainterCompCorpseField(comp)));

                type = AccessTools.TypeByName("AlphaMemes.Comp_CorpseContainerMulti");
                var multiCorpseContainerCompCorpseListField = AccessTools.FieldRefAccess<List<Corpse>>(type, "innerCorpses");
                MP.RegisterSyncMethod(AccessTools.DeclaredMethod(type, "RemoveCorpse"))
                    .CancelIfAnyArgNull()
                    .TransformArgument(0, Serializer.New(
                        (Corpse corpse, object instance, object[] _) => (comp: (ThingComp)instance, id: corpse.thingIDNumber),
                        data => multiCorpseContainerCompCorpseListField(data.comp).Find(c => c.thingIDNumber == data.id)));
            }

            #endregion

            #region Unsafe thoughts

            {
                // Hediffs added in MoodOffset, can be called during alert updates (not synced).
                thoughtCatharsisType = AccessTools.TypeByName("AlphaMemes.Thought_Catharsis");
                if (thoughtCatharsisType != null)
                    PatchingUtilities.PatchTryGainMemory(TryGainThoughtCatharsis);
                else
                    Log.Error("Trying to patch `AlphaMemes.Thought_Catharsis`, but the type is null. Did it get moved, renamed, or removed?");
            }

            #endregion

            #region Funeral ritual dialog

            {
                funeralFrameworkBehaviorWorkerType = AccessTools.TypeByName("AlphaMemes.RitualBehaviorWorker_FuneralFramework");

                var type = AccessTools.TypeByName("AlphaMemes.RitualBehaviorWorker_FuneralFramework");
                funeralFrameworkBehaviorWorkerStuffToUseField = AccessTools.FieldRefAccess<ThingDef>(type, "stuffToUse");
                funeralFrameworkBehaviorWorkerStuffCountField = AccessTools.FieldRefAccess<int>(type, "stuffCount");
            }

            #endregion

            #region Tantrum ritual wealth baseline (ISSUES #382)

            {
                // RitualOutcomeComp_Tantrum.GetQualityFactor stores the map's building wealth in the saved
                // RitualOutcomeComp_TantrumData.colonyWealthBefore. Only Dialog_BeginRitual's quality prediction calls it
                // (interface, frame time, only on peers drawing the dialog), while the outcome worker reads the value in
                // simulation. In MP the interface write is undone, and the baseline is taken when the ritual starts
                // (RitualBehaviorWorker.TryExecuteOn, run by the synced start on every peer).
                var compType = AccessTools.TypeByName("AlphaMemes.RitualOutcomeComp_Tantrum");
                tantrumDataType = AccessTools.TypeByName("AlphaMemes.RitualOutcomeComp_TantrumData");
                var getQuality = AccessTools.DeclaredMethod(compType, "GetQualityFactor");
                var execute = AccessTools.DeclaredMethod(typeof(RitualBehaviorWorker), nameof(RitualBehaviorWorker.TryExecuteOn));
                if (getQuality == null || tantrumDataType == null || execute == null)
                    Log.Warning("MPCompat :: AlphaMemes - could not find RitualOutcomeComp_Tantrum.GetQualityFactor/RitualOutcomeComp_TantrumData, tantrum wealth baseline stays per peer");
                else
                {
                    tantrumWealthBeforeField = AccessTools.FieldRefAccess<float>(tantrumDataType, "colonyWealthBefore");
                    MpCompat.harmony.Patch(getQuality,
                        prefix: new HarmonyMethod(typeof(AlphaMemes), nameof(PreTantrumQualityFactor)),
                        postfix: new HarmonyMethod(typeof(AlphaMemes), nameof(PostTantrumQualityFactor)));
                    MpCompat.harmony.Patch(execute, postfix: new HarmonyMethod(typeof(AlphaMemes), nameof(PostRitualExecuteTantrumBaseline)));
                }
            }

            #endregion

            #region Banquet table name and scrapper target filter

            {
                // Building_BanquetTable.Label rolls the table's name (GrammarResolver, saved labelText) on its first
                // read. That read is the inspect pane/map label on whichever peer looks first (interface rng, so a
                // different name per peer), or a simulation read on a peer that has not drawn it yet - and there
                // Multiplayer's GrammarResolver seeding advances the shared rng once, which the peers that already
                // named the table skip. Generate the name on its own rng state seeded from the thing id: the same name
                // on every peer, no shared rng draw.
                var tableType = AccessTools.TypeByName("AlphaMemes.Building_BanquetTable");
                var getLabel = tableType == null ? null : AccessTools.DeclaredPropertyGetter(tableType, "Label");
                if (getLabel == null)
                    Log.Warning("MPCompat :: AlphaMemes - could not find Building_BanquetTable.Label, the banquet table name stays per peer");
                else
                {
                    banquetLabelTextField = AccessTools.FieldRefAccess<string>(tableType, "labelText");
                    MpCompat.harmony.Patch(getLabel,
                        prefix: new HarmonyMethod(typeof(AlphaMemes), nameof(PreBanquetTableLabel)),
                        finalizer: new HarmonyMethod(typeof(AlphaMemes), nameof(FinalizeBanquetTableLabel)));
                }

                // RitualBehaviorWorker_Scrapper.TryExecuteOn (synced ritual start, every peer) reads the target
                // worker's unsaved RitualObligationTargetWorker_HighTechThing.filter, which only CanUseTargetInternal
                // fills - from the ritual gizmo / target check of the peer that selected the item. A peer that never ran
                // that check (the host when the client starts the scrapping ritual, anyone after a load) throws a
                // NullReferenceException there and does not start the ritual. Fill it the same way before the start.
                var scrapperType = AccessTools.TypeByName("AlphaMemes.RitualBehaviorWorker_Scrapper");
                highTechThingType = AccessTools.TypeByName("AlphaMemes.RitualObligationTargetWorker_HighTechThing");
                var extensionType = AccessTools.TypeByName("AlphaMemes.ObligationTargetExtension");
                var scrapperExecute = scrapperType == null ? null : AccessTools.DeclaredMethod(scrapperType, nameof(RitualBehaviorWorker.TryExecuteOn));
                if (scrapperExecute == null || highTechThingType == null || extensionType == null)
                    Log.Warning("MPCompat :: AlphaMemes - could not find RitualBehaviorWorker_Scrapper.TryExecuteOn/RitualObligationTargetWorker_HighTechThing/ObligationTargetExtension, scrapping ritual start may fail on peers");
                else
                {
                    highTechFilterField = AccessTools.FieldRefAccess<RitualTargetFilter>(highTechThingType, "filter");
                    highTechFilterDefField = AccessTools.FieldRefAccess<RitualTargetFilterDef>(highTechThingType, "filterDef");
                    obligationExtensionTargetFilterField = AccessTools.FieldRefAccess<RitualTargetFilterDef>(extensionType, "targetFilter");
                    getModExtensionMethod = AccessTools.DeclaredMethod(typeof(Def), nameof(Def.GetModExtension)).MakeGenericMethod(extensionType);
                    MpCompat.harmony.Patch(scrapperExecute, prefix: new HarmonyMethod(typeof(AlphaMemes), nameof(PreScrapperExecute)));
                }
            }

            #endregion
        }

        #region Banquet table name and scrapper target filter

        private static AccessTools.FieldRef<object, string> banquetLabelTextField;

        private static void PreBanquetTableLabel(Thing __instance, out bool __state)
        {
            __state = banquetLabelTextField(__instance).NullOrEmpty();
            if (__state)
                Rand.PushState(Gen.HashCombineInt(__instance.thingIDNumber, 1271863409));
        }

        private static Exception FinalizeBanquetTableLabel(Exception __exception, bool __state)
        {
            if (__state)
                Rand.PopState();
            return __exception;
        }

        private static Type highTechThingType;
        private static AccessTools.FieldRef<object, RitualTargetFilter> highTechFilterField;
        private static AccessTools.FieldRef<object, RitualTargetFilterDef> highTechFilterDefField;
        private static AccessTools.FieldRef<object, RitualTargetFilterDef> obligationExtensionTargetFilterField;
        private static MethodInfo getModExtensionMethod;

        private static void PreScrapperExecute(Precept_Ritual ritual)
        {
            var worker = ritual?.obligationTargetFilter;
            if (worker == null || !highTechThingType.IsInstanceOfType(worker) || highTechFilterField(worker) != null)
                return;
            var extension = getModExtensionMethod.Invoke(worker.def, null);
            var filterDef = extension == null ? null : obligationExtensionTargetFilterField(extension);
            if (filterDef == null)
                return;
            highTechFilterDefField(worker) = filterDef;
            highTechFilterField(worker) = filterDef.GetInstance();
        }

        #endregion

        #region Tantrum ritual wealth baseline

        private static Type tantrumDataType;
        private static AccessTools.FieldRef<object, float> tantrumWealthBeforeField;

        private static void PreTantrumQualityFactor(RitualOutcomeComp_Data data, out float __state)
            => __state = data != null && tantrumDataType.IsInstanceOfType(data) ? tantrumWealthBeforeField(data) : 0f;

        private static void PostTantrumQualityFactor(RitualOutcomeComp_Data data, float __state)
        {
            if (MP.IsInMultiplayer && MP.InInterface && data != null && tantrumDataType.IsInstanceOfType(data))
                tantrumWealthBeforeField(data) = __state;
        }

        private static void PostRitualExecuteTantrumBaseline(TargetInfo target, Precept_Ritual ritual)
        {
            if (!MP.IsInMultiplayer || target.Map == null)
                return;
            var datas = ritual?.outcomeEffect?.compDatas;
            if (datas == null)
                return;
            foreach (var data in datas)
            {
                if (data != null && tantrumDataType.IsInstanceOfType(data))
                    tantrumWealthBeforeField(data) = target.Map.wealthWatcher.WealthBuildings;
            }
        }

        #endregion

        private static void LatePatch()
        {
            #region Gizmos

            {
                MpCompat.RegisterLambdaMethod("AlphaMemes.Pawn_Detonator", nameof(Pawn.GetGizmos), 0);
            }

            #endregion

            #region Prefab delivery

            {
                // WorldComponent_Prefabs.WorldComponentTick delivers a prefab once a year (Alpha Prefabs
                // and the AM_PrefabAcquisition_Easy precept) from an immediately invoked lambda. That
                // lambda drops it on Find.CurrentMap (when it is a player home) next to
                // Find.CameraDriver.MapPosition - both local view state, read from a world tick, so
                // each client picks its own map and drop cell. With no map open (world view) it NREs.
                // Use the first player home map and its center instead, and skip without one.
                var type = AccessTools.TypeByName("AlphaMemes.WorldComponent_Prefabs");
                var method = type == null ? null : MpMethodUtil.GetLambda(type, "WorldComponentTick", lambdaOrdinal: 0);
                if (method == null)
                    Log.Warning("MPCompat :: AlphaMemes - could not find the WorldComponent_Prefabs.WorldComponentTick lambda, prefab delivery will desync");
                else
                    MpCompat.harmony.Patch(method,
                        prefix: new HarmonyMethod(typeof(AlphaMemes), nameof(PrePrefabDelivery)),
                        transpiler: new HarmonyMethod(typeof(AlphaMemes), nameof(ReplacePrefabDeliveryViewState)));
            }

            #endregion
        }

        #endregion

        #region Prefab delivery

        private static bool PrePrefabDelivery() => Find.AnyPlayerHomeMap != null;

        private static IEnumerable<CodeInstruction> ReplacePrefabDeliveryViewState(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            var currentMap = AccessTools.DeclaredPropertyGetter(typeof(Find), nameof(Find.CurrentMap));
            var anyPlayerHomeMap = AccessTools.DeclaredPropertyGetter(typeof(Find), nameof(Find.AnyPlayerHomeMap));
            var cameraMapPosition = AccessTools.DeclaredPropertyGetter(typeof(CameraDriver), nameof(CameraDriver.MapPosition));
            var deliveryRoot = AccessTools.DeclaredMethod(typeof(AlphaMemes), nameof(PrefabDeliveryRoot));
            var replacedMap = 0;
            var replacedPosition = 0;

            foreach (var ci in instr)
            {
                if (ci.Calls(currentMap))
                {
                    ci.operand = anyPlayerHomeMap;
                    replacedMap++;
                }
                else if (ci.Calls(cameraMapPosition))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = deliveryRoot;
                    replacedPosition++;
                }

                yield return ci;
            }

            if (replacedMap != 1 || replacedPosition != 1)
                Log.Warning($"MPCompat :: AlphaMemes - expected 1 Find.CurrentMap and 1 CameraDriver.MapPosition in {original.FullDescription()}, replaced {replacedMap} and {replacedPosition}");
        }

        // Replaces CameraDriver.MapPosition, so it takes the CameraDriver off the stack. The map the
        // lambda drops on is Find.AnyPlayerHomeMap after the transpiler, which is always a player home.
        private static IntVec3 PrefabDeliveryRoot(CameraDriver _) => Find.AnyPlayerHomeMap.Center;

        #endregion

        #region Gain thought patch

        private static bool TryGainThoughtCatharsis(Thought_Memory thought)
        {
            if (!thoughtCatharsisType.IsInstanceOfType(thought))
                return false;

            // Call MoodOffset to cause the method to add hediffs, etc.
            thought.MoodOffset();
            return true;
        }

        #endregion

        #region Funeral ritual dialog

        [MpCompatSyncMethod]
        private static void SyncPreceptChanges(Precept_Ritual precept, ThingDef stuff, int count)
        {
            funeralFrameworkBehaviorWorkerStuffToUseField(precept.behavior) = stuff;
            funeralFrameworkBehaviorWorkerStuffCountField(precept.behavior) = count;
        }

        [MpCompatPrefix("AlphaMemes.Dialog_BeginRitual_DoWindowContents_Patch", "Postfix")]
        private static void PreFuneralRitualDialog(Precept_Ritual __2, ref (ThingDef stuff, int count)? __state)
        {
            // If not in MP or Ideology is disabled (classic mode),
            // clear last precept and return;
            if (!MP.IsInMultiplayer || Find.IdeoManager.classicMode)
            {
                lastPrecept = null;
                return;
            }

            // If the precept (or its behavior) are null or the
            // precept is not a subtype of funeral behavior worker,
            // clear last precept and return;
            if (__2?.behavior == null || !funeralFrameworkBehaviorWorkerType.IsInstanceOfType(__2.behavior))
            {
                lastPrecept = null;
                return;
            }

            lastPrecept = __2;

            // This postfix can modify those values to set them up,
            // so we need to watch it was well. It'll most likely
            // happen (at most) once per funeral ritual per game.
            __state =
            (
                funeralFrameworkBehaviorWorkerStuffToUseField(lastPrecept.behavior),
                funeralFrameworkBehaviorWorkerStuffCountField(lastPrecept.behavior)
            );
        }

        [MpCompatPrefix("AlphaMemes.Dialog_BeginRitual_DoWindowContents_Patch", "Postfix", 3)]
        private static void PreStuffCountChanged(ref (ThingDef stuff, int count)? __state)
        {
            if (lastPrecept == null)
                return;

            __state =
            (
                funeralFrameworkBehaviorWorkerStuffToUseField(lastPrecept.behavior),
                funeralFrameworkBehaviorWorkerStuffCountField(lastPrecept.behavior)
            );
        }

        [MpCompatFinalizer("AlphaMemes.Dialog_BeginRitual_DoWindowContents_Patch", "Postfix")]
        [MpCompatFinalizer("AlphaMemes.Dialog_BeginRitual_DoWindowContents_Patch", "Postfix", 3)]
        private static void PostStuffCountChanged((ThingDef stuff, int count)? __state)
        {
            // Last precept shouldn't be null here.
            if (__state == null || lastPrecept == null)
                return;

            // Sadly, we cannot use sync fields (with instance paths) here
            // due to one of the fields being in a subtype of
            // RitualBehaviorWorker, rather than the type itself.
            var (oldStuff, oldCount) = __state.Value;
            var stuff = funeralFrameworkBehaviorWorkerStuffToUseField(lastPrecept.behavior);
            var count = funeralFrameworkBehaviorWorkerStuffCountField(lastPrecept.behavior);

            if (stuff != oldStuff || count != oldCount)
                SyncPreceptChanges(lastPrecept, stuff, count);
        }

        [MpCompatPrefix("AlphaMemes.RitualBehaviorWorker_FuneralFramework", nameof(RitualBehaviorWorker.CanStartRitualNow))]
        private static void PreCanStartFuneral(TargetInfo target, ref int ___checkTick, ref bool __state)
        {
            if (!MP.IsInMultiplayer)
                return;

            // The code every 300 ticks will cache the result
            // the ritual is (not) possible to start. Since
            // the code is mostly called from the UI and only
            // occasionally from simulation (primarily executing
            // synced commands), make sure that the code will
            // always run during simulation to prevent desyncs.

            if (!MP.InInterface)
                ___checkTick = -1;

            // Seed the RNG using current tick and TargetInfo's
            // hash code, which will either use Thing's ID or
            // the map's hash code together with IntVec3's
            // x, y, and z coordinates.
            __state = true;
            Rand.PushState(Gen.HashCombineInt(Find.TickManager.TicksGame, target.GetHashCode()));
        }

        [MpCompatFinalizer("AlphaMemes.RitualBehaviorWorker_FuneralFramework", nameof(RitualBehaviorWorker.CanStartRitualNow))]
        private static void PostCanStartFuneral(bool __state)
        {
            if (__state)
                Rand.PopState();
        }

        #endregion
    }
}