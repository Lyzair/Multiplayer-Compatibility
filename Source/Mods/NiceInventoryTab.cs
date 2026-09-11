using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Nice Inventory Tab by Andromeda</summary>
/// <remarks>
/// Replacement gear/inventory tab. Every button in it (<c>CommandUtility</c>, plus the paper-doll
/// float menus in <c>ApparelGridSlot</c>/<c>EquippedItem</c>) mutates a pawn's apparel, equipment or
/// inventory container straight out of the click handler, with no sync layer of its own - matching
/// the community reports of drop/wear/force-toggle desyncs against this mod.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3609897594"/>
[MpCompatFor("andromeda.niceinventorytab")]
public class NiceInventoryTab
{
    public NiceInventoryTab(ModContentPack mod)
    {
        // CommandWear builds a Wear job and starts it directly with Pawn_JobTracker.StartJob, which
        // is not itself a sync command - only TryTakeOrderedJob is. CommandWearFromInventory and
        // CommandRemoveToInventory already go through TryTakeOrderedJob further down and so are
        // already synced; CommandWear is the one gap in the job-based paths.
        TrySyncMethod("NiceInventoryTab.CommandUtility:CommandWear");

        // CommandDrop routes apparel/equipment drops through a job (synced via TryTakeOrderedJob),
        // but anything else - carried food and other loose inventory items - falls through to
        // pawn.inventory.innerContainer.TryDrop called directly from the tab, matching the reported
        // "dropping food causes a desync".
        TrySyncMethod("NiceInventoryTab.CommandUtility:CommandDrop");

        // Both swap a weapon between equipment and the inventory container with no job at all -
        // pawn.equipment.AddEquipment/TryTransferEquipmentToContainer called straight from the
        // sidearm float menu.
        TrySyncMethod("NiceInventoryTab.CommandUtility:CommandEquipWeaponFromInventory");
        TrySyncMethod("NiceInventoryTab.CommandUtility:CommandMoveWeaponToInventory");

        // The force-wear toggle (paper doll float menu in both ApparelGridSlot and EquippedItem)
        // calls vanilla's OutfitForcedHandler.SetForced directly. MP core syncs
        // OutfitForcedHandler.Reset but not SetForced, so this mod's own force-toggle menu option
        // never leaves the clicking client - matching the reported "changing if armor/clothing is
        // forced or not doesn't get synced".
        var setForced = AccessTools.Method(typeof(OutfitForcedHandler), nameof(OutfitForcedHandler.SetForced));
        if (setForced != null)
            MP.RegisterSyncMethod(setForced);
        else
            Log.Warning("MPCompat :: Nice Inventory Tab - could not find OutfitForcedHandler:SetForced, skipping");
    }

    private static void TrySyncMethod(string methodName)
    {
        var method = AccessTools.Method(methodName);

        if (method == null)
        {
            Log.Warning($"MPCompat :: Nice Inventory Tab - could not find {methodName}, skipping");
            return;
        }

        MP.RegisterSyncMethod(method);
    }
}
