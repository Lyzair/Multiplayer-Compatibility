using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    // Roads of the Rim (Continued) (Mlie.RoadsOfTheRim)
    // <see href="https://github.com/emipa606/RoadsOfTheRim"/>
    //
    // 1. "Work on Site"/"Stop working on Site" caravan gizmos call WorldObjectComp_Caravan.StartWorking()/
    //    StopWorking() directly - registered as sync methods.
    //
    // 2. The construction flow is unsynced end to end: the "Add construction site" gizmo makes and adds a
    //    RoadConstructionSite world object on the clicking peer only (consuming a world object id there),
    //    ConstructionMenu picks the road def, RoadConstructionLeg.Target/ActionOnTile add and remove
    //    RoadConstructionLeg world objects per targeter click, and a WorldTargeter.StopTargeting prefix
    //    finalises (SetCosts + StartWorking) or deletes the site. Targeting state is the per-peer, unsaved
    //    WorldComponent_RoadBuildingState.CurrentlyTargeting.
    //
    //    In multiplayer the gizmo opens the menu on a placeholder site that is never added to the world
    //    (no id, no comps), targeting collects the leg tiles locally and draws them, and finalising sends
    //    one synced command (caravan, road def, site tile, leg tiles) that builds the site and its legs
    //    through the mod's own ActionOnTile on every peer and starts work. Site deletion
    //    (DeleteConstructionSiteConfirmed: removes the site and its legs, ends faction help) is synced;
    //    its confirmation dialog stays local.
    [MpCompatFor("Mlie.RoadsOfTheRim")]
    public class RoadsOfTheRim
    {
        private static Type siteType;
        private static FieldInfo siteRoadDefField;
        private static FieldInfo menuSiteField;
        private static ConstructorInfo menuCtor;
        private static MethodInfo countBuildableRoadsMethod;
        private static MethodInfo actionOnTileMethod;
        private static MethodInfo getNextLegMethod;
        private static MethodInfo deleteSiteMethod;
        private static MethodInfo deleteConfirmedMethod;
        private static MethodInfo setCostsMethod;
        private static MethodInfo startWorkingMethod;
        private static MethodInfo biomeAllowedMethod;
        private static MethodInfo impassableAllowedMethod;
        private static MethodInfo getCaravanCompMethod;
        private static MethodInfo getSiteCompMethod;
        private static FieldInfo mouseAttachmentField;

        // Per-peer planning state: the placeholder site the menu/targeter works on, its caravan and the leg tiles.
        private static WorldObject pendingSite;
        private static Caravan pendingCaravan;
        private static readonly List<int> pendingTiles = new();

        // Set while the synced command replays the legs through ActionOnTile, which re-targets after each tile.
        private static bool suppressTargeting;
        private static bool inDeleteCommand;

        private static readonly List<PlanetTile> tmpNeighbours = new();

        public RoadsOfTheRim(ModContentPack mod)
        {
            var caravanCompType = AccessTools.TypeByName("RoadsOfTheRim.WorldObjectComp_Caravan");
            var mainType = AccessTools.TypeByName("RoadsOfTheRim.RoadsOfTheRim");
            siteType = AccessTools.TypeByName("RoadsOfTheRim.RoadConstructionSite");
            var legType = AccessTools.TypeByName("RoadsOfTheRim.RoadConstructionLeg");
            var menuType = AccessTools.TypeByName("RoadsOfTheRim.ConstructionMenu");
            var siteCompType = AccessTools.TypeByName("RoadsOfTheRim.WorldObjectComp_ConstructionSite");
            var roadDefExtType = AccessTools.TypeByName("RoadsOfTheRim.DefModExtension_RotR_RoadDef");
            var staticCtorType = AccessTools.TypeByName("RoadsOfTheRim.RotR_StaticConstructorOnStartup");
            if (caravanCompType == null || mainType == null || siteType == null || legType == null || menuType == null ||
                siteCompType == null || roadDefExtType == null || staticCtorType == null)
            {
                Log.Warning("MPCompat :: RoadsOfTheRim - could not find type(s), skipping");
                return;
            }

            MP.RegisterSyncMethod(caravanCompType, "StartWorking");
            MP.RegisterSyncMethod(caravanCompType, "StopWorking");

            siteRoadDefField = AccessTools.Field(siteType, "roadDef");
            menuSiteField = AccessTools.GetDeclaredFields(menuType).First(f => f.FieldType == siteType);
            menuCtor = AccessTools.Constructor(menuType, new[] { siteType, typeof(Caravan) });
            countBuildableRoadsMethod = AccessTools.Method(menuType, "CountBuildableRoads");
            actionOnTileMethod = AccessTools.Method(legType, "ActionOnTile");
            getNextLegMethod = AccessTools.Method(siteType, "GetNextLeg");
            deleteSiteMethod = AccessTools.Method(siteType, "DeleteSite");
            deleteConfirmedMethod = AccessTools.Method(mainType, "DeleteConstructionSiteConfirmed");
            setCostsMethod = AccessTools.Method(siteCompType, "SetCosts");
            startWorkingMethod = AccessTools.Method(caravanCompType, "StartWorking");
            biomeAllowedMethod = AccessTools.Method(roadDefExtType, "BiomeAllowed");
            impassableAllowedMethod = AccessTools.Method(roadDefExtType, "ImpassableAllowed");
            getCaravanCompMethod = AccessTools.Method(typeof(WorldObject), nameof(WorldObject.GetComponent), Type.EmptyTypes)
                .MakeGenericMethod(caravanCompType);
            getSiteCompMethod = AccessTools.Method(typeof(WorldObject), nameof(WorldObject.GetComponent), Type.EmptyTypes)
                .MakeGenericMethod(siteCompType);
            mouseAttachmentField = AccessTools.Field(staticCtorType, "ConstructionLeg_MouseAttachment");

            MP.RegisterSyncMethod(typeof(RoadsOfTheRim), nameof(SyncedCreateSite));
            MP.RegisterSyncMethod(typeof(RoadsOfTheRim), nameof(SyncedDeleteSite));

            var self = typeof(RoadsOfTheRim);
            MpCompat.harmony.Patch(AccessTools.Method(mainType, "AddConstructionSite"),
                postfix: new HarmonyMethod(self, nameof(PostAddConstructionSite)));
            MpCompat.harmony.Patch(AccessTools.Method(legType, "Target"),
                prefix: new HarmonyMethod(self, nameof(PreTarget)));
            MpCompat.harmony.Patch(AccessTools.Method(mainType, "FinaliseConstructionSite"),
                prefix: new HarmonyMethod(self, nameof(PreFinaliseConstructionSite)));
            MpCompat.harmony.Patch(deleteConfirmedMethod,
                prefix: new HarmonyMethod(self, nameof(PreDeleteConstructionSiteConfirmed)));
            MpCompat.harmony.Patch(AccessTools.Method(menuType, "DoWindowContents"),
                prefix: new HarmonyMethod(self, nameof(PreMenuDoWindowContents)));
            MpCompat.harmony.Patch(AccessTools.Method(menuType, "PostClose"),
                prefix: new HarmonyMethod(self, nameof(PreMenuPostClose)));
        }

        private static WorldObjectDef SiteDef => DefDatabase<WorldObjectDef>.GetNamed("RoadConstructionSite");

        private static bool IsPending(object site) => site != null && ReferenceEquals(site, pendingSite);

        // "Add construction site": open the menu on a placeholder site instead of adding a real one.
        private static void PostAddConstructionSite(Caravan caravan, Command __result)
        {
            if (!MP.IsInMultiplayer || __result is not Command_Action command)
                return;

            command.action = () =>
            {
                var def = SiteDef;
                var site = (WorldObject)Activator.CreateInstance(def.worldObjectClass);
                site.def = def;
                site.Tile = caravan.Tile;

                var menu = (Window)menuCtor.Invoke(new object[] { site, caravan });
                if ((int)countBuildableRoadsMethod.Invoke(menu, null) == 0)
                {
                    Messages.Message("RoadsOfTheRim_NoBetterRoadCouldBeBuilt".Translate(), MessageTypeDefOf.RejectInput);
                    return;
                }

                pendingSite = site;
                pendingCaravan = caravan;
                pendingTiles.Clear();
                menu.closeOnClickedOutside = true;
                menu.forcePause = true;
                Find.WindowStack.Add(menu);
            };
        }

        // The menu deletes its site on any key press and on closing without a road pick: for the placeholder
        // there is nothing in the world to delete, only the local plan to drop.
        private static bool PreMenuDoWindowContents(Window __instance)
        {
            if (!MP.IsInMultiplayer || !Event.current.isKey || !IsPending(menuSiteField.GetValue(__instance)))
                return true;

            __instance.Close();
            return false;
        }

        private static bool PreMenuPostClose(Window __instance)
        {
            var site = menuSiteField.GetValue(__instance);
            if (!MP.IsInMultiplayer || !IsPending(site))
                return true;

            if (siteRoadDefField.GetValue(site) == null)
                ClearPending();
            return false;
        }

        // Targeting on the placeholder collects tiles locally (same rules as ActionOnTile) and draws them.
        private static bool PreTarget(WorldObject site)
        {
            if (suppressTargeting)
                return false;
            if (!MP.IsInMultiplayer || !IsPending(site))
                return true;

            Find.WorldTargeter.BeginTargeting(
                target => LocalActionOnTile(site, target.Tile),
                true, (Texture2D)mouseAttachmentField.GetValue(null), false, DrawPendingLegs,
                _ => "RoadsOfTheRim_BuildToHere".Translate());
            return false;
        }

        private static bool LocalActionOnTile(WorldObject site, int tile)
        {
            if (!IsPending(site))
                return true;

            // Clicking the site itself finishes the plan.
            if (tile == (int)site.Tile)
                return true;

            // Clicking a planned leg drops it and every leg after it.
            var index = pendingTiles.IndexOf(tile);
            if (index >= 0)
            {
                pendingTiles.RemoveRange(index, pendingTiles.Count - index);
                return false;
            }

            var last = pendingTiles.Count > 0 ? pendingTiles[pendingTiles.Count - 1] : (int)site.Tile;
            tmpNeighbours.Clear();
            Find.WorldGrid.GetTileNeighbors(tile, tmpNeighbours);
            if (!tmpNeighbours.Any(t => (int)t == last))
                return false;

            var roadDef = (RoadDef)siteRoadDefField.GetValue(site);
            var args = new object[] { tile, roadDef, null };
            if (!(bool)biomeAllowedMethod.Invoke(null, args))
            {
                Messages.Message("RoadsOfTheRim_BiomePreventsConstruction".Translate(roadDef.label, ((BiomeDef)args[2])?.label ?? ""),
                    MessageTypeDefOf.RejectInput, false);
                return false;
            }

            if (!(bool)impassableAllowedMethod.Invoke(null, new object[] { tile, roadDef }))
            {
                Messages.Message("RoadsOfTheRim_BiomePreventsConstruction".Translate(roadDef.label, " impassable mountains"),
                    MessageTypeDefOf.RejectInput, false);
                return false;
            }

            pendingTiles.Add(tile);
            return false;
        }

        private static void DrawPendingLegs()
        {
            if (pendingSite == null)
                return;

            var grid = Find.WorldGrid;
            var from = grid.GetTileCenter(pendingSite.Tile);
            from += from.normalized * 0.05f;
            foreach (var tile in pendingTiles)
            {
                var to = grid.GetTileCenter(tile);
                to += to.normalized * 0.05f;
                GenDraw.DrawWorldLineBetween(from, to);
                from = to;
            }
        }

        // Called from the mod's WorldTargeter.StopTargeting prefix (click on the site, cancel, or a new targeter).
        private static bool PreFinaliseConstructionSite(WorldObject site)
        {
            if (!MP.IsInMultiplayer || !IsPending(site))
                return true;

            var caravan = pendingCaravan;
            var tiles = pendingTiles.ToArray();
            var roadDef = (RoadDef)siteRoadDefField.GetValue(site);
            var siteTile = (int)site.Tile;
            ClearPending();

            // A StopTargeting reached from another player's command must not send (or build) anything on
            // this peer only - the plan is dropped instead.
            if (tiles.Length > 0 && roadDef != null && caravan != null && !MP.IsExecutingSyncCommand)
                SyncedCreateSite(caravan, roadDef, siteTile, tiles);
            return false;
        }

        private static void ClearPending()
        {
            pendingSite = null;
            pendingCaravan = null;
            pendingTiles.Clear();
        }

        // Runs on every peer: the original gizmo + menu + ActionOnTile + FinaliseConstructionSite sequence.
        private static void SyncedCreateSite(Caravan caravan, RoadDef roadDef, int siteTile, int[] tiles)
        {
            if (caravan == null || caravan.Destroyed || roadDef == null || tiles == null || tiles.Length == 0)
                return;
            if ((int)caravan.Tile != siteTile)
                return;

            var def = SiteDef;
            if (Find.WorldObjects.AnyWorldObjectOfDefAt(def, caravan.Tile))
            {
                if (MP.IsExecutingSyncCommandIssuedBySelf)
                    Messages.Message("RoadsOfTheRimBuildConstructionSiteAlreadyHere".Translate(), MessageTypeDefOf.RejectInput, false);
                return;
            }

            var site = WorldObjectMaker.MakeWorldObject(def);
            site.Tile = caravan.Tile;
            Find.WorldObjects.Add(site);
            siteRoadDefField.SetValue(site, roadDef);

            suppressTargeting = true;
            try
            {
                foreach (var tile in tiles)
                {
                    if ((bool)actionOnTileMethod.Invoke(null, new object[] { site, tile }))
                        break;
                }
            }
            finally
            {
                suppressTargeting = false;
            }

            if (getNextLegMethod.Invoke(site, null) != null)
            {
                setCostsMethod.Invoke(getSiteCompMethod.Invoke(site, null), null);
                startWorkingMethod.Invoke(getCaravanCompMethod.Invoke(caravan, null), null);
            }
            else
            {
                deleteSiteMethod.Invoke(null, new object[] { site });
            }
        }

        private static bool PreDeleteConstructionSiteConfirmed(WorldObject ConstructionSite)
        {
            if (!MP.IsInMultiplayer || inDeleteCommand)
                return true;
            if (IsPending(ConstructionSite))
            {
                ClearPending();
                return false;
            }

            SyncedDeleteSite(ConstructionSite);
            return false;
        }

        private static void SyncedDeleteSite(WorldObject site)
        {
            if (site == null || site.Destroyed || !siteType.IsInstanceOfType(site))
                return;

            inDeleteCommand = true;
            try
            {
                deleteConfirmedMethod.Invoke(null, new object[] { site });
            }
            finally
            {
                inDeleteCommand = false;
            }
        }
    }
}
