using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Quality Builder by Hatti</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=754637870"/>
    [MpCompatFor("hatti.qualitybuilder")]
    class QualityBuilder
    {
        static Type designatorType;
        static FieldInfo curQualityCatField;
        static Func<Map, int> getBestConstructorSkill;

        public QualityBuilder(ModContentPack mod)
        {
            Type builderCompType = AccessTools.TypeByName("QualityBuilder.CompQualityBuilder");
            Type toggleCommandType = AccessTools.TypeByName("QualityBuilder.CompQualityBuilder+ToggleCommand");
            designatorType = AccessTools.TypeByName("QualityBuilder._Designator_SkilledBuilder");
            curQualityCatField = AccessTools.Field(designatorType, "curQualityCat");

            MP.RegisterSyncMethod(builderCompType, "ToggleSkilled");

            // ToggleCommand.RightClickFloatMenuOptions declares two lambdas, and the one to
            // sync is ordinal 1, not 0. Ordinal 0 is the predicate passed to
            // SelectedObjects.FindAll(o => typeof(ThingWithComps).IsAssignableFrom(o.GetType())):
            // it captures nothing, so the compiler puts it on the shared <>c cache, and
            // syncing it threw a NullReferenceException on o.GetType() as soon as a command
            // was replayed. Ordinal 1 is the action handed to getFloatingOptions, which closes
            // over the "selected" local, so the compiler emits it into a numbered
            // <>c__DisplayClassN and RegisterLambdaDelegate serializes that captured selection
            // instead of losing it when the target is reconstructed on other clients.
            MpCompat.RegisterLambdaDelegate(toggleCommandType, "RightClickFloatMenuOptions", MethodType.Getter, 1)[0]
                .SetContext(SyncContext.MapSelected)
                .CancelIfNoSelectedMapObjects();

            // _Designator_SkilledBuilder.RightClickFloatMenuOptions's lambda only assigns
            // the instance field curQualityCat (captures `this`, no locals), so the
            // compiler emits it as a plain instance method directly on the designator type
            // rather than a closure class - hence no "+<>c" nesting to look up either.
            // Sync it as a normal method against a reconstructed designator instance
            // carrying that field (see SyncDesignator).
            MP.RegisterSyncWorker<Designator>(SyncDesignator, designatorType);
            MpCompat.RegisterLambdaMethod(designatorType, "RightClickFloatMenuOptions", MethodType.Getter, 0);

            // QualityBuilderModSettings.getBestConstructionSkillCached caches the colony's best
            // Construction skill behind a Stopwatch (refresh after 10 s of wall-clock time). The
            // cached value decides in the FinishFrame work giver postfix
            // (_WorkGiver_ConstructFinishFrames.isPawnGoodEnoughToBuild) whether a pawn may build
            // a quality-designated frame and whether the current builder gets kicked off it, so
            // peers refreshing at different ticks hand out different jobs. In MP the cache is
            // bypassed and the value computed from the map each call (a loop over the faction's
            // pawns); outside MP the original keeps its cache.
            var settingsType = AccessTools.TypeByName("QualityBuilder.QualityBuilderModSettings");
            PatchSettingsSetters(settingsType);
            var bestSkill = AccessTools.DeclaredMethod("QualityBuilder.QualityBuilder:getBestConstructorSkill", new[] { typeof(Map) });
            var cached = AccessTools.DeclaredMethod(settingsType, "getBestConstructionSkillCached", new[] { typeof(Map) });
            if (bestSkill == null || cached == null)
            {
                Log.Warning("MPCompat :: QualityBuilder - could not find getBestConstructorSkill/getBestConstructionSkillCached, the best-builder cache stays wall-clock driven");
                return;
            }

            getBestConstructorSkill = AccessTools.MethodDelegate<Func<Map, int>>(bestSkill);
            MpCompat.harmony.Patch(cached, prefix: new HarmonyMethod(typeof(QualityBuilder), nameof(PreGetBestConstructionSkillCached)));
        }

        // Settings window (Options > Mod settings > Quality Builder). Its "Current map" page edits the per-map
        // QualityBuilder_MapComponent.settings (saved with the map) and the "Default settings" page the global
        // mod settings; both feed WorkGiver_ConstructFinishFrames.isPawnGoodEnoughToBuild, getDefaultMinQuality
        // for new blueprints and the rebuild cap in simulation. The window and its float menus write them through the
        // property setters on the editing peer alone, so a changed slider handed out different jobs per peer.
        // In MP interface a setter on a registered settings object (the global one or a map's) does not write: it
        // sends (scope, name, value), applied on every peer by SyncedSetSetting. Objects not registered yet (the
        // copy constructor while getAndEnsure builds a component) and simulation writes keep the original.
        static readonly string[] settingNames =
        {
            "defaultUseQualityBuilder", "skillDifferenceFromBestBuilder", "ignoreQualityBuilderAtSkill", "defaultMinQualitySetting",
            "bestConstructorOverride", "maxQualityRebuildAttempts", "excludeMechsFromSkilledBuilds", "gizmoOnBlueprintsOnly",
        };
        const string UseMapSettings = "useMapSettings";
        const int GlobalScope = -1;
        const int NotRegistered = -2;
        static Type settingsTypeCached, mapCompType;
        static Func<object> getGlobalSettings;
        static Func<object, object> compSettings;
        static readonly Dictionary<string, (int value, float time)> recentSends = new Dictionary<string, (int, float)>();

        static void PatchSettingsSetters(Type settingsType)
        {
            mapCompType = AccessTools.TypeByName("QualityBuilder.QualityBuilder_MapComponent");
            var globalType = AccessTools.TypeByName("QualityBuilder.QualityBuilderGlobalModSettings");
            var getGlobal = globalType == null ? null : AccessTools.DeclaredMethod(globalType, "getSettings");
            var settingsProp = mapCompType == null ? null : AccessTools.DeclaredProperty(mapCompType, "settings");
            var useMapSetter = mapCompType == null ? null : AccessTools.DeclaredPropertySetter(mapCompType, UseMapSettings);
            if (settingsType == null || getGlobal == null || settingsProp == null || useMapSetter == null || settingNames.Any(n => AccessTools.DeclaredProperty(settingsType, n)?.SetMethod == null))
            {
                Log.Warning("MPCompat :: QualityBuilder - could not find the settings types/properties, edits in the settings window stay local to the editing peer");
                return;
            }

            settingsTypeCached = settingsType;
            getGlobalSettings = () => getGlobal.Invoke(null, null);
            compSettings = comp => settingsProp.GetValue(comp);
            MP.RegisterSyncMethod(typeof(QualityBuilder), nameof(SyncedSetSetting));

            var prefix = new HarmonyMethod(typeof(QualityBuilder), nameof(PreSetSetting));
            foreach (var name in settingNames)
                MpCompat.harmony.Patch(AccessTools.DeclaredPropertySetter(settingsType, name), prefix: prefix);
            MpCompat.harmony.Patch(useMapSetter, prefix: new HarmonyMethod(typeof(QualityBuilder), nameof(PreSetUseMapSettings)));
        }

        static int ScopeOf(object settings)
        {
            if (ReferenceEquals(settings, getGlobalSettings()))
                return GlobalScope;
            foreach (var map in Find.Maps)
            {
                var comp = map.components.FirstOrDefault(c => c.GetType() == mapCompType);
                if (comp != null && ReferenceEquals(compSettings(comp), settings))
                    return map.uniqueID;
            }
            return NotRegistered;
        }

        static int Encode(object value)
        {
            switch (value)
            {
                case null: return -1;
                case bool b: return b ? 1 : 0;
                case int i: return i;
                case Pawn p: return p.thingIDNumber;
                case Enum e: return Convert.ToInt32(e);
                default: return 0;
            }
        }

        static bool Send(int scope, string name, object current, object proposed)
        {
            var value = Encode(proposed);
            if (value == Encode(current))
                return false;

            // The local value stays until the command runs, so the window proposes the same value again each frame.
            var key = scope + name;
            var now = Time.realtimeSinceStartup;
            if (recentSends.TryGetValue(key, out var last) && last.value == value && now - last.time < 0.5f)
                return false;
            recentSends[key] = (value, now);
            SyncedSetSetting(scope, name, value);
            return true;
        }

        static bool PreSetSetting(object __instance, MethodBase __originalMethod, object[] __args)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            var scope = ScopeOf(__instance);
            if (scope == NotRegistered)
                return true;

            var name = __originalMethod.Name.Substring("set_".Length);
            Send(scope, name, AccessTools.Property(settingsTypeCached, name).GetValue(__instance), __args[0]);
            return false;
        }

        static bool PreSetUseMapSettings(MapComponent __instance, object[] __args)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            Send(__instance.map.uniqueID, UseMapSettings, AccessTools.Property(mapCompType, UseMapSettings).GetValue(__instance), __args[0]);
            return false;
        }

        static void SyncedSetSetting(int scope, string name, int value)
        {
            if (name == UseMapSettings)
            {
                var comp = Find.Maps.FirstOrDefault(m => m.uniqueID == scope)?.components.FirstOrDefault(c => c.GetType() == mapCompType);
                if (comp != null)
                    AccessTools.Property(mapCompType, UseMapSettings).SetValue(comp, value != 0);
                return;
            }

            if (Array.IndexOf(settingNames, name) < 0)
                return;

            object target;
            if (scope == GlobalScope)
                target = getGlobalSettings();
            else
            {
                var comp = Find.Maps.FirstOrDefault(m => m.uniqueID == scope)?.components.FirstOrDefault(c => c.GetType() == mapCompType);
                target = comp == null ? null : compSettings(comp);
            }
            if (target == null)
                return;

            var property = AccessTools.Property(settingsTypeCached, name);
            var type = property.PropertyType;
            object decoded;
            if (type == typeof(bool)) decoded = value != 0;
            else if (type == typeof(int)) decoded = value;
            else if (type == typeof(Pawn)) decoded = value < 0 ? null : Find.Maps.SelectMany(m => m.mapPawns.AllPawns).FirstOrDefault(p => p.thingIDNumber == value);
            else if (type.IsEnum) decoded = Enum.ToObject(type, value);
            else return;
            property.SetValue(target, decoded);
        }

        static bool PreGetBestConstructionSkillCached(Map map, ref int __result)
        {
            if (!MP.IsInMultiplayer || map == null)
                return true;

            __result = getBestConstructorSkill(map);
            return false;
        }

        static void SyncDesignator(SyncWorker sync, ref Designator designator)
        {
            if (sync.isWriting)
            {
                var cat = (QualityCategory?) curQualityCatField.GetValue(designator);
                sync.Write(cat.HasValue);
                if (cat.HasValue)
                    sync.Write((byte) cat.Value);
            }
            else
            {
                designator = (Designator) Activator.CreateInstance(designatorType);
                if (sync.Read<bool>())
                    curQualityCatField.SetValue(designator, (QualityCategory) sync.Read<byte>());
            }
        }
    }
}
