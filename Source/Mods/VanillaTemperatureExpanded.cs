using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Vanilla Temperature Expanded by Oskar Potocki, xrushha, Arquebus, Taranchuk</summary>
/// <see href="https://github.com/Vanilla-Expanded/VanillaTemperatureExpanded"/>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3202046258"/>
[MpCompatFor("VanillaExpanded.Temperature")]
public class VanillaTemperatureExpanded
{
    public VanillaTemperatureExpanded(ModContentPack mod)
    {
        LongEventHandler.ExecuteWhenFinished(LatePatch);

        // Unlink/relink
        MpCompat.RegisterLambdaDelegate("VanillaTemperatureExpanded.Comps.CompAcTempControl", nameof(ThingComp.CompGetGizmosExtra), 0);

        // ProxyHeatManager.GetTemperatureOutcomeFor marks every heat source of an indoor cell dirty (when proxy heat
        // indoors is off). The temperature readout and inspect strings ask for the moused-over cell every frame, so
        // the viewing peer queued sources the others did not; its next MapComponentTick ran RecalculateAffectedCells
        // for them, which removes and re-appends each source in the per-cell lists of temperatureSources (and in
        // compTemperatures). Those lists feed the float average of overlapping sources, so the summation order -
        // and the cell temperature's last bits - differed per peer (sync-lint proof ui-state). In the interface the
        // query only reads; simulation queries still mark the same sources dirty on every peer.
        MpCompat.harmony.Patch(AccessTools.DeclaredMethod("ProxyHeat.ProxyHeatManager:MarkDirty"),
            prefix: new HarmonyMethod(typeof(VanillaTemperatureExpanded), nameof(NoMarkDirtyInInterface)));
    }

    private static bool NoMarkDirtyInInterface()
    {
        if (!MP.IsInMultiplayer || !MP.InInterface)
            return true;
        return false;
    }

    private static void LatePatch()
    {
        var type = AccessTools.TypeByName("VanillaTemperatureExpanded.Buildings.Building_AcControlUnit");
        // Change temperature by +/- 1/10 
        MP.RegisterSyncMethod(type, "InterfaceChangeTargetNetworkTemperature");
        // Reset temperature
        MP.RegisterSyncMethodLambda(type, nameof(Thing.GetGizmos), 2);
    }
}