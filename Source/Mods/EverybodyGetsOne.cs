using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Everybody Gets One - Continued by MemeGoddess</summary>
/// <see href="https://github.com/MemeGoddess/RimWorld-EverybodyGetsOne"/>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3530806680"/>
[MpCompatFor("memegoddess.everybodygetsone")]
public class EverybodyGetsOne
{
    // Everybody Gets One
    private static Type worldCompType;
    private static AccessTools.FieldRef<object, IDictionary> billPersonCountersField;
    private static FastInvokeHandler makePersonCounterMethod;
    private static Type querySearchType;
    private static AccessTools.FieldRef<object, bool> querySearchChangedSinceRemakeField;
    private static FastInvokeHandler setSearchMapMethod;
    private static FastInvokeHandler setPersonCounterMethod;
    private static Type personCounterEditorType;
    private static AccessTools.FieldRef<object> clipboardField;

    // TD Find Lib
    private static AccessTools.FieldRef<object, object> queryDrawerFilterField;
    private static AccessTools.FieldRef<object, bool> queryHolderChangedField;
    private static AccessTools.FieldRef<object, object> querySearchParametersField;
    private static FieldInfo searchParametersMapTypeField;
    private static AccessTools.FieldRef<object, List<Map>> searchParametersMapsField;
    private static FastInvokeHandler cloneInactiveMethod;
    private static FastInvokeHandler cloneForUseMethod;
    private static FastInvokeHandler saveAsStringMethod;
    private static FastInvokeHandler loadFromStringMethod;

    // Person counters open in an editor in MP: the working copy -> the bill it belongs to.
    private static readonly ConditionalWeakTable<object, Bill_Production> editedCounters = new();

    // Stored person counter -> the interface's own copy of it (see PreGetPersonCounter).
    private static readonly ConditionalWeakTable<object, object> interfaceCounters = new();

    public EverybodyGetsOne(ModContentPack mod)
    {
        var type = AccessTools.TypeByName("Everybody_Gets_One.PersonCountWorldComp");
        var getPersonCounter = type == null ? null : AccessTools.DeclaredMethod(type, "GetPersonCounter");
        var openPersonCounter = type == null ? null : AccessTools.DeclaredMethod(type, "OpenPersonCounter");
        var makePersonCounter = type == null ? null : AccessTools.DeclaredMethod(type, "MakePersonCounter");

        if (getPersonCounter == null || openPersonCounter == null || makePersonCounter == null)
        {
            Log.Warning("MPCompat :: Everybody Gets One - could not find PersonCountWorldComp methods, skipping");
            return;
        }

        worldCompType = type;
        billPersonCountersField = AccessTools.FieldRefAccess<IDictionary>(type, "billPersonCounters");
        makePersonCounterMethod = MethodInvoker.GetHandler(makePersonCounter);

        InitCounterEditing(type, openPersonCounter);

        // GetPersonCounter creates and stores a bill's person counter on first request. It is
        // reached from bill labels and dialogs as well as from Bill_Production.ShouldDoNow, so
        // drawing a bill on one client wrote a new counter into saved world state on that client
        // only. From the interface, hand out an unstored counter instead; simulation creates the
        // stored one on every client at the same point.
        // A stored counter is not handed to the interface either: CountFor and CountProducts call
        // QuerySearch.RemakeList, which caches its result per TicksGame (lastRemakeTick). The bill
        // tab and config dialog run at the world clock, which under async time can be ahead of
        // the bill's map clock; a label drawn on one peer then filled the cache with that frame's
        // result, and ShouldDoNow on that peer's map tick skipped its own search and read it
        // (another peer, without the tab open, searched in the tick). The interface gets its own
        // copy of the stored counter instead, so simulation always reads a result it made itself.
        // In simulation, a "current map" counter (saved before MP-Compat converted those on edit,
        // or from a single-player game) searched Find.CurrentMap, each player's own view; it is
        // pointed at the bill's map, as MapsFor does on edit.
        querySearchType = AccessTools.TypeByName("TD_Find_Lib.QuerySearch");
        var setSearchMap = querySearchType == null ? null : AccessTools.DeclaredMethod(querySearchType, "SetSearchMap", [typeof(Map), typeof(bool)]);
        if (cloneForUseMethod == null || setSearchMap == null || AccessTools.DeclaredField(querySearchType, "changedSinceRemake") == null)
        {
            // Without the TD Find Lib members, keep the unstored-counter half only.
            Log.Error("MPCompat :: Everybody Gets One - could not find TD Find Lib QuerySearch members, person counter labels can steer production on the peer showing them");
        }
        else
        {
            setSearchMapMethod = MethodInvoker.GetHandler(setSearchMap);
            querySearchChangedSinceRemakeField = AccessTools.FieldRefAccess<bool>(querySearchType, "changedSinceRemake");
            MpCompat.harmony.Patch(getPersonCounter,
                postfix: new HarmonyMethod(typeof(EverybodyGetsOne), nameof(PostGetPersonCounter)));
        }

        MpCompat.harmony.Patch(getPersonCounter,
            prefix: new HarmonyMethod(typeof(EverybodyGetsOne), nameof(PreGetPersonCounter)));
    }

    private static void InitCounterEditing(Type worldCompType, MethodInfo openPersonCounter)
    {
        // The person counter editor (a TD Find Lib SearchEditorRevertableWindow) edited the bill's
        // stored QuerySearch in place - list type, queries, maps, match-all, name, and
        // Import/Receive/Ctrl+V replace its queries. That counter feeds Bill_Production.ShouldDoNow,
        // so an edit changed production on the editing peer only. In MP the editor works on a copy
        // and the kept result goes out as one synced replace (the query scribed to a string with
        // TD Find Lib's own clipboard format, the searched maps alongside, as Map references do not
        // survive that format). Only editors opened through OpenPersonCounter are affected; other
        // TD Find Lib query windows stay local.
        const string what = "editing a bill's person counter will not be synced";

        var setPersonCounter = AccessTools.DeclaredMethod(worldCompType, "SetPersonCounter");
        personCounterEditorType = AccessTools.TypeByName("Everybody_Gets_One.PersonCounterEditor");
        var revertableWindowType = AccessTools.TypeByName("TD_Find_Lib.SearchEditorRevertableWindow");
        var queryDrawerWindowType = AccessTools.TypeByName("TD_Find_Lib.QueryDrawerWindow");
        var queryHolderType = AccessTools.TypeByName("TD_Find_Lib.QueryHolder");
        var querySearchType = AccessTools.TypeByName("TD_Find_Lib.QuerySearch");
        var searchParametersType = AccessTools.TypeByName("TD_Find_Lib.SearchParameters");
        var scribeXmlType = AccessTools.TypeByName("TD_Find_Lib.ScribeXmlFromString");
        var postClose = revertableWindowType == null ? null : AccessTools.DeclaredMethod(revertableWindowType, "PostClose");
        var cloneInactive = querySearchType == null ? null : AccessTools.DeclaredMethod(querySearchType, "CloneInactive");
        var cloneForUse = querySearchType == null ? null : AccessTools.DeclaredMethod(querySearchType, "CloneForUse");
        var saveAsString = scribeXmlType == null ? null : AccessTools.DeclaredMethod(scribeXmlType, "SaveAsString");
        var loadFromString = scribeXmlType == null ? null : AccessTools.DeclaredMethod(scribeXmlType, "LoadFromString");

        if (setPersonCounter == null || personCounterEditorType == null || postClose == null || queryDrawerWindowType == null ||
            queryHolderType == null || searchParametersType == null || cloneInactive == null || cloneForUse == null ||
            saveAsString == null || loadFromString == null || AccessTools.DeclaredField(searchParametersType, "mapType") == null)
        {
            Log.Error($"MPCompat :: Everybody Gets One - could not find the person counter editor or TD Find Lib query members, {what}");
            return;
        }

        setPersonCounterMethod = MethodInvoker.GetHandler(setPersonCounter);
        queryDrawerFilterField = AccessTools.FieldRefAccess<object>(queryDrawerWindowType, "filter");
        queryHolderChangedField = AccessTools.FieldRefAccess<bool>(queryHolderType, "changed");
        querySearchParametersField = AccessTools.FieldRefAccess<object>(querySearchType, "parameters");
        searchParametersMapTypeField = AccessTools.DeclaredField(searchParametersType, "mapType");
        searchParametersMapsField = AccessTools.FieldRefAccess<List<Map>>(searchParametersType, "searchMaps");
        cloneInactiveMethod = MethodInvoker.GetHandler(cloneInactive);
        cloneForUseMethod = MethodInvoker.GetHandler(cloneForUse);
        saveAsStringMethod = MethodInvoker.GetHandler(saveAsString);
        loadFromStringMethod = MethodInvoker.GetHandler(loadFromString.MakeGenericMethod(querySearchType));

        MP.RegisterSyncMethod(typeof(EverybodyGetsOne), nameof(SyncedSetPersonCounter));
        MpCompat.harmony.Patch(openPersonCounter,
            prefix: new HarmonyMethod(typeof(EverybodyGetsOne), nameof(PreOpenPersonCounter)));
        MpCompat.harmony.Patch(postClose,
            prefix: new HarmonyMethod(typeof(EverybodyGetsOne), nameof(PreEditorPostClose)));

        // Pasting a bill (ITab_Bills.FillTab, transpiled to CounterClipboardPaste.AddBillAndPasteCounter)
        // also pastes the copied bill's counter. Multiplayer syncs the BillStack.AddBill call, but the
        // counter was then set locally for the interface-side clone, which no peer's bill stack holds.
        // Send bill and counter together instead.
        var clipboardPasteType = AccessTools.TypeByName("Everybody_Gets_One.CounterClipboardPaste");
        var clipboardType = AccessTools.TypeByName("Everybody_Gets_One.CounterClipboard");
        var addBillAndPasteCounter = clipboardPasteType == null ? null : AccessTools.DeclaredMethod(clipboardPasteType, "AddBillAndPasteCounter");
        var clipboard = clipboardType == null ? null : AccessTools.DeclaredField(clipboardType, "Clipboard");
        if (addBillAndPasteCounter == null || clipboard == null)
        {
            Log.Error("MPCompat :: Everybody Gets One - could not find CounterClipboardPaste.AddBillAndPasteCounter/CounterClipboard.Clipboard, a pasted bill will not get its person counter");
            return;
        }

        clipboardField = AccessTools.StaticFieldRefAccess<object>(clipboard);
        MP.RegisterSyncMethod(typeof(EverybodyGetsOne), nameof(SyncedAddBillWithCounter)).ExposeParameter(1);
        MpCompat.harmony.Patch(addBillAndPasteCounter,
            prefix: new HarmonyMethod(typeof(EverybodyGetsOne), nameof(PreAddBillAndPasteCounter)));
    }

    private static bool PreGetPersonCounter(object __instance, Bill_Production bill, ref object __result)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface || bill == null)
            return true;

        var stored = billPersonCountersField(__instance)[bill];
        if (stored == null)
        {
            __result = makePersonCounterMethod(__instance, bill);
            return false;
        }

        if (setSearchMapMethod == null)
            return true;

        __result = InterfaceCounterFor(bill, stored);
        return false;
    }

    // The interface's copy of a stored counter, remade when a searched map is gone (the stored
    // counter dropped it in simulation, BillOrphaner/OrphanBills). Replacing the stored counter
    // (SetPersonCounter after an edit) gives it a new copy, as the key changes.
    private static object InterfaceCounterFor(Bill_Production bill, object stored)
    {
        if (interfaceCounters.TryGetValue(stored, out var copy))
        {
            var maps = searchParametersMapsField(querySearchParametersField(copy));
            if (maps.All(m => m != null && Find.Maps.Contains(m)))
                return copy;
            interfaceCounters.Remove(stored);
        }

        copy = cloneForUseMethod(stored, MapsFor(bill, stored), null);
        interfaceCounters.Add(stored, copy);
        return copy;
    }

    private static void PostGetPersonCounter(Bill_Production bill, object __result)
    {
        if (!MP.IsInMultiplayer || MP.InInterface || __result == null || bill?.Map == null)
            return;
        if (Convert.ToInt32(searchParametersMapTypeField.GetValue(querySearchParametersField(__result))) != 0) // SearchMapType.CurMap
            return;

        setSearchMapMethod(__result, bill.Map, false);
        querySearchChangedSinceRemakeField(__result) = true;
    }

    private static bool PreOpenPersonCounter(object __instance, Bill_Production bill)
    {
        if (!MP.IsInMultiplayer || bill == null)
            return true;

        // Edit a copy of the stored counter (or of a fresh default one, which is stored only once
        // the edit is kept), bound to the same maps.
        var stored = billPersonCountersField(__instance)[bill];
        var workingCopy = stored == null
            ? makePersonCounterMethod(__instance, bill)
            : cloneForUseMethod(stored, MapsFor(bill, stored), null);

        editedCounters.Add(workingCopy, bill);
        Find.WindowStack.Add((Window)Activator.CreateInstance(personCounterEditorType, workingCopy));
        return false;
    }

    private static bool PreEditorPostClose(Window __instance)
    {
        if (!MP.IsInMultiplayer)
            return true;

        var workingCopy = queryDrawerFilterField(__instance);
        if (workingCopy == null || !editedCounters.TryGetValue(workingCopy, out var bill))
            return true;

        if (!queryHolderChangedField(workingCopy))
            return false;

        // Same choice as SearchEditorRevertableWindow.PostClose: "No" reverts (here: drops the copy),
        // Confirm, Enter and Escape keep the changes (there: leave them in place, here: send them).
        var sent = false;
        void Keep()
        {
            if (sent)
                return;
            sent = true;
            queryHolderChangedField(workingCopy) = false;
            SendPersonCounter(bill, workingCopy);
        }

        Find.WindowStack.Add(new Dialog_MessageBox(
            (string)null,
            "Confirm".Translate(), Keep,
            "No".Translate(), null,
            "TD.KeepChanges".Translate(),
            true, Keep, Keep));
        return false;
    }

    private static void SendPersonCounter(Bill_Production bill, object search)
    {
        // CloneInactive drops the searched maps (scribed as references, which a string cannot carry)
        // and keeps the map type; the maps go as a separate argument.
        var xml = (string)saveAsStringMethod(null, cloneInactiveMethod(search, [null]));
        var maps = new List<Map>(searchParametersMapsField(querySearchParametersField(search)));
        SyncedSetPersonCounter(bill, xml, maps);
    }

    private static void SyncedSetPersonCounter(Bill_Production bill, string xml, List<Map> maps)
    {
        if (bill == null || bill.DeletedOrDereferenced || xml == null)
            return;

        var search = LoadCounter(bill, xml, maps);
        if (search != null)
            setPersonCounterMethod(Find.World.GetComponent(worldCompType), bill, search);
    }

    private static bool PreAddBillAndPasteCounter(BillStack stack, Bill bill)
    {
        if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !MP.InInterface)
            return true;
        if (clipboardField() is not { } clip || bill is not Bill_Production)
            return true;

        SyncedAddBillWithCounter(stack, bill, (string)saveAsStringMethod(null, clip));
        return false;
    }

    private static void SyncedAddBillWithCounter(BillStack stack, Bill bill, string xml)
    {
        if (stack == null || bill == null)
            return;

        // Multiplayer's BillStack.AddBill prefix gives the interface-made clone a real id here.
        stack.AddBill(bill);

        if (bill is Bill_Production billProduction && xml != null)
        {
            // As the mod: the pasted counter searches the bill's map.
            var search = LoadCounter(billProduction, xml, [billProduction.Map]);
            if (search != null)
                setPersonCounterMethod(Find.World.GetComponent(worldCompType), billProduction, search);
        }
    }

    // Loads a scribed counter as an active QuerySearch (CloneForUse also runs the first search).
    private static object LoadCounter(Bill_Production bill, string xml, List<Map> maps)
    {
        var loaded = loadFromStringMethod(null, xml, Array.Empty<object>());
        if (loaded == null)
        {
            Log.Error($"MPCompat :: Everybody Gets One - could not load the person counter for {bill}, keeping the old one");
            return null;
        }

        maps = maps?.Where(m => m != null && Find.Maps.Contains(m)).ToList();
        return cloneForUseMethod(loaded, MapsFor(bill, loaded, maps), null);
    }

    // The map list to pass to QuerySearch.CloneForUse: null keeps the search's own map setting.
    // "Current map" searches the bill's map instead - in MP the current map is each player's own
    // view, so ShouldDoNow would count different people on every peer. A chosen-maps search
    // without maps gets the bill's map, like GetPersonCounter (CloneForUse would take the
    // current map).
    private static List<Map> MapsFor(Bill_Production bill, object search, List<Map> maps = null)
    {
        var parameters = querySearchParametersField(search);
        maps ??= searchParametersMapsField(parameters);

        switch (Convert.ToInt32(searchParametersMapTypeField.GetValue(parameters)))
        {
            case 0: // SearchMapType.CurMap
                return bill.Map == null ? null : [bill.Map];
            case 2: // SearchMapType.ChosenMaps
                if (maps.Count > 0)
                    return new List<Map>(maps);
                return bill.Map == null ? null : [bill.Map];
            default: // SearchMapType.AllMaps
                return null;
        }
    }
}
