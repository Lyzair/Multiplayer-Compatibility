using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    // Better Workbench Management (falconne.bwm)
    // <see href="https://github.com/Falconne/ImprovedWorkbenches"/>
    //
    // Root cause: two custom WorldComponents (ExtendedBillDataStorage - per-bill custom name /
    // "count away" toggle / output filter / bill-link sets; WorktableRestrictionDataStorage -
    // per-worktable pawn restriction default) get mutated directly from Dialog_BillConfig UI
    // code with zero MP awareness. See Docs/mods/ImprovedWorkbenches.md for the full writeup
    // of each entry point. Three real gaps fixed here:
    //   1. Paste bill (button in BillConfig_DoWindowContents_Patch.DrawFilters) -
    //      BillCopyPaste.DoPasteInto mirrors ExtendedBillData and registers bill links, purely
    //      client-local. Its source (_copiedBills, an un-synced per-client "clipboard", same
    //      idea as SmartMedicineContinued's copiedPawn) has to be carried explicitly through
    //      the synced call so every client pastes the bill the initiator actually had copied.
    //   2. Unlink button - ExtendedBillDataStorage.RemoveBillFromLinkSets, a real bound method
    //      on a WorldComponent (MP already has a generic SyncWorker for any WorldComponent
    //      subtype) taking a Bill_Production (also natively syncable) - registered directly,
    //      no wrapper needed.
    //   3. The two ref-bool checkboxes (ExtendedBillData.CountAway, WorktableRestrictionData
    //      .isRestricted) - raw `ref` field writes inside DrawFilters, no setter method to
    //      hook. Wrapped with a before/after diff (same technique as SmartMedicineContinued's
    //      PreSetStockCount) rather than MP.RegisterSyncField, since neither ExtendedBillData
    //      nor WorktableRestrictionData has a natural SyncWorker (they're plain dictionary
    //      values, not Things/Defs) - routing the diffed value through a synced setter keyed by
    //      the owning Bill_Production/Building_WorkTable avoids needing one.
    [MpCompatFor("falconne.bwm")]
    public class ImprovedWorkbenches
    {
        private static MethodInfo getOrCreateExtendedDataMethod;
        private static MethodInfo getWorktableRestrictionDataMethod;
        private static AccessTools.FieldRef<object, bool> countAwayField;
        private static AccessTools.FieldRef<object, bool> isRestrictedField;
        private static FieldInfo billField;

        private static System.Type extendedBillDataStorageType;
        private static System.Type worktableRestrictionDataStorageType;

        private static object billCopyPasteHandler;
        private static AccessTools.FieldRef<object, List<Bill_Production>> copiedBillsField;
        private static MethodInfo doPasteIntoWorkTableMethod;
        private static MethodInfo doPasteIntoBillMethod;

        // Per-frame diff state for the two checkboxes - DrawFilters only runs while a single
        // Dialog_BillConfig is open, so a couple of statics are enough (matches the
        // single-window-at-a-time assumption the mod itself makes).
        private static Bill_Production watchedBill;
        private static Building_WorkTable watchedWorkTable;
        private static bool oldCountAway;
        private static bool oldIsRestricted;

        public ImprovedWorkbenches(ModContentPack mod)
        {
            // Main.Instance (needed below for BillCopyPasteHandler) is only set once
            // ImprovedWorkbenches's own Mod-subclass constructor runs - not guaranteed yet at
            // this point, since [MpCompatFor] constructors run from Multiplayer-Compatibility's
            // own Mod-subclass constructor, whose timing relative to other mods' Mod-subclass
            // constructors depends on modlist order. Confirmed live: this threw
            // TargetException ("Non-static field requires a target") when Multiplayer
            // Compatibility loaded before Better Workbench Management. Defer to after the
            // startup long event, same fix as AdaptiveStorageFramework.cs.
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            // BillStack_Delete_Detour.Prefix drops the bill's ExtendedBillData (and the local clipboard
            // entry) before MP's sync intercept in the synced BillStack.Delete, i.e. on the issuer only
            // and in interface - permanently if the delete command never executes. Skip it in interface
            // and let the original run; the prefix then runs on every peer when the delete executes.
            PatchingUtilities.PatchCancelInInterfaceSetResultToTrue("ImprovedWorkbenches.BillStack_Delete_Detour:Prefix");

            var storageType = AccessTools.TypeByName("ImprovedWorkbenches.ExtendedBillDataStorage");
            var restrictionStorageType = AccessTools.TypeByName("ImprovedWorkbenches.WorktableRestrictionDataStorage");
            var extendedDataType = AccessTools.TypeByName("ImprovedWorkbenches.ExtendedBillData");
            var restrictionDataType = AccessTools.TypeByName("ImprovedWorkbenches.WorktableRestrictionData");
            var mainType = AccessTools.TypeByName("ImprovedWorkbenches.Main");
            var billCopyPasteType = AccessTools.TypeByName("ImprovedWorkbenches.BillCopyPaste");
            var billConfigPatchType = AccessTools.TypeByName("ImprovedWorkbenches.BillConfig_DoWindowContents_Patch");

            if (storageType == null || restrictionStorageType == null || extendedDataType == null ||
                restrictionDataType == null || mainType == null || billCopyPasteType == null ||
                billConfigPatchType == null)
            {
                Log.Warning("MPCompat :: ImprovedWorkbenches - could not resolve core types, skipping patch");
                return;
            }

            // 1. Unlink button - real bound method, WorldComponent target and Bill_Production
            // param are both natively syncable, no wrapper needed.
            MP.RegisterSyncMethod(storageType, "RemoveBillFromLinkSets");

            // 2. Paste - cancel the mod's own paste methods in interface context and re-issue
            // as a synced call carrying the initiator's currently-copied bill(s) explicitly.
            var instanceGetter = AccessTools.PropertyGetter(mainType, "Instance");
            var mainInstance = instanceGetter.Invoke(null, null);
            billCopyPasteHandler = AccessTools.Field(mainType, "BillCopyPasteHandler").GetValue(mainInstance);
            copiedBillsField = AccessTools.FieldRefAccess<List<Bill_Production>>(billCopyPasteType, "_copiedBills");
            doPasteIntoWorkTableMethod = AccessTools.Method(billCopyPasteType, "DoPasteInto",
                new[] { typeof(Building_WorkTable), typeof(bool) });
            doPasteIntoBillMethod = AccessTools.Method(billCopyPasteType, "DoPasteInto",
                new[] { typeof(Bill_Production) });

            MP.RegisterSyncMethod(typeof(ImprovedWorkbenches), nameof(SyncedPasteIntoWorkTable));
            MP.RegisterSyncMethod(typeof(ImprovedWorkbenches), nameof(SyncedPasteIntoBill));

            MpCompat.harmony.Patch(doPasteIntoWorkTableMethod,
                prefix: new HarmonyMethod(typeof(ImprovedWorkbenches), nameof(PrePasteIntoWorkTable)));
            MpCompat.harmony.Patch(doPasteIntoBillMethod,
                prefix: new HarmonyMethod(typeof(ImprovedWorkbenches), nameof(PrePasteIntoBill)));

            // 3. CountAway / isRestricted checkboxes - diff before/after DrawFilters runs and
            // resync on change, keyed by the owning bill/worktable rather than the mod's own
            // (non-syncable) data objects.
            getOrCreateExtendedDataMethod = AccessTools.Method(storageType, "GetOrCreateExtendedDataFor",
                new[] { typeof(Bill_Production) });
            getWorktableRestrictionDataMethod = AccessTools.Method(restrictionStorageType,
                "GetWorktableRestrictionData", new[] { typeof(int) });
            countAwayField = AccessTools.FieldRefAccess<bool>(extendedDataType, "CountAway");
            isRestrictedField = AccessTools.FieldRefAccess<bool>(restrictionDataType, "isRestricted");
            billField = AccessTools.Field(typeof(Dialog_BillConfig), "bill");

            // Resolved lazily (below) rather than cached now - the world doesn't exist yet at
            // mod-load time (this constructor runs once, on startup, before any game/world).
            extendedBillDataStorageType = storageType;
            worktableRestrictionDataStorageType = restrictionStorageType;

            MP.RegisterSyncMethod(typeof(ImprovedWorkbenches), nameof(SyncedSetCountAway));
            MP.RegisterSyncMethod(typeof(ImprovedWorkbenches), nameof(SyncedSetIsRestricted));

            var drawFiltersMethod = AccessTools.Method(billConfigPatchType, "DrawFilters");
            MpCompat.harmony.Patch(drawFiltersMethod,
                prefix: new HarmonyMethod(typeof(ImprovedWorkbenches), nameof(PreDrawFilters)),
                postfix: new HarmonyMethod(typeof(ImprovedWorkbenches), nameof(PostDrawFilters)));
        }

        private static object ExtendedBillDataStorageInstance => Find.World?.GetComponent(extendedBillDataStorageType);
        private static object WorktableRestrictionDataStorageInstance => Find.World?.GetComponent(worktableRestrictionDataStorageType);

        // --- Paste ---

        private static bool PrePasteIntoWorkTable(Building_WorkTable workTable, bool link)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            SyncedPasteIntoWorkTable(workTable, link, new List<Bill_Production>(copiedBillsField(billCopyPasteHandler)));
            return false;
        }

        private static void SyncedPasteIntoWorkTable(Building_WorkTable workTable, bool link, List<Bill_Production> copiedBills)
        {
            var original = copiedBillsField(billCopyPasteHandler);
            copiedBillsField(billCopyPasteHandler) = copiedBills;
            doPasteIntoWorkTableMethod.Invoke(billCopyPasteHandler, new object[] { workTable, link });
            copiedBillsField(billCopyPasteHandler) = original;
        }

        private static bool PrePasteIntoBill(Bill_Production targetBill)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            SyncedPasteIntoBill(targetBill, new List<Bill_Production>(copiedBillsField(billCopyPasteHandler)));
            return false;
        }

        private static void SyncedPasteIntoBill(Bill_Production targetBill, List<Bill_Production> copiedBills)
        {
            var original = copiedBillsField(billCopyPasteHandler);
            copiedBillsField(billCopyPasteHandler) = copiedBills;
            doPasteIntoBillMethod.Invoke(billCopyPasteHandler, new object[] { targetBill });
            copiedBillsField(billCopyPasteHandler) = original;
        }

        // --- CountAway / isRestricted ---

        private static void PreDrawFilters(Dialog_BillConfig __instance)
        {
            watchedBill = billField.GetValue(__instance) as Bill_Production;
            watchedWorkTable = Find.Selector?.SingleSelectedThing as Building_WorkTable;

            if (watchedBill != null)
            {
                var extendedData = getOrCreateExtendedDataMethod.Invoke(ExtendedBillDataStorageInstance, new object[] { watchedBill });
                oldCountAway = countAwayField(extendedData);
            }

            if (watchedWorkTable != null)
            {
                var restrictionData = getWorktableRestrictionDataMethod.Invoke(WorktableRestrictionDataStorageInstance,
                    new object[] { watchedWorkTable.thingIDNumber });
                oldIsRestricted = isRestrictedField(restrictionData);
            }
        }

        private static void PostDrawFilters()
        {
            if (!MP.IsInMultiplayer)
                return;

            if (watchedBill != null)
            {
                var extendedData = getOrCreateExtendedDataMethod.Invoke(ExtendedBillDataStorageInstance, new object[] { watchedBill });
                var newCountAway = countAwayField(extendedData);
                if (newCountAway != oldCountAway)
                    SyncedSetCountAway(watchedBill, newCountAway);
            }

            if (watchedWorkTable != null)
            {
                var restrictionData = getWorktableRestrictionDataMethod.Invoke(WorktableRestrictionDataStorageInstance,
                    new object[] { watchedWorkTable.thingIDNumber });
                var newIsRestricted = isRestrictedField(restrictionData);
                if (newIsRestricted != oldIsRestricted)
                    SyncedSetIsRestricted(watchedWorkTable, newIsRestricted);
            }
        }

        private static void SyncedSetCountAway(Bill_Production bill, bool value)
        {
            var extendedData = getOrCreateExtendedDataMethod.Invoke(ExtendedBillDataStorageInstance, new object[] { bill });
            countAwayField(extendedData) = value;
        }

        private static void SyncedSetIsRestricted(Building_WorkTable workTable, bool value)
        {
            var restrictionData = getWorktableRestrictionDataMethod.Invoke(WorktableRestrictionDataStorageInstance,
                new object[] { workTable.thingIDNumber });
            isRestrictedField(restrictionData) = value;
        }
    }
}
