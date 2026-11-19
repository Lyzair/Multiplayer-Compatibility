using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Tucked Furniture by Keno</summary>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3808739466"/>
//
// CompTuckedFurniture's gizmos (Command_Action / Command_BidirectionalAction: shrink, offset, altitude, mirror,
// graphic mirror, reset, paste, untuck-when-used) write the saved offsets on the clicking peer only, then
// RecalculatePathCosts. Patch_PathGrid_CalculatedCostAt_TuckedFurniture reads those offsets (ReducedPathCost,
// TransferredPathCostTo), so pathing differed per peer (ISSUES #383).
// - The parameterless instance lambdas of CompGetGizmosExtra (all capture only the comp) and the method-group
//   actions are sync methods on the comp. The one static lambda toggles the local "show adjustments" view state
//   and stays local; Copy settings fills the local clipboard and stays local.
// - Paste settings reads the static local clipboard (FurnitureAdjuster.CopiedSettings): in MP it goes out as the
//   clipboard's values and every peer pastes them through the original method with the clipboard swapped in for
//   the call.
[MpCompatFor("keno.tuckedfurniture")]
public class TuckedFurniture
{
    private static Type clipboardType;
    private static FieldInfo copiedSettingsField;
    private static Type rotationOffsetsType;
    private static MethodInfo pasteSettingsMethod;
    private static FastInvokeHandler pasteSettings;

    private static readonly string[] FloatFields = ["HorizontalShrink", "VerticalShrink", "HorizontalOffset", "VerticalOffset", "AltitudeOffset"];
    private static readonly string[] BoolFields = ["MirrorGraphicEastWest", "MirrorGraphicSouthNorth"];
    private static readonly string[] RotationFields = ["NorthOffsets", "EastOffsets", "SouthOffsets", "WestOffsets"];

    public TuckedFurniture(ModContentPack mod)
    {
        var compType = AccessTools.TypeByName("TuckedFurniture.CompTuckedFurniture");
        if (compType == null)
        {
            Log.Warning("MPCompat :: Tucked Furniture - could not find TuckedFurniture.CompTuckedFurniture, furniture adjustments not synced");
            return;
        }

        var lambdas = AccessTools.GetDeclaredMethods(compType)
            .Where(m => !m.IsStatic && m.GetParameters().Length == 0 && m.ReturnType == typeof(void) &&
                        m.Name.StartsWith("<CompGetGizmosExtra>b__"))
            .ToList();
        if (lambdas.Count == 0)
            Log.Warning("MPCompat :: Tucked Furniture - no CompGetGizmosExtra lambdas found, shrink/offset/altitude adjustments not synced");
        foreach (var lambda in lambdas)
            MP.RegisterSyncMethod(lambda);

        foreach (var name in new[]
                 {
                     "ResetToDefault", "ResetSavedRotationOffsets", "MirrorOffsets", "MirrorEastWestOffset",
                     "MirrorSouthNorthOffset", "ToggleGraphicMirrors", "ToggleGraphicEastWest", "ToggleGraphicSouthNorth",
                 })
        {
            var method = AccessTools.DeclaredMethod(compType, name, Type.EmptyTypes);
            if (method == null)
                Log.Warning($"MPCompat :: Tucked Furniture - could not find CompTuckedFurniture.{name}, that gizmo stays unsynced");
            else
                MP.RegisterSyncMethod(method);
        }

        var adjusterType = AccessTools.TypeByName("TuckedFurniture.FurnitureAdjuster");
        clipboardType = AccessTools.Inner(adjusterType, "FurnitureAdjustmentClipboard");
        copiedSettingsField = AccessTools.DeclaredField(adjusterType, "CopiedSettings");
        rotationOffsetsType = AccessTools.TypeByName("TuckedFurniture.RotationOffsets");
        pasteSettingsMethod = AccessTools.DeclaredMethod(compType, "PasteSettings", Type.EmptyTypes);
        if (clipboardType == null || copiedSettingsField == null || rotationOffsetsType == null || pasteSettingsMethod == null)
        {
            Log.Warning("MPCompat :: Tucked Furniture - could not find FurnitureAdjuster.CopiedSettings/PasteSettings, paste settings not synced");
            return;
        }

        pasteSettings = MethodInvoker.GetHandler(pasteSettingsMethod);
        MP.RegisterSyncMethod(typeof(TuckedFurniture), nameof(SyncedPaste));
        MpCompat.harmony.Patch(pasteSettingsMethod, prefix: new HarmonyMethod(typeof(TuckedFurniture), nameof(PrePasteSettings)));
    }

    private static bool PrePasteSettings(ThingComp __instance)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface)
            return true;

        var clipboard = copiedSettingsField.GetValue(null);
        if (clipboard == null)
            return false;

        // floats: 5 scalar values, then (has, horizontal, vertical, altitude) per rotation; bools: graphic mirrors.
        var floats = new float[FloatFields.Length + RotationFields.Length * 4];
        var bools = new bool[BoolFields.Length];
        for (var i = 0; i < FloatFields.Length; i++)
            floats[i] = (float)AccessTools.Field(clipboardType, FloatFields[i]).GetValue(clipboard);
        for (var i = 0; i < BoolFields.Length; i++)
            bools[i] = (bool)AccessTools.Field(clipboardType, BoolFields[i]).GetValue(clipboard);
        for (var i = 0; i < RotationFields.Length; i++)
        {
            var offsets = AccessTools.Field(clipboardType, RotationFields[i]).GetValue(clipboard);
            var at = FloatFields.Length + i * 4;
            if (offsets == null)
                continue;
            floats[at] = 1f;
            floats[at + 1] = (float)AccessTools.Field(rotationOffsetsType, "Horizontal").GetValue(offsets);
            floats[at + 2] = (float)AccessTools.Field(rotationOffsetsType, "Vertical").GetValue(offsets);
            floats[at + 3] = (float)AccessTools.Field(rotationOffsetsType, "Altitude").GetValue(offsets);
        }

        SyncedPaste(__instance, floats, bools);
        return false;
    }

    private static void SyncedPaste(ThingComp comp, float[] floats, bool[] bools)
    {
        if (comp?.parent == null || floats == null || bools == null ||
            floats.Length != FloatFields.Length + RotationFields.Length * 4 || bools.Length != BoolFields.Length)
            return;

        var clipboard = Activator.CreateInstance(clipboardType);
        for (var i = 0; i < FloatFields.Length; i++)
            AccessTools.Field(clipboardType, FloatFields[i]).SetValue(clipboard, floats[i]);
        for (var i = 0; i < BoolFields.Length; i++)
            AccessTools.Field(clipboardType, BoolFields[i]).SetValue(clipboard, bools[i]);
        for (var i = 0; i < RotationFields.Length; i++)
        {
            var at = FloatFields.Length + i * 4;
            if (floats[at] == 0f)
                continue;
            var offsets = Activator.CreateInstance(rotationOffsetsType, floats[at + 1], floats[at + 2], floats[at + 3]);
            AccessTools.Field(clipboardType, RotationFields[i]).SetValue(clipboard, offsets);
        }

        // Each peer keeps its own clipboard: swap the synced values in for the original paste only.
        var previous = copiedSettingsField.GetValue(null);
        copiedSettingsField.SetValue(null, clipboard);
        try
        {
            pasteSettings(comp);
        }
        finally
        {
            copiedSettingsField.SetValue(null, previous);
        }
    }
}
