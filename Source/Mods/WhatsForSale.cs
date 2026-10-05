using System.Collections.Generic;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat;

/// <summary>What's For Sale? by kikohi</summary>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3203277064"/>
[MpCompatFor("kikohi.whatsforsale")]
public class WhatsForSale
{
    private static readonly Dictionary<Settlement, int> requestedAtFrame = new();

    public WhatsForSale(ModContentPack mod)
    {
        // The settlement gizmo's Dialog_ShowBuyable and the trade stock main tab both read
        // ITrader.Goods, which ends in Settlement_TraderTracker.StockListForReading. That getter
        // regenerates the stock (TraderStock ThingSetMaker: Rand, new thing ids, slave pawns)
        // whenever it is null or empty - the normal state between restocks. Opening either
        // window would generate a settlement's stock on the viewing client only.
        //
        // In the interface the getter now returns an empty list and asks every client to
        // generate the stock through a synced call instead. The dialog is re-cached once the stock
        // arrives; the main tab shows it after a reopen or its Reset button (it rebuilds in PreOpen
        // while its cache is empty).
        MpCompat.harmony.Patch(AccessTools.PropertyGetter(typeof(Settlement_TraderTracker), nameof(Settlement_TraderTracker.StockListForReading)),
            prefix: new HarmonyMethod(typeof(WhatsForSale), nameof(PreStockListForReading)));
        MP.RegisterSyncMethod(typeof(WhatsForSale), nameof(SyncedGenerateStock));

        var dialog = AccessTools.TypeByName("WDYS.Dialog_ShowBuyable");
        if (dialog == null)
        {
            Log.Warning("MPCompat :: What's For Sale - could not find type WDYS.Dialog_ShowBuyable, its window stays empty until reopened");
            return;
        }

        cachedTradeablesField = AccessTools.FieldRefAccess<List<Tradeable>>(dialog, "cachedTradeables");
        dialogTraderField = AccessTools.FieldRefAccess<ITrader>(dialog, "trader");
        // Reflection, not MethodDelegate: an open delegate over object cannot bind an instance method of a type
        // unknown at compile time ("method arguments are incompatible"). Called once per opened dialog.
        cacheTradeablesMethod = AccessTools.DeclaredMethod(dialog, "CacheTradeables");
        MpCompat.harmony.Patch(AccessTools.DeclaredMethod(dialog, "DoWindowContents"),
            prefix: new HarmonyMethod(typeof(WhatsForSale), nameof(PreDialogContents)));
    }

    private static AccessTools.FieldRef<object, List<Tradeable>> cachedTradeablesField;
    private static AccessTools.FieldRef<object, ITrader> dialogTraderField;
    private static System.Reflection.MethodInfo cacheTradeablesMethod;

    private static bool PreStockListForReading(Settlement_TraderTracker __instance, ref List<Thing> __result)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface)
            return true;
        if (__instance.stock != null && __instance.stock.Count > 0)
            return true;

        // One request per settlement until it has executed, or a few seconds have passed for a
        // trader whose generated stock is empty.
        var settlement = __instance.settlement;
        if (!requestedAtFrame.TryGetValue(settlement, out var frame) || Time.frameCount - frame > 300)
        {
            requestedAtFrame[settlement] = Time.frameCount;
            SyncedGenerateStock(settlement);
        }

        __result = [];
        return false;
    }

    private static void SyncedGenerateStock(Settlement settlement)
    {
        requestedAtFrame.Remove(settlement);
        _ = settlement?.trader?.StockListForReading;
    }

    private static void PreDialogContents(Window __instance)
    {
        if (!MP.IsInMultiplayer || cachedTradeablesField(__instance).Count > 0)
            return;
        if (dialogTraderField(__instance) is Settlement { trader.stock.Count: > 0 })
            cacheTradeablesMethod.Invoke(__instance, null);
    }
}
