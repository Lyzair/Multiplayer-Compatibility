using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Periodic Bills</summary>
/// <remarks>
/// Adds a "periodic" bill repeat mode, holding the per-bill amount and interval in a
/// <c>GameComponent</c> keyed by the bill's unique load ID.
/// <para>
/// The mod's <c>Patch_FloatMenu</c> is a prefix on <c>BillRepeatModeUtility.MakeConfigFloatMenu</c>
/// that returns false and builds its own menu. Multiplayer syncs bill repeat mode by transpiling
/// that same vanilla method - it wraps the option list in a watch just before the FloatMenu is
/// shown - so skipping the body skips the wrap, and every option in the replacement menu writes
/// <c>Bill_Production.repeatMode</c> unsynced. That covers the three vanilla modes as well as the
/// mod's own, so with this mod loaded no bill's repeat mode syncs at all.
/// </para>
/// <para>
/// The periodic amount and interval are written from three more places - the mod's replacement for
/// <c>Bill_Production.DoConfigInterface</c>, its postfix on <c>Dialog_BillConfig.DoWindowContents</c>,
/// and the prefixes it puts on Nice Bill Tab's plus/minus buttons - straight into that saved
/// component. <c>ShouldDoNow</c> reads them, so a disagreement means the bill produces on one
/// client and not the other.
/// </para>
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3685837355"/>
[MpCompatFor("custom.periodicbills")]
public class PeriodicBills
{
    private static ISyncField syncAmountPerCycle;
    private static ISyncField syncIntervalDays;

    private static AccessTools.FieldRef<object, Bill_Production> dialogBillField;
    private static FastInvokeHandler getOrCreateData;
    private static MethodInfo componentCurrentGetter;

    // The bill whose data the currently open watch belongs to. PeriodicBillData carries no
    // back-reference to its bill, and the component's dictionary is keyed by load ID rather than by
    // the object, so the sync worker has no way to name the object it is asked to write. Every watch
    // here is opened and closed inside one of the mod's own draw methods, and Multiplayer flushes
    // the watched fields from WatchEnd, which is the finalizer below - so this is set for exactly as
    // long as the worker can be called, and none of the three methods calls another.
    private static Bill_Production watchedBill;

    public PeriodicBills(ModContentPack mod)
    {
        // Ordinals confirmed against the shipped assembly: Patch_FloatMenu:Prefix compiles to a
        // single <>c__DisplayClass0_0 capturing the bill, with <Prefix>b__0..3 in source order -
        // 0 RepeatCount, 1 TargetCount, 2 Forever, 3 the mod's own periodic mode. The "(NA)" option
        // the mod shows when the recipe cannot count products passes a null action and is not a
        // lambda, so it does not take an ordinal.
        MpCompat.RegisterLambdaDelegate("PeriodicBills.Patch_FloatMenu", "Prefix", 0, 1, 2, 3);

        var dataType = AccessTools.TypeByName("PeriodicBills.PeriodicBillData");
        var componentType = AccessTools.TypeByName("PeriodicBills.PeriodicBillsGameComponent");

        if (dataType == null || componentType == null)
        {
            Log.Warning("MPCompat :: Periodic Bills - could not find PeriodicBillData or PeriodicBillsGameComponent, the amount and interval will not be synced");
            return;
        }

        componentCurrentGetter = AccessTools.PropertyGetter(componentType, "Current");
        getOrCreateData = MethodInvoker.GetHandler(AccessTools.Method(componentType, "GetOrCreateData"));

        syncAmountPerCycle = MP.RegisterSyncField(dataType, "amountPerCycle");
        syncIntervalDays = MP.RegisterSyncField(dataType, "intervalDays");
        MP.RegisterSyncWorker<IExposable>(SyncPeriodicBillData, dataType);

        dialogBillField = AccessTools.FieldRefAccess<Bill_Production>(typeof(Dialog_BillConfig), "bill");

        WatchAround("PeriodicBills.Patch_DoConfigInterface:Prefix", nameof(PreBillInstance));
        WatchAround("PeriodicBills.Patch_BillConfigUI:Postfix", nameof(PreDialog));
        WatchAround("PeriodicBills.NiceBillsPatch:PlusPrefix", nameof(PreNiceBillsButton));
        WatchAround("PeriodicBills.NiceBillsPatch:MinusPrefix", nameof(PreNiceBillsButton));

        // Patch_ShouldDoNow.Prefix starts the next cycle (producedThisCycle = 0) when it finds the interval
        // over. The interface asks ShouldDoNow too (golem gizmos, bill drawing), so the drawing peer started
        // the cycle on its own; a unit finished before the simulation's own reset then counted from 0 there
        // and from the full amount elsewhere. In the interface it answers without writing.
        tryGetData = MethodInvoker.GetHandler(AccessTools.Method(componentType, "TryGetData"));
        amountPerCycleField = AccessTools.FieldRefAccess<int>(dataType, "amountPerCycle");
        intervalDaysField = AccessTools.FieldRefAccess<int>(dataType, "intervalDays");
        producedThisCycleField = AccessTools.FieldRefAccess<int>(dataType, "producedThisCycle");
        lastCycleCompletedTickField = AccessTools.FieldRefAccess<int>(dataType, "lastCycleCompletedTick");
        MpCompat.harmony.Patch(AccessTools.Method("PeriodicBills.Patch_ShouldDoNow:Prefix"),
            prefix: new HarmonyMethod(typeof(PeriodicBills), nameof(ReadOnlyShouldDoNowInInterface)));

        // GetOrCreateData stores a new entry in the saved billData; the bill config dialog (and the watch above)
        // ask for it every frame, so the drawing peer added entries the others made later (dictionary and save
        // order). In the interface a missing entry is handed out as a detached default: the sync fields watched
        // on it revert locally and apply through the worker, which resolves the real entry on every peer.
        dataTypeForDefault = dataType;
        MpCompat.harmony.Patch(AccessTools.Method(componentType, "GetOrCreateData"),
            prefix: new HarmonyMethod(typeof(PeriodicBills), nameof(NoInsertInInterface)));
    }

    private static System.Type dataTypeForDefault;

    private static bool NoInsertInInterface(object __instance, Bill bill, ref object __result)
    {
        if (!MP.InInterface || bill == null)
            return true;

        __result = tryGetData(__instance, bill) ?? System.Activator.CreateInstance(dataTypeForDefault);
        return false;
    }

    private static FastInvokeHandler tryGetData;
    private static AccessTools.FieldRef<object, int> amountPerCycleField;
    private static AccessTools.FieldRef<object, int> intervalDaysField;
    private static AccessTools.FieldRef<object, int> producedThisCycleField;
    private static AccessTools.FieldRef<object, int> lastCycleCompletedTickField;

    // Prefix on Patch_ShouldDoNow.Prefix(Bill_Production __instance, ref bool __result): __0 is the bill,
    // __1 the ShouldDoNow result, __result the mod prefix's own return (true = let vanilla run).
    private static bool ReadOnlyShouldDoNowInInterface(Bill_Production __0, ref bool __1, ref bool __result)
    {
        if (!MP.InInterface || __0 == null || __0.repeatMode?.defName != "PB_Periodic")
            return true;

        __result = false;
        __1 = false;
        if (__0.suspended)
            return false;

        var component = componentCurrentGetter.Invoke(null, null);
        if (component == null)
            return false;

        var data = tryGetData(component, __0);
        if (data == null)
        {
            // GetOrCreateData would create one with amountPerCycle 1 and producedThisCycle 0.
            __1 = true;
            return false;
        }

        var last = lastCycleCompletedTickField(data);
        __1 = producedThisCycleField(data) < amountPerCycleField(data)
              || last < 0
              || GenTicks.TicksGame >= last + intervalDaysField(data) * 60000;
        return false;
    }

    private static void WatchAround(string method, string prefixName)
    {
        var target = AccessTools.Method(method);

        if (target == null)
        {
            Log.Warning($"MPCompat :: Periodic Bills - could not find {method}, the amount and interval will not be synced there");
            return;
        }

        MpCompat.harmony.Patch(target,
            prefix: new HarmonyMethod(typeof(PeriodicBills), prefixName),
            finalizer: new HarmonyMethod(typeof(PeriodicBills), nameof(EndWatch)));
    }

    private static void BeginWatch(Bill_Production bill)
    {
        if (!MP.IsInMultiplayer || bill == null)
            return;

        var component = componentCurrentGetter.Invoke(null, null);

        if (component == null)
            return;

        watchedBill = bill;

        MP.WatchBegin();

        var data = getOrCreateData(component, bill);

        syncAmountPerCycle.Watch(data);
        syncIntervalDays.Watch(data);
    }

    private static void EndWatch()
    {
        if (!MP.IsInMultiplayer || watchedBill == null)
            return;

        MP.WatchEnd();
        watchedBill = null;
    }

    // The mod's patch methods are static: their first parameter is only *named* __instance, and Harmony 3 binds a
    // patch's __instance to the (null) instance of a static target - the argument has to come from __args. Neither
    // prefix may throw: an exception here escapes into the dialog's DoWindowContents every frame.

    // Prefix(Bill_Production __instance, Rect baseRect, Color baseColor)
    private static void PreBillInstance(object[] __args)
    {
        try
        {
            if (__args is { Length: > 0 } && __args[0] is Bill_Production bill)
                BeginWatch(bill);
        }
        catch (System.Exception e)
        {
            Log.ErrorOnce($"MPCompat :: Periodic Bills - bill watch failed: {e}", 0x50424901);
        }
    }

    // Postfix(Dialog_BillConfig __instance, Rect inRect)
    private static void PreDialog(object[] __args)
    {
        try
        {
            if (__args is { Length: > 0 } && __args[0] is Dialog_BillConfig dialog)
                BeginWatch(dialogBillField(dialog));
        }
        catch (System.Exception e)
        {
            Log.ErrorOnce($"MPCompat :: Periodic Bills - bill dialog watch failed: {e}", 0x50424902);
        }
    }

    // PlusPrefix(object[] __args) / MinusPrefix(object[] __args) - the mod takes Nice Bill Tab's
    // button arguments boxed because it does not know that mod's signature either, and finds the
    // bill by scanning them.
    private static void PreNiceBillsButton(object[] __args)
    {
        if (__args == null)
            return;

        foreach (var arg in __args)
            if (arg is Bill_Production bill)
            {
                BeginWatch(bill);
                return;
            }
    }

    private static void SyncPeriodicBillData(SyncWorker sync, ref IExposable data)
    {
        if (sync.isWriting)
        {
            sync.Write(watchedBill);
        }
        else
        {
            var bill = sync.Read<Bill_Production>();
            var component = componentCurrentGetter.Invoke(null, null);

            if (component != null && bill != null)
                data = (IExposable)getOrCreateData(component, bill);
        }
    }
}
