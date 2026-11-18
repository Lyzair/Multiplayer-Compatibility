using System;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Dubs Bad Hygiene and Dubs Bad Hygiene Lite by Dubwise</summary>
    /// <see href="https://github.com/Dubwise56/Dubs-Bad-Hygiene"/>
    /// <see href="https://github.com/Dubwise56/Dubs-Bad-Hygiene-Lite"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=836308268"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2570319432"/>
    [MpCompatFor("Dubwise.DubsBadHygiene")]
    [MpCompatFor("Dubwise.DubsBadHygiene.Lite")]
    public class BadHygiene
    {
        private static AccessTools.FieldRef<Designator, ThingDef> removePlumbingRemovalModeField;
        private static AccessTools.FieldRef<Designator, bool> placeFertilizerAddingField;

        private static Type cleanWaterType, dirtyWaterType, oceanWaterType;
        private static AccessTools.FieldRef<object, object> cleanWaterField, dirtyWaterField, oceanWaterField;
        private static AccessTools.FieldRef<Area, BoolGrid> areaInnerGridField;

        public BadHygiene(ModContentPack mod)
        {
            // RNG
            {
                var type = AccessTools.TypeByName("DubsBadHygiene.Comp_SaunaHeater");
                var methods = new[]
                {
                    AccessTools.Method(type, "SteamyNow"),
                    AccessTools.Method(type, "CompTick"),
                };

                PatchingUtilities.PatchPushPopRand(methods);
            }

            // Designators
            {
                var type = AccessTools.TypeByName("DubsBadHygiene.Designator_AreaPlaceFertilizer");
                placeFertilizerAddingField = AccessTools.FieldRefAccess<bool>(type, "Adding");
                MP.RegisterSyncWorker<Designator>(SyncFertilizerAreaDesignator, type, shouldConstruct: true);

                type = AccessTools.TypeByName("DubsBadHygiene.Designator_RemovePlumbing");
                removePlumbingRemovalModeField = AccessTools.FieldRefAccess<ThingDef>(type, "RemovalMode");
                MP.RegisterSyncWorker<Designator>(SyncRemovePlumbingDesignator, type, shouldConstruct: true);
            }

            // Area ids: patched after defs bind, so patching does not run MapComponent_Hygiene's static constructor early
            LongEventHandler.ExecuteWhenFinished(PatchWaterAreaGetters);
        }

        // MapComponent_Hygiene's cleanWater/dirtyWater/oceanWater getters look the area up in a try and construct a
        // new one in the finally, i.e. on every first access, and RefreshAreas() (FinalizeInit) then drops the extra
        // clean area and the dirty/ocean areas from the manager (it compares all three against cleanWater). Each
        // FinalizeInit per map so burns 3 area ids that are never saved - host_replay loads 3 times, 18 ids on two maps
        // (ISSUES #130, noise in the #93 nextAreaID investigation). MP syncs areas by ID, so load-time id use must stay
        // minimal and identical on every peer. The prefixes fill the cached field before the getter runs, so its try/
        // finally is skipped: the saved clean area is reused (created and added once if missing, as before); dirty and
        // ocean stay detached from the manager as RefreshAreas leaves them, but are built without taking an id (they
        // are never saved or referenced by id). Same areas in the manager, same save content, no id consumed on load.
        private static void PatchWaterAreaGetters()
        {
            var type = AccessTools.TypeByName("DubsBadHygiene.MapComponent_Hygiene");
            cleanWaterType = AccessTools.TypeByName("DubsBadHygiene.Area_WaterClean");
            dirtyWaterType = AccessTools.TypeByName("DubsBadHygiene.Area_WaterDirty");
            oceanWaterType = AccessTools.TypeByName("DubsBadHygiene.Area_WaterOcean");
            if (type == null || cleanWaterType == null || dirtyWaterType == null || oceanWaterType == null ||
                AccessTools.DeclaredField(type, "_cleanWater") == null)
            {
                Log.Warning("MPCompat :: Dubs Bad Hygiene - water area getters not found, area id fix skipped");
                return;
            }

            cleanWaterField = AccessTools.FieldRefAccess<object>(type, "_cleanWater");
            dirtyWaterField = AccessTools.FieldRefAccess<object>(type, "_dirtyWater");
            oceanWaterField = AccessTools.FieldRefAccess<object>(type, "_oceanWater");
            areaInnerGridField = AccessTools.FieldRefAccess<Area, BoolGrid>("innerGrid");

            var harmony = MpCompat.harmony;
            harmony.Patch(AccessTools.DeclaredPropertyGetter(type, "cleanWater"),
                prefix: new HarmonyMethod(typeof(BadHygiene), nameof(PreCleanWater)));
            harmony.Patch(AccessTools.DeclaredPropertyGetter(type, "dirtyWater"),
                prefix: new HarmonyMethod(typeof(BadHygiene), nameof(PreDirtyWater)));
            harmony.Patch(AccessTools.DeclaredPropertyGetter(type, "oceanWater"),
                prefix: new HarmonyMethod(typeof(BadHygiene), nameof(PreOceanWater)));
        }

        private static void PreCleanWater(MapComponent __instance)
        {
            ref var field = ref cleanWaterField(__instance);
            if (field != null) return;

            var manager = __instance.map.areaManager;
            var area = FindArea(manager, cleanWaterType);
            if (area == null)
            {
                area = (Area)Activator.CreateInstance(cleanWaterType, manager);
                manager.areas.Add(area);
            }

            field = area;
        }

        private static void PreDirtyWater(MapComponent __instance) => EnsureDetachedArea(__instance, dirtyWaterField, dirtyWaterType);

        private static void PreOceanWater(MapComponent __instance) => EnsureDetachedArea(__instance, oceanWaterField, oceanWaterType);

        private static void EnsureDetachedArea(MapComponent comp, AccessTools.FieldRef<object, object> fieldRef, Type areaType)
        {
            ref var field = ref fieldRef(comp);
            if (field != null) return;

            var manager = comp.map.areaManager;
            var area = FindArea(manager, areaType);
            if (area == null)
            {
                // Area() leaves ID at -1 and takes no id; set what Area(AreaManager) sets apart from the id
                area = (Area)Activator.CreateInstance(areaType);
                area.areaManager = manager;
                areaInnerGridField(area) = new BoolGrid(manager.map);
            }

            field = area;
        }

        // AreaManager.Get<T>() semantics: the first area that is a T
        private static Area FindArea(AreaManager manager, Type areaType)
        {
            foreach (var area in manager.areas)
                if (areaType.IsInstanceOfType(area))
                    return area;
            return null;
        }

        private static void SyncRemovePlumbingDesignator(SyncWorker sync, ref Designator designator)
        {
            if (sync.isWriting)
                sync.Write(removePlumbingRemovalModeField(designator));
            else
                removePlumbingRemovalModeField(designator) = sync.Read<ThingDef>();
        }

        private static void SyncFertilizerAreaDesignator(SyncWorker sync, ref Designator designator)
        {
            if (sync.isWriting)
                sync.Write(placeFertilizerAddingField(designator));
            else
                placeFertilizerAddingField(designator) = sync.Read<bool>();
        }
    }
}