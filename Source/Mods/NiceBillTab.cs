using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Nice Bill Tab by Andromeda</summary>
/// <remarks>
/// Replacement bills tab. Picking a forced material (directly, or via one of the "maximize this
/// stat" float submenus, which both funnel into the same call) writes the chosen material straight
/// into <c>Bill.ingredientFilter</c> from <c>TabBillsDrawer.SetMaterialToBill</c>, called out of the
/// float menu's own click handler with no sync layer - matching the community report that forced
/// material selection and stat maximization desync.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3520130671"/>
[MpCompatFor("andromeda.nicebilltab")]
public class NiceBillTab
{
    private static FieldInfo recipeSelectionMaterialField;

    public NiceBillTab(ModContentPack mod)
    {
        var recipeSelectionType = AccessTools.TypeByName("NiceBillTab.RecipeSelection");
        var setMaterialToBillMethod = AccessTools.Method("NiceBillTab.TabBillsDrawer:SetMaterialToBill");

        if (recipeSelectionType == null || setMaterialToBillMethod == null)
        {
            Log.Warning("MPCompat :: Nice Bill Tab - could not find RecipeSelection or TabBillsDrawer:SetMaterialToBill, skipping");
            return;
        }

        recipeSelectionMaterialField = AccessTools.Field(recipeSelectionType, "material");
        if (recipeSelectionMaterialField == null)
        {
            Log.Warning("MPCompat :: Nice Bill Tab - could not find RecipeSelection:material, skipping");
            return;
        }

        MP.RegisterSyncMethod(typeof(NiceBillTab), nameof(SyncSetMaterialToBill));

        MpCompat.harmony.Patch(setMaterialToBillMethod,
            prefix: new HarmonyMethod(typeof(NiceBillTab), nameof(SetMaterialToBillPrefix)));
    }

    // SetMaterialToBill(RecipeSelection selection, RecipeDef recipe, Bill bill) - selection is a
    // per-tab UI object with no sensible sync worker, but the only field it reads is the chosen
    // material, so the prefix pulls that out and dispatches the two-line mutation (below) as a
    // synced method with plain, already-syncable arguments instead.
    private static bool SetMaterialToBillPrefix(object selection, RecipeDef recipe, Bill bill)
    {
        if (!MP.IsInMultiplayer)
            return true;

        var material = (ThingDef)recipeSelectionMaterialField.GetValue(selection);
        if (material != null)
            SyncSetMaterialToBill(bill, material);

        return false;
    }

    // Reimplements SetMaterialToBill's body against the bill directly, since the original method's
    // first parameter cannot be synced.
    private static void SyncSetMaterialToBill(Bill bill, ThingDef material)
    {
        var producedThingDef = bill.recipe.ProducedThingDef;
        if (producedThingDef == null || !producedThingDef.MadeFromStuff || bill.ingredientFilter == null)
            return;

        bill.ingredientFilter.SetDisallowAll(null, null);
        bill.ingredientFilter.SetAllow(material, true);
    }
}
