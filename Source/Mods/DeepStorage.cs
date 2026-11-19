using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Deep Storage by LWM</summary>
    /// <see href="https://github.com/lilwhitemouse/RimWorld-LWM.DeepStorage"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1617282896"/>
    [MpCompatFor("LWM.DeepStorage")]
    class DeepStorage
    {
        public DeepStorage(ModContentPack mod)
        {
            MP.RegisterSyncMethod(AccessTools.TypeByName("LWM.DeepStorage.ITab_DeepStorage_Inventory"), "EjectTarget").CancelIfAnyArgNull();

            PatchMaxNumberStacks();
        }

        // CompDeepStorage.MaxNumberStacks' setter and ResetSettings (Dialog_CompSettings' stack limit and its reset) walk
        // the storage group and call the mod's own [SyncMethod] SetMaxNumberStacksDirect / ResetSettingsDirect on every
        // member's comp. Blueprints and frames have no comp:
        // DSStorageGroupUtility.GetOrTryMakeCompFrom makes a virtual one, stored in MapComponentDS
        // .settingsForBlueprintsAndFrames - on the peer that opened the dialog only - and Multiplayer's ThingComp sync
        // worker cannot address a comp that is not in its parent's comp list (index -1: the command threw on every peer),
        // so blueprints and frames of the group kept the default limit everywhere and the built storage did not take
        // the group's limit. In MP both are sent as one synced call carrying the dialog's thing (value -1 = reset); every peer finds
        // or makes the same comps and sets them in the command (sync-lint proof ui-state, settingsForBlueprintsAndFrames).
        private static FastInvokeHandler getOrMakeComp;
        private static PropertyInfo maxNumberStacksProperty;
        private static FastInvokeHandler resetSettings;
        private static Type compDeepStorageType;
        private static Type compPropertiesType;
        private static Type mapComponentType;
        private static FieldInfo virtualComps;

        private static void PatchMaxNumberStacks()
        {
            var setter = AccessTools.DeclaredMethod("LWM.DeepStorage.CompDeepStorage:set_MaxNumberStacks");
            var reset = AccessTools.DeclaredMethod("LWM.DeepStorage.CompDeepStorage:ResetSettings");
            var getOrMake = AccessTools.DeclaredMethod("LWM.DeepStorage.DSStorageGroupUtility:GetOrTryMakeCompFrom", [typeof(ThingWithComps)]);
            if (setter == null || reset == null || getOrMake == null)
            {
                Log.Warning("MPCompat :: Deep Storage - could not find CompDeepStorage.MaxNumberStacks/ResetSettings or DSStorageGroupUtility.GetOrTryMakeCompFrom, stack limits of blueprints and frames in a storage group stay unsynced");
                return;
            }

            getOrMakeComp = MethodInvoker.GetHandler(getOrMake);
            maxNumberStacksProperty = AccessTools.DeclaredProperty(setter.DeclaringType, "MaxNumberStacks");
            resetSettings = MethodInvoker.GetHandler(reset);
            MP.RegisterSyncMethod(typeof(DeepStorage), nameof(SyncedSetMaxNumberStacks)).CancelIfAnyArgNull();
            MpCompat.harmony.Patch(setter, prefix: new HarmonyMethod(typeof(DeepStorage), nameof(PreSetMaxNumberStacks)));
            MpCompat.harmony.Patch(reset, prefix: new HarmonyMethod(typeof(DeepStorage), nameof(PreResetSettings)));

            // The virtual comps themselves: the blueprint's gizmo validator (GetDSStorageGizmos > IsValidDSStorageThing)
            // and the settings dialog call GetOrTryMakeCompFrom, which stores a new default comp for the blueprint in the
            // saved settingsForBlueprintsAndFrames - on the viewing peer only. The entry moves with the blueprint to its
            // frame, and frames reach the group's settings only through that dictionary: a limit set later for the group
            // landed on the viewing peer's frame alone and was copied into the finished storage there. In the interface a
            // missing comp is made without storing it; the synced call above makes and stores it on every peer.
            compDeepStorageType = setter.DeclaringType;
            compPropertiesType = AccessTools.TypeByName("LWM.DeepStorage.Properties");
            mapComponentType = AccessTools.TypeByName("LWM.DeepStorage.MapComponentDS");
            if (compPropertiesType == null || mapComponentType == null || AccessTools.DeclaredField(mapComponentType, "settingsForBlueprintsAndFrames") == null)
            {
                Log.Warning("MPCompat :: Deep Storage - could not find Properties/MapComponentDS.settingsForBlueprintsAndFrames, viewing a storage blueprint keeps storing its settings comp on that peer only");
                return;
            }

            virtualComps = AccessTools.DeclaredField(mapComponentType, "settingsForBlueprintsAndFrames");
            MpCompat.harmony.Patch(getOrMake, prefix: new HarmonyMethod(typeof(DeepStorage), nameof(PreGetOrTryMakeCompFrom)));
        }

        private static bool PreSetMaxNumberStacks(ThingComp __instance, int value)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || __instance.parent == null)
                return true;
            SyncedSetMaxNumberStacks(__instance.parent, value);
            return false;
        }

        private static bool PreGetOrTryMakeCompFrom(ThingWithComps thing, ref object __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || thing is Building_Storage || thing is not { Spawned: true })
                return true;

            var mapComp = thing.Map.components.Find(c => c.GetType() == mapComponentType);
            var stored = mapComp == null ? null : virtualComps.GetValue(mapComp) as IDictionary;
            if (stored == null || stored.Contains(thing))
                return true;

            // GetOrTryMakeCompFrom's own lookup: the blueprint's def, or the frame's thing to build.
            var props = (thing as Blueprint_Storage)?.BuildDef?.comps?.Find(compPropertiesType.IsInstanceOfType)
                        ?? ((thing as Frame)?.def.entityDefToBuild as ThingDef)?.comps?.Find(compPropertiesType.IsInstanceOfType);
            __result = null;
            if (props == null)
                return false;

            var comp = (ThingComp)Activator.CreateInstance(compDeepStorageType);
            comp.Initialize(props);
            comp.parent = thing;
            __result = comp;
            return false;
        }

        private static bool PreResetSettings(ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || __instance.parent == null)
                return true;
            SyncedSetMaxNumberStacks(__instance.parent, -1);
            return false;
        }

        private static void SyncedSetMaxNumberStacks(ThingWithComps parent, int value)
        {
            var comp = getOrMakeComp(null, parent);
            if (comp == null)
                return;
            if (value < 0)
                resetSettings(comp);
            else
                maxNumberStacksProperty.SetValue(comp, value);
        }
    }
}