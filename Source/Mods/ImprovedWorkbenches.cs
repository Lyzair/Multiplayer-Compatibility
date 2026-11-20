using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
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
    // of each entry point. Real gaps fixed here:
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
    //   4. Custom output filter (Dialog_ThingFilter OK) - committed through a synced call carrying the bill and
    //      the allowed ThingDefs (ISSUES #322).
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

            // 4. Custom output filter (sync-lint ui-write, ISSUES #322) - Dialog_ThingFilter's OK button commits the
            // edited copy into ExtendedBillData.ProductAdditionalFilter (null when empty, assigned when unset,
            // CopyAllowancesFrom otherwise) on the clicking peer only, and the RecipeWorkerCounter.CountProducts
            // postfix reads it in simulation ("do until X" bills). In MP the commit goes out as one synced call
            // carrying the bill and the allowed ThingDefs.
            var thingFilterDialogType = AccessTools.TypeByName("ImprovedWorkbenches.Dialog_ThingFilter");
            var thingFilterDialogDraw = thingFilterDialogType == null ? null : AccessTools.DeclaredMethod(thingFilterDialogType, "DoWindowContents");
            productFilterField = AccessTools.DeclaredField(extendedDataType, "ProductAdditionalFilter");
            extendedDataStoreField = AccessTools.DeclaredField(storageType, "_store");
            if (thingFilterDialogDraw == null || productFilterField == null || extendedDataStoreField == null)
                Log.Warning("MPCompat :: ImprovedWorkbenches - could not find Dialog_ThingFilter.DoWindowContents, ExtendedBillData.ProductAdditionalFilter or ExtendedBillDataStorage._store, the custom output filter stays unsynced");
            else
            {
                dialogExtendedBillField = AccessTools.FieldRefAccess<object>(thingFilterDialogType, "extendedBill");
                MP.RegisterSyncMethod(typeof(ImprovedWorkbenches), nameof(SyncedSetOutputFilter));
                MpCompat.harmony.Patch(thingFilterDialogDraw,
                    transpiler: new HarmonyMethod(typeof(ImprovedWorkbenches), nameof(ReplaceOutputFilterCommit)));
            }

            // 5. Linked bills (sync-lint proof ui-state) - ExtendedBillDataStorage.MirrorBillToLinkedBills copies the
            // viewed bill's settings (ingredient filter, radius, store mode, paused, pawn restriction, repeat mode and
            // target count, hp/quality range, the extended data ...) onto every bill linked to it. The mod calls it
            // only from the interface: every frame of DrawFilters (bill config dialog) and from the ITab_Bills
            // TabUpdate prefix for the moused-over bill. Multiplayer syncs the edit of the viewed bill itself, but the
            // linked copies changed on the viewing peer alone, so linked bills worked to different settings per peer.
            // In MP the interface call only compares the bill's saved form (throttled) with the last one it mirrored
            // and sends the mirror as a synced call when it changed; the command mirrors on every peer.
            getBillSetContainingMethod = AccessTools.DeclaredMethod(storageType, "GetBillSetContaining");
            MP.RegisterSyncMethod(typeof(ImprovedWorkbenches), nameof(SyncedMirrorToLinkedBills));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("ImprovedWorkbenches.ExtendedBillDataStorage:MirrorBillToLinkedBills"),
                prefix: new HarmonyMethod(typeof(ImprovedWorkbenches), nameof(PreMirrorToLinkedBills)));
        }

        // --- Linked bills ---

        private static MethodInfo getBillSetContainingMethod;
        private static MethodInfo mirrorBillToLinkedBillsMethod;
        private static readonly Dictionary<Bill_Production, (string signature, float checkedAt)> mirroredSignatures = new();
        private const float MirrorCheckInterval = 0.25f;

        private static bool PreMirrorToLinkedBills(object __instance, Bill_Production sourceBill)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            try
            {
                return MirrorFromInterface(__instance, sourceBill);
            }
            catch (System.Exception e)
            {
                Log.ErrorOnce($"MPCompat :: ImprovedWorkbenches - linked-bill mirror check failed: {e}", 0x4B57D3);
                return false;
            }
        }

        private static bool MirrorFromInterface(object __instance, Bill_Production sourceBill)
        {
            if (sourceBill == null || getBillSetContainingMethod?.Invoke(__instance, new object[] { sourceBill }) == null)
                return false;

            var now = UnityEngine.Time.realtimeSinceStartup;
            mirroredSignatures.TryGetValue(sourceBill, out var last);
            if (last.signature != null && now - last.checkedAt < MirrorCheckInterval)
                return false;

            var signature = Scribe.mode == LoadSaveMode.Inactive ? Scribe.saver.DebugOutputFor(sourceBill) : null;
            if (string.IsNullOrEmpty(signature))
                return false;

            if (mirroredSignatures.Count > 64)
                mirroredSignatures.Clear();
            mirroredSignatures[sourceBill] = (signature, now);
            if (signature != last.signature)
                SyncedMirrorToLinkedBills(sourceBill);
            return false;
        }

        private static void SyncedMirrorToLinkedBills(Bill_Production sourceBill)
        {
            var storage = ExtendedBillDataStorageInstance;
            if (storage == null || sourceBill == null || sourceBill.DeletedOrDereferenced)
                return;

            mirrorBillToLinkedBillsMethod ??= AccessTools.DeclaredMethod(extendedBillDataStorageType, "MirrorBillToLinkedBills");
            mirrorBillToLinkedBillsMethod.Invoke(storage, new object[] { sourceBill });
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

        // DrawFilters is the mod's static helper DrawFilters(Dialog_BillConfig __instance, Rect inRect): its first
        // parameter is merely named __instance, which Harmony 3 binds to the (null) instance of a static method -
        // the dialog has to come from __args. Both halves swallow their own failures: an exception escaping here
        // runs out of Dialog_BillConfig.DoWindowContents past Multiplayer's ThingFilterMarkers postfix, leaving its
        // filter context set, and every later frame then throws "Thing filter context already set!".
        private static void PreDrawFilters(object[] __args)
        {
            watchedBill = null;
            watchedWorkTable = null;
            try
            {
                if (!MP.IsInMultiplayer || __args == null || __args.Length == 0 || __args[0] is not Dialog_BillConfig dialog)
                    return;

                watchedBill = billField?.GetValue(dialog) as Bill_Production;
                watchedWorkTable = Find.Selector?.SingleSelectedThing as Building_WorkTable;

                if (watchedBill != null && ExtendedBillDataStorageInstance is { } storage &&
                    getOrCreateExtendedDataMethod.Invoke(storage, new object[] { watchedBill }) is { } extendedData)
                    oldCountAway = countAwayField(extendedData);
                else
                    watchedBill = null;

                if (watchedWorkTable != null && WorktableRestrictionDataStorageInstance is { } restrictionStorage &&
                    getWorktableRestrictionDataMethod.Invoke(restrictionStorage, new object[] { watchedWorkTable.thingIDNumber }) is { } restrictionData)
                    oldIsRestricted = isRestrictedField(restrictionData);
                else
                    watchedWorkTable = null;
            }
            catch (System.Exception e)
            {
                watchedBill = null;
                watchedWorkTable = null;
                Log.ErrorOnce($"MPCompat :: ImprovedWorkbenches - DrawFilters prefix failed, CountAway/isRestricted stay unsynced for this frame: {e}", 0x4B57D1);
            }
        }

        private static void PostDrawFilters()
        {
            if (!MP.IsInMultiplayer)
                return;

            try
            {
                if (watchedBill != null && ExtendedBillDataStorageInstance is { } storage &&
                    getOrCreateExtendedDataMethod.Invoke(storage, new object[] { watchedBill }) is { } extendedData)
                {
                    var newCountAway = countAwayField(extendedData);
                    if (newCountAway != oldCountAway)
                        SyncedSetCountAway(watchedBill, newCountAway);
                }

                if (watchedWorkTable != null && WorktableRestrictionDataStorageInstance is { } restrictionStorage &&
                    getWorktableRestrictionDataMethod.Invoke(restrictionStorage, new object[] { watchedWorkTable.thingIDNumber }) is { } restrictionData)
                {
                    var newIsRestricted = isRestrictedField(restrictionData);
                    if (newIsRestricted != oldIsRestricted)
                        SyncedSetIsRestricted(watchedWorkTable, newIsRestricted);
                }
            }
            catch (System.Exception e)
            {
                Log.ErrorOnce($"MPCompat :: ImprovedWorkbenches - DrawFilters postfix failed: {e}", 0x4B57D2);
            }
            finally
            {
                watchedBill = null;
                watchedWorkTable = null;
            }
        }

        private static void SyncedSetCountAway(Bill_Production bill, bool value)
        {
            var extendedData = getOrCreateExtendedDataMethod.Invoke(ExtendedBillDataStorageInstance, new object[] { bill });
            countAwayField(extendedData) = value;
        }

        // --- Custom output filter ---

        private static FieldInfo productFilterField;
        private static FieldInfo extendedDataStoreField;
        private static AccessTools.FieldRef<object, object> dialogExtendedBillField;

        private static IEnumerable<CodeInstruction> ReplaceOutputFilterCommit(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            var copyAllowances = AccessTools.DeclaredMethod(typeof(ThingFilter), nameof(ThingFilter.CopyAllowancesFrom));
            var storeReplacement = AccessTools.DeclaredMethod(typeof(ImprovedWorkbenches), nameof(StoreOutputFilter));
            var copyReplacement = AccessTools.DeclaredMethod(typeof(ImprovedWorkbenches), nameof(CopyOutputFilter));
            int stores = 0, copies = 0;

            foreach (var ci in instr)
            {
                if (ci.opcode == OpCodes.Stfld && ci.operand is FieldInfo field && field == productFilterField)
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = storeReplacement;
                    stores++;
                }
                else if (ci.Calls(copyAllowances))
                {
                    // target, source on the stack; pass the dialog along to reach its ExtendedBillData.
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    ci.opcode = OpCodes.Call;
                    ci.operand = copyReplacement;
                    copies++;
                }

                yield return ci;
            }

            if (stores != 2 || copies != 1)
                Log.Warning($"MPCompat :: ImprovedWorkbenches - expected 2 ProductAdditionalFilter stores and 1 CopyAllowancesFrom in {original.FullDescription()}, replaced {stores} and {copies}");
        }

        // OK with nothing allowed stores null, OK on a bill without a filter stores the dialog's filter.
        private static void StoreOutputFilter(object extendedData, ThingFilter value)
        {
            if (!MP.IsInMultiplayer)
                productFilterField.SetValue(extendedData, value);
            else
                SendOutputFilter(extendedData, value);
        }

        // OK on a bill that already has a filter copies the dialog's filter into it.
        private static void CopyOutputFilter(ThingFilter target, ThingFilter source, object dialog)
        {
            if (!MP.IsInMultiplayer)
                target.CopyAllowancesFrom(source);
            else
                SendOutputFilter(dialogExtendedBillField(dialog), source);
        }

        private static void SendOutputFilter(object extendedData, ThingFilter value)
        {
            Bill_Production bill = null;
            if (extendedDataStoreField.GetValue(ExtendedBillDataStorageInstance) is IDictionary store)
            {
                foreach (DictionaryEntry entry in store)
                {
                    if (ReferenceEquals(entry.Value, extendedData))
                    {
                        bill = entry.Key as Bill_Production;
                        break;
                    }
                }
            }

            if (bill == null)
            {
                Log.Warning("MPCompat :: ImprovedWorkbenches - the edited output filter belongs to no stored bill, change dropped");
                return;
            }

            SyncedSetOutputFilter(bill, value?.AllowedThingDefs.ToList() ?? new List<ThingDef>());
        }

        // Mirrors the dialog's OK branch. Only the allowed ThingDefs travel: the dialog hides HP, quality and special
        // filters, and CountProducts reads AllowedThingDefs only.
        private static void SyncedSetOutputFilter(Bill_Production bill, List<ThingDef> allowed)
        {
            var extendedData = getOrCreateExtendedDataMethod.Invoke(ExtendedBillDataStorageInstance, new object[] { bill });
            if (allowed == null || allowed.Count == 0)
            {
                productFilterField.SetValue(extendedData, null);
                return;
            }

            var filter = new ThingFilter();
            foreach (var def in allowed)
                filter.SetAllow(def, true);

            if (productFilterField.GetValue(extendedData) is ThingFilter existing)
                existing.CopyAllowancesFrom(filter);
            else
                productFilterField.SetValue(extendedData, filter);
        }

        private static void SyncedSetIsRestricted(Building_WorkTable workTable, bool value)
        {
            var restrictionData = getWorktableRestrictionDataMethod.Invoke(WorktableRestrictionDataStorageInstance,
                new object[] { workTable.thingIDNumber });
            isRestrictedField(restrictionData) = value;
        }
    }
}
