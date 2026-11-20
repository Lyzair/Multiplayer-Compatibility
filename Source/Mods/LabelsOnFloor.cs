using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Labels on Floor by Falconne</summary>
    /// <see href="https://github.com/Falconne/LabelsOnFloor"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1408863965"/>
    // Designator_Rename opens the rename dialog for the clicked zone or room (Find.CurrentMap, Find.WindowStack).
    // Multiplayer's generic designator sync replayed the click on every peer, so the rename dialog popped up for
    // every player (sync-lint sim-view, ISSUES #192). The designator runs locally on the clicking peer instead.
    // The custom labels, colours and offsets stay per-player (the mod's world components only drive drawing), but
    // renaming a zone also writes the vanilla Zone.label, saved shared state that the dialog set on the renaming peer
    // alone (ISSUES #495): the final label is sent as a synced call when the dialog closes.
    [MpCompatFor("falconne.LabelsOnFloor")]
    public class LabelsOnFloor
    {
        private static System.Type renameDesignatorType;
        private static AccessTools.FieldRef<object, object> dialogCustomDataField;
        private static AccessTools.FieldRef<object, Zone> adapterZoneField;
        private static System.Type zoneAdapterType;

        public LabelsOnFloor(ModContentPack mod)
        {
            renameDesignatorType = AccessTools.TypeByName("LabelsOnFloor.Designator_Rename");
            var designatorPatches = AccessTools.TypeByName("Multiplayer.Client.DesignatorPatches");
            if (renameDesignatorType == null || designatorPatches == null)
            {
                Log.Warning("MPCompat :: Labels on Floor - could not find Designator_Rename or Multiplayer's DesignatorPatches, the rename dialog opens on every client");
                return;
            }

            foreach (var method in new[] { "DesignateSingleCell", "DesignateMultiCell", "DesignateThing" })
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(designatorPatches, method),
                    prefix: new HarmonyMethod(typeof(LabelsOnFloor), nameof(LocalRenameDesignator)));

            var dialogType = AccessTools.TypeByName("LabelsOnFloor.Dialog_RenameAreaUnified");
            zoneAdapterType = AccessTools.TypeByName("LabelsOnFloor.CustomZoneDataAdapter");
            if (dialogType == null || zoneAdapterType == null
                || AccessTools.Field(dialogType, "_customData") == null || AccessTools.Field(zoneAdapterType, "_zone") == null)
            {
                Log.Warning("MPCompat :: Labels on Floor - could not find the rename dialog or zone adapter, a renamed zone keeps its new label on the renaming peer only");
                return;
            }

            dialogCustomDataField = AccessTools.FieldRefAccess<object>(dialogType, "_customData");
            adapterZoneField = AccessTools.FieldRefAccess<Zone>(zoneAdapterType, "_zone");
            MP.RegisterSyncMethod(typeof(LabelsOnFloor), nameof(SyncedSetZoneLabel));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(dialogType, "PostClose"),
                postfix: new HarmonyMethod(typeof(LabelsOnFloor), nameof(PostRenameDialogClose)));
        }

        private static void PostRenameDialogClose(object __instance)
        {
            if (!MP.IsInMultiplayer)
                return;

            var data = dialogCustomDataField(__instance);
            if (data == null || !zoneAdapterType.IsInstanceOfType(data))
                return;

            var zone = adapterZoneField(data);
            if (zone != null && zone.Map?.zoneManager.AllZones.Contains(zone) != true)
                return;

            if (zone != null)
                SyncedSetZoneLabel(zone, zone.label);
        }

        private static void SyncedSetZoneLabel(Zone zone, string label)
        {
            if (zone != null)
                zone.label = label;
        }

        private static bool LocalRenameDesignator([HarmonyArgument("__instance")] Designator instance, ref bool __result)
        {
            if (!renameDesignatorType.IsInstanceOfType(instance))
                return true;

            __result = true;
            return false;
        }
    }
}
