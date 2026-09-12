using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Nice Health Tab by Andromeda</summary>
/// <remarks>
/// The mod ships its own sync layer (<c>NHTSync</c>) covering self-tend, food policy, bill
/// suspension, medical bill reordering and the Auto Extract Genes toggle, and its surgery add and
/// delete paths go through <c>HealthCardUtility.CreateSurgeryBill</c> and <c>BillStack.Delete</c>,
/// which Multiplayer already syncs. What it does not cover is medical care.
/// <para>
/// Multiplayer watches <c>Pawn_PlayerSettings.medCare</c> in a prefix on
/// <c>HealthCardUtility.DrawOverviewTab</c>. This mod's <c>DrawPawnHealthCard</c> prefix returns
/// false and draws its own tab instead, so that method never runs and the watch never arms, while
/// the replacement tab still calls <c>MedicalCareUtility.MedicalCareSetter</c> and writes the field
/// directly. Medicine allowed per pawn then differs between clients, which changes what is consumed
/// when that pawn is tended or operated on.
/// </para>
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3328729902"/>
[MpCompatFor("andromeda.nicehealthtab")]
public class NiceHealthTab
{
    private static ISyncField syncMedCare;
    private static AccessTools.FieldRef<object, Pawn> overviewPawnField;

    public NiceHealthTab(ModContentPack mod)
    {
        var type = AccessTools.TypeByName("NiceHealthTab.OverviewTabWidget");
        var drawMedicineRow = AccessTools.DeclaredMethod(type, "DrawMedicineRow");

        if (drawMedicineRow == null)
        {
            Log.Warning("MPCompat :: Nice Health Tab - could not find OverviewTabWidget:DrawMedicineRow, medical care will not be synced");
            return;
        }

        overviewPawnField = AccessTools.FieldRefAccess<Pawn>(type, "Pawn");
        syncMedCare = MP.RegisterSyncField(typeof(Pawn_PlayerSettings), nameof(Pawn_PlayerSettings.medCare));

        MpCompat.harmony.Patch(drawMedicineRow,
            prefix: new HarmonyMethod(typeof(NiceHealthTab), nameof(PreDrawMedicineRow)),
            finalizer: new HarmonyMethod(typeof(NiceHealthTab), nameof(PostDrawMedicineRow)));
    }

    // DrawMedicineRow(Rect rect, ref float curY) - the pawn is a field on the widget, not an
    // argument, and the row is only drawn when ShowMedicineRow has already confirmed
    // playerSettings is non-null.
    private static void PreDrawMedicineRow(object __instance)
    {
        if (!MP.IsInMultiplayer)
            return;

        MP.WatchBegin();

        var pawn = overviewPawnField(__instance);

        if (pawn?.playerSettings != null)
            syncMedCare.Watch(pawn.playerSettings);
    }

    private static void PostDrawMedicineRow()
    {
        if (MP.IsInMultiplayer)
            MP.WatchEnd();
    }
}
