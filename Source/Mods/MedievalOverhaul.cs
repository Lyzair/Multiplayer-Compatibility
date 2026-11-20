using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Medieval Overhaul by SirLalaPyon</summary>
/// <remarks>
/// The mod re-implements several vanilla comps, gizmos and commands under its own type names
/// (CompRefuelableCustom/CompRefuelableStat for CompRefuelable, Command_SetTargetFuelLevelCustom
/// and Command_SetTargetNutritionLevel for Command_SetTargetFuelLevel, CompQuestFinder for
/// CompLongRangeMineralScanner). Multiplayer's own registrations are keyed on the vanilla types,
/// so none of them apply to the copies and every one of those interactions is unsynced.
/// The lambda ordinals below happen to line up with Multiplayer's vanilla ones because the copies
/// kept the original gizmo order.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3219596926"/>
[MpCompatFor("dankpyon.medieval.overhaul")]
public class MedievalOverhaul
{
    // ITab_Fuel / ITab_StewPot: private List<...> of the comps the tab is editing.
    private static FieldInfo iTabFuelCachedBuildingsField;
    private static FieldInfo iTabStewPotCachedBuildingsField;

    private static Type compRefuelableCustomType;
    private static Type compRefuelableStatType;

    // Command_SetTargetFuelLevelCustom / Command_SetTargetNutritionLevel: private List<comp> refuelables.
    private static FieldInfo fuelLevelCommandRefuelablesField;
    private static FieldInfo nutritionLevelCommandRefuelablesField;

    // Command_RetrieveSlop has no parameterless constructor (and its real one loads textures), so
    // the sync worker allocates it itself rather than letting Multiplayer construct it.
    private static Type retrieveSlopType;
    private static FieldInfo retrieveSlopParentBuildingField;
    private static FieldInfo retrieveSlopMealDefField;
    private static FieldInfo retrieveSlopDispenseSizeField;

    // Comp_RandomName.randomName: the lazily generated weapon name.
    private static AccessTools.FieldRef<object, string> randomNameField;

    private static void PreTransformLabel(ThingComp __instance, out bool __state)
    {
        __state = randomNameField(__instance).NullOrEmpty();
        if (__state)
            Rand.PushState(Gen.HashCombineInt(__instance.parent?.thingIDNumber ?? 0, 1834218531));
    }

    private static Exception FinalizeTransformLabel(Exception __exception, bool __state)
    {
        if (__state)
            Rand.PopState();
        return __exception;
    }

    private static readonly Dictionary<Type, MethodInfo> AllowedFuelFilterGetters = new();
    private static readonly Dictionary<Type, FieldInfo> PropsFuelFilterFields = new();

    public MedievalOverhaul(ModContentPack mod) => LongEventHandler.ExecuteWhenFinished(LatePatch);

    private static void LatePatch()
    {
        #region Random name generation

        // Comp_RandomName.TransformLabel lazily generates the thing's name the first time its label
        // is asked for - which is interface code - and does so with Verse.Rand: two RandomElement
        // calls plus GrammarResolver.Resolve (which Multiplayer seeds, but only after advancing the
        // rng by one). The generated name is then saved with the thing, so whichever client happens
        // to draw or inspect a named weapon first pulls from the shared rng at a moment the others
        // never reach. The generation therefore runs on its own rng state, seeded from the thing's
        // id: that keeps it out of the world's rng stream, and every client generates the same name
        // no matter whether its first label request came from a tick or from its own interface
        // (an unseeded push/pop kept the stream intact but let each client name the weapon
        // differently, and save the different name with it).
        var randomNameType = AccessTools.TypeByName("MedievalOverhaul.Comp_RandomName");
        if (randomNameType == null)
            Log.Warning("MPCompat :: Could not find type MedievalOverhaul.Comp_RandomName, skipping its name seeding");
        else
        {
            randomNameField = AccessTools.FieldRefAccess<string>(randomNameType, "randomName");
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(randomNameType, "TransformLabel"),
                prefix: new HarmonyMethod(typeof(MedievalOverhaul), nameof(PreTransformLabel)),
                finalizer: new HarmonyMethod(typeof(MedievalOverhaul), nameof(FinalizeTransformLabel)));
        }

        #endregion

        #region Refuelable comps (copies of CompRefuelable)

        // Both comps repeat CompRefuelable.CompGetGizmosExtra verbatim, so the lambda order matches
        // vanilla's: 0 is the Command_Toggle's isActive getter and must NOT be registered - it runs
        // every frame the gizmo is drawn. 1 is the toggleAction that actually flips allowAutoRefuel,
        // which is saved with the comp and drives the auto-refuel work givers.
        compRefuelableCustomType = AccessTools.TypeByName("MedievalOverhaul.CompRefuelableCustom");
        if (compRefuelableCustomType == null)
        {
            Log.Warning("MPCompat :: Could not find type MedievalOverhaul.CompRefuelableCustom, skipping its gizmos");
        }
        else
        {
            // Toggle auto-refuel (1)
            MpCompat.RegisterLambdaMethod(compRefuelableCustomType, nameof(ThingComp.CompGetGizmosExtra), 1);
            // Dev: set fuel to 0 (2), set fuel to 0.1 (3), fuel -20% (4), set fuel to max (5)
            MpCompat.RegisterLambdaMethod(compRefuelableCustomType, nameof(ThingComp.CompGetGizmosExtra), 2, 3, 4, 5).SetDebugOnly();
        }

        compRefuelableStatType = AccessTools.TypeByName("MedievalOverhaul.CompRefuelableStat");
        if (compRefuelableStatType == null)
        {
            Log.Warning("MPCompat :: Could not find type MedievalOverhaul.CompRefuelableStat, skipping its gizmos");
        }
        else
        {
            // Toggle auto-refuel (1)
            MpCompat.RegisterLambdaMethod(compRefuelableStatType, nameof(ThingComp.CompGetGizmosExtra), 1);
            // Dev: set stat to 0 (2), set stat to 0.1 (3), set stat to max (4)
            // One fewer than CompRefuelableCustom - this copy has no "-20%" gizmo.
            MpCompat.RegisterLambdaMethod(compRefuelableStatType, nameof(ThingComp.CompGetGizmosExtra), 2, 3, 4).SetDebugOnly();
        }

        #endregion

        #region Target fuel level commands (copies of Command_SetTargetFuelLevel)

        // Both are copies of Command_SetTargetFuelLevel.ProcessInput and share its lambda layout:
        // 0 and 1 are the two Dialog_Slider textGetter branches (plain label formatting), 2 is the
        // slider's confirm callback, which writes TargetFuelLevel on every comp the command
        // inherited interactions from. Same ordinal Multiplayer uses for the vanilla command.
        // The callback closes over the command's own `refuelables` list, so the command instance
        // has to be syncable - hence the sync workers below, mirroring Multiplayer's vanilla one.
        fuelLevelCommandRefuelablesField = RegisterTargetFuelLevelCommand(
            "MedievalOverhaul.Command_SetTargetFuelLevelCustom", SyncSetTargetFuelLevelCustomCommand);
        nutritionLevelCommandRefuelablesField = RegisterTargetFuelLevelCommand(
            "MedievalOverhaul.Command_SetTargetNutritionLevel", SyncSetTargetNutritionLevelCommand);

        #endregion

        #region Quest finder (copy of CompLongRangeMineralScanner)

        {
            var type = AccessTools.TypeByName("MedievalOverhaul.CompQuestFinder");
            if (type == null)
            {
                Log.Warning("MPCompat :: Could not find type MedievalOverhaul.CompQuestFinder, skipping its gizmos");
            }
            else
            {
                // CompGetGizmosExtra lambdas: 0 opens the quest float menu, 1 is the option inside it
                // that assigns currentQuest, 2 opens the mineral float menu, 3 is the option inside it
                // that assigns targetMineable, 4 draws the option's info card button.
                // Only 1 and 3 change anything - 0, 2 and 4 are pure interface.

                // Pick the quest to scan for (1)
                MpCompat.RegisterLambdaDelegate(type, nameof(ThingComp.CompGetGizmosExtra), 1);

                // Pick the mineral to scan for (3). This one walks Find.Selector.SelectedObjects and
                // writes targetMineable on every selected quest finder, exactly like the vanilla
                // mineral scanner it was copied from, so it needs the same selection context.
                MpCompat.RegisterLambdaDelegate(type, nameof(ThingComp.CompGetGizmosExtra), 3)
                    .SetContext(SyncContext.MapSelected);
            }
        }

        #endregion

        #region Job-starting gizmos

        // These gizmos do not queue a player order - they pick a hauler themselves and call
        // Pawn_JobTracker.StartJob directly, while also writing jobStarted/activeJob/jobPawn on the
        // building. None of that goes through a synced path on its own.

        // Building_SlopPot.GetGizmos: the only lambda in the method (0) is the "empty the pot"
        // button. The three "retrieve meals" buttons are Command_RetrieveSlop instances whose
        // action is the named ToggleJob method, handled just below.
        RegisterLambdaMethodIfTypeExists("MedievalOverhaul.Building_SlopPot", nameof(Thing.GetGizmos), false, 0);

        // CompIceBoxFill.CompGetGizmosExtra: single lambda (0), the retrieve water / cancel button.
        RegisterLambdaMethodIfTypeExists("MedievalOverhaul.CompIceBoxFill", nameof(ThingComp.CompGetGizmosExtra), false, 0);

        {
            var type = AccessTools.TypeByName("MedievalOverhaul.Command_RetrieveSlop");
            if (type == null)
            {
                Log.Warning("MPCompat :: Could not find type MedievalOverhaul.Command_RetrieveSlop, skipping it");
            }
            else
            {
                retrieveSlopParentBuildingField = AccessTools.Field(type, "parentBuilding");
                retrieveSlopMealDefField = AccessTools.Field(type, "mealDef");
                retrieveSlopDispenseSizeField = AccessTools.Field(type, "dispenseSize");
                retrieveSlopType = type;

                if (retrieveSlopParentBuildingField == null || retrieveSlopMealDefField == null
                    || retrieveSlopDispenseSizeField == null)
                {
                    Log.Warning("MPCompat :: Could not find the members of MedievalOverhaul.Command_RetrieveSlop, skipping it");
                }
                else
                {
                    MP.RegisterSyncWorker<object>(SyncRetrieveSlopCommand, type);
                    MP.RegisterSyncMethod(type, "ToggleJob");
                }
            }
        }

        #endregion

        #region Dev mode gizmos

        // All of these are behind DebugSettings.ShowDevGizmos or Prefs.DevMode and are the only
        // lambdas in their methods, so the ordinals are just their order in the body.

        // Dev: fully melt (0), melt 10% (1), melt 50% (2)
        RegisterLambdaMethodIfTypeExists("MedievalOverhaul.CompMeltable", nameof(ThingComp.CompGetGizmosExtra), true, 0, 1, 2);
        // Dev: fully melt (0), melt 10% (1), melt 50% (2)
        RegisterLambdaMethodIfTypeExists("MedievalOverhaul.MinifiedIceThing", nameof(Thing.GetGizmos), true, 0, 1, 2);
        // Debug: set progress to 0 (0), set progress to max (1)
        RegisterLambdaMethodIfTypeExists("MedievalOverhaul.Comp_ThingProducer", nameof(ThingComp.CompGetGizmosExtra), true, 0, 1);
        // Debug: spawn pawn (0) - this one also consumes Rand through PawnGenerator
        RegisterLambdaMethodIfTypeExists("MedievalOverhaul.Comp_HornetNestSpawner", nameof(ThingComp.CompGetGizmosExtra), true, 0);

        #endregion

        #region Fuel filter tabs

        // The two tabs let the player pick which things a torch, campfire or stew pot will burn or
        // cook with. The filter is saved on the comp and drives the refuel work givers, and the tab
        // ends up calling Verse.ThingFilter.SetAllow - which Multiplayer already patches. What is
        // missing is the context telling it which filter is being edited, so nothing is synced.
        //
        // Note the tabs apply a change to every comp they cached from the current selection, while a
        // ThingFilterContext names exactly one filter. Syncing therefore narrows a multi-select edit
        // to the tab's primary building, consistently on every client. Editing one building at a
        // time - the normal case, and the one that was reported broken - is unaffected.
        RegisterFuelFilterTab("MedievalOverhaul.ITab_Fuel", ref iTabFuelCachedBuildingsField,
            nameof(ITabFuelPatch.Prefix), nameof(ITabFuelPatch.Postfix), typeof(ITabFuelPatch));
        RegisterFuelFilterTab("MedievalOverhaul.ITab_StewPot", ref iTabStewPotCachedBuildingsField,
            nameof(ITabStewPotPatch.Prefix), nameof(ITabStewPotPatch.Postfix), typeof(ITabStewPotPatch));

        #endregion

        // Not handled here, because they are not sync problems and cannot be fixed by syncing:
        // the mod's settings (leatherChain/woodChain/clothChain, and the settlement preference
        // iteration count) are read from simulation code - Pawn.ButcherProducts and
        // ThingSetMaker_ResourcePod.Generate branch on them, and the settlement preference patch
        // draws a settings-dependent number of Rand values inside TileFinder.RandomSettlementTileFor.
        // The leather/timber settings additionally change which ThingDefs are generated at startup.
        // Players therefore have to run this mod with identical settings; as far as I can tell
        // Multiplayer's join handshake does not compare mod settings, so nothing catches a mismatch.
    }

    #region Helpers

    private static void RegisterLambdaMethodIfTypeExists(string typeName, string methodName, bool debugOnly, params int[] ordinals)
    {
        var type = AccessTools.TypeByName(typeName);
        if (type == null)
        {
            Log.Warning($"MPCompat :: Could not find type {typeName}, skipping its gizmos");
            return;
        }

        var registered = MpCompat.RegisterLambdaMethod(type, methodName, ordinals);
        if (debugOnly)
            registered.SetDebugOnly();
    }

    private static FieldInfo RegisterTargetFuelLevelCommand(string typeName, SyncWorkerDelegate<object> syncWorker)
    {
        var type = AccessTools.TypeByName(typeName);
        if (type == null)
        {
            Log.Warning($"MPCompat :: Could not find type {typeName}, skipping its target fuel level dialog");
            return null;
        }

        var field = AccessTools.Field(type, "refuelables");
        if (field == null)
        {
            Log.Warning($"MPCompat :: Could not find the refuelables field on {typeName}, skipping its target fuel level dialog");
            return null;
        }

        MP.RegisterSyncWorker<object>(syncWorker, type, shouldConstruct: true);
        // Slider confirmation (2)
        MpCompat.RegisterLambdaMethod(type, nameof(Command.ProcessInput), 2);

        return field;
    }

    private static void SyncSetTargetFuelLevelCustomCommand(SyncWorker sync, ref object command)
        => SyncRefuelablesList(sync, ref command, fuelLevelCommandRefuelablesField);

    private static void SyncSetTargetNutritionLevelCommand(SyncWorker sync, ref object command)
        => SyncRefuelablesList(sync, ref command, nutritionLevelCommandRefuelablesField);

    // The command holds the list of comps the slider will write to, built up from the gizmos the
    // player's selection merged together. Only that list matters to the synced lambda.
    private static void SyncRefuelablesList(SyncWorker sync, ref object command, FieldInfo field)
    {
        if (field == null)
            return;

        if (sync.isWriting)
        {
            var list = field.GetValue(command) as IList;
            sync.Write(list?.Count ?? 0);

            if (list != null)
            {
                foreach (var comp in list)
                    sync.Write((ThingComp)comp);
            }
        }
        else
        {
            var count = sync.Read<int>();
            var list = (IList)Activator.CreateInstance(field.FieldType);

            for (var i = 0; i < count; i++)
            {
                var comp = sync.Read<ThingComp>();
                // A building may have been destroyed between the click and the command arriving.
                if (comp != null)
                    list.Add(comp);
            }

            field.SetValue(command, list);
        }
    }

    // ToggleJob only reads parentBuilding and dispenseSize (mealDef is used by the icon), and the
    // command's own jobStarted is never set to true by the mod, so it always takes the start branch.
    private static void SyncRetrieveSlopCommand(SyncWorker sync, ref object command)
    {
        if (sync.isWriting)
        {
            sync.Write((Thing)retrieveSlopParentBuildingField.GetValue(command));
            sync.Write((ThingDef)retrieveSlopMealDefField.GetValue(command));
            sync.Write((int)retrieveSlopDispenseSizeField.GetValue(command));
        }
        else
        {
            var building = sync.Read<Thing>();
            var mealDef = sync.Read<ThingDef>();
            var dispenseSize = sync.Read<int>();

            if (building == null)
            {
                command = null;
                return;
            }

            command = FormatterServices.GetUninitializedObject(retrieveSlopType);
            retrieveSlopParentBuildingField.SetValue(command, building);
            retrieveSlopMealDefField.SetValue(command, mealDef);
            retrieveSlopDispenseSizeField.SetValue(command, dispenseSize);
        }
    }

    #endregion

    #region Fuel filter tabs

    private static void RegisterFuelFilterTab(string typeName, ref FieldInfo cachedBuildingsField, string prefixName, string postfixName, Type patchType)
    {
        var type = AccessTools.TypeByName(typeName);
        if (type == null)
        {
            Log.Warning($"MPCompat :: Could not find type {typeName}, skipping its fuel filter");
            return;
        }

        cachedBuildingsField = AccessTools.Field(type, "_cachedFuelBuildings");
        if (cachedBuildingsField == null)
        {
            Log.Warning($"MPCompat :: Could not find the cached buildings field on {typeName}, skipping its fuel filter");
            return;
        }

        MpCompat.harmony.Patch(AccessTools.Method(type, nameof(ITab.FillTab)),
            prefix: new HarmonyMethod(patchType, prefixName),
            postfix: new HarmonyMethod(patchType, postfixName));
    }

    private static ThingComp FirstCachedComp(FieldInfo field, object tab)
    {
        if (field?.GetValue(tab) is not IList list || list.Count == 0)
            return null;

        return list[0] as ThingComp;
    }

    private static ThingComp FindComp(ThingWithComps parent, Type compType)
    {
        if (parent?.AllComps == null || compType == null)
            return null;

        foreach (var comp in parent.AllComps)
        {
            if (compType.IsInstanceOfType(comp))
                return comp;
        }

        return null;
    }

    private static ThingFilter GetAllowedFuelFilter(ThingComp comp)
    {
        if (comp == null)
            return null;

        var type = comp.GetType();
        if (!AllowedFuelFilterGetters.TryGetValue(type, out var getter))
            AllowedFuelFilterGetters[type] = getter = AccessTools.PropertyGetter(type, "AllowedFuelFilter");

        return getter?.Invoke(comp, null) as ThingFilter;
    }

    // Every one of the comp props classes involved (vanilla CompProperties_Refuelable included)
    // names the fixed filter `fuelFilter`, so resolve it off the props' actual type.
    private static ThingFilter GetPropsFuelFilter(ThingComp comp)
    {
        if (comp?.props == null)
            return null;

        var type = comp.props.GetType();
        if (!PropsFuelFilterFields.TryGetValue(type, out var field))
            PropsFuelFilterFields[type] = field = AccessTools.Field(type, "fuelFilter");

        return field?.GetValue(comp.props) as ThingFilter;
    }

    private record FuelFilterWrapper(ThingComp FilterComp, ThingComp PropsComp) : ThingFilterContext
    {
        public override ThingFilter Filter => GetAllowedFuelFilter(FilterComp);
        public override ThingFilter ParentFilter => GetPropsFuelFilter(PropsComp);
    }

    private static class ITabFuelPatch
    {
        public static void Prefix(object __instance, ref bool __state)
        {
            __state = false;

            var comp = FirstCachedComp(iTabFuelCachedBuildingsField, __instance);
            if (comp?.parent == null)
                return;

            // The tab prefers the vanilla CompRefuelable's props for the fixed filter and edits the
            // cached fuel handler's own filter; it only falls back to CompRefuelableCustom for both
            // when there is no vanilla comp. Mirror that, so "allow all" resolves the same set.
            var vanilla = comp.parent.GetComp<CompRefuelable>();
            if (vanilla != null)
            {
                MP.SetThingFilterContext(new FuelFilterWrapper(comp, vanilla));
                __state = true;
                return;
            }

            var custom = FindComp(comp.parent, compRefuelableCustomType);
            if (custom == null)
                return;

            MP.SetThingFilterContext(new FuelFilterWrapper(custom, custom));
            __state = true;
        }

        public static void Postfix(bool __state)
        {
            if (__state)
                MP.SetThingFilterContext(null);
        }
    }

    private static class ITabStewPotPatch
    {
        public static void Prefix(object __instance, ref bool __state)
        {
            __state = false;

            var cached = FirstCachedComp(iTabStewPotCachedBuildingsField, __instance);
            if (cached?.parent == null)
                return;

            var comp = FindComp(cached.parent, compRefuelableStatType);
            if (comp == null)
                return;

            MP.SetThingFilterContext(new FuelFilterWrapper(comp, comp));
            __state = true;
        }

        public static void Postfix(bool __state)
        {
            if (__state)
                MP.SetThingFilterContext(null);
        }
    }

    #endregion
}
