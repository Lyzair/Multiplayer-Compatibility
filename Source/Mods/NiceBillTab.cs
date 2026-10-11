using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Nice Bill Tab by Andromeda</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3520130671"/>
    // Load-time stat scan: ModIntegration.DoPostPatches (called from both LoadedGame and
    // StartedNewGame) runs StatRequestWorker.PostScan, which walks every ThingDef and calls
    // StatMechanoidWorker.GetMechDPS -> GetMechStats -> PawnGenerator.GeneratePawn to measure
    // mechanoid damage output. Those probe pawns and their generated weapons are thrown away, but
    // they are made through ThingMaker.MakeThing, so each one takes a real thingIDNumber out of
    // UniqueIDsManager, and each probe pawn takes ability ids too.
    //
    // That desyncs a join. Both peers run this identically, but the host loads the save once while
    // a joining client loads again as part of joining, so the scan runs one extra time on the
    // client and leaves it permanently ahead - measured at 41 thing ids and 4 ability ids on a
    // 656-mod list, constant across sessions because the count depends on the loaded defs rather
    // than on the map. thingIDNumber feeds Thing.IsHashIntervalTick, so from then on the two peers
    // run interval work on different ticks and the session eventually reports mismatched trace
    // hashes on whichever subsystem notices first.
    //
    // useLocalIdsOverride is the mechanism Multiplayer already uses for allocations that must not
    // touch the shared counter (see CaravanFormingPatches); it hands out descending negative ids
    // instead. It is gated on Multiplayer.Client being non-null, which is exactly the behaviour
    // wanted here: a single-player load still consumes real ids and remains authoritative, while
    // the client's extra load happens inside a session and costs nothing.
    //
    // PawnGenerator also draws heavily from Rand, so the scan is wrapped in push/pop as well.
    //
    // Bill queue: the mod replaces ITab_Bills.FillTab with its own drawer, so vanilla's
    // Bill.DoInterface - where Multiplayer watches the bill fields - never runs, and every edit made
    // from the queue was local only:
    // - the per-row +/- buttons (PlusAction/MinusAction) write repeatMode, repeatCount, targetCount
    //   and unpauseWhenYouHave; the suspend/resume icon (SuspendBill) writes suspended. All of these
    //   are watched as sync fields around DrawBillPreview, the method that draws the buttons. Syncing
    //   Plus/MinusAction as methods would not work: they read GenUI.CurrentAdjustmentMultiplier(),
    //   the issuer's held modifier keys, which differ on the receiving side.
    // - drag-and-drop reordering (HandleBillDrop) moves the bill inside BillStack.Bills directly;
    //   it is redirected to BillStack.Reorder, which Multiplayer already syncs, with the same result
    //   (remove, then insert at the drop index).
    // - "Paste bill here" (InsertBill) inserts a clone of the local clipboard straight into the list;
    //   it becomes a synced call that carries the clone exposed, as Multiplayer does for vanilla's
    //   BillStack.AddBill.
    // - picking a material for an existing bill (SetMaterialToBill via
    //   RecipeSelection.SelectBetterMaterial) rewrites the bill's ingredient filter; synced.
    // Measured 2026-10-06: "+" on a TargetCount bill left targetCount 3 on the client and 2 on the
    // host; a pawn found that bill doable on the client only, and the session desynced in
    // WorkGiver_DoBill.StartOrResumeBillJob.
    // Already safe without help: delete (BillStack.Delete), store mode (SetStoreMode) and adding a
    // bill (BillStack.AddBill) are synced by Multiplayer itself; Better Workbench Management's paste
    // and unlink are synced in ImprovedWorkbenches.cs; the repeat-mode menu goes through the vanilla
    // BillRepeatModeUtility.MakeConfigFloatMenu that Multiplayer watches.
    //
    // Stale queue: DrawLeftPart rebuilds its cached filteredBills from the table's BillStack only
    // when the list is null or shouldRefreshFilter is set, and only the mod's own buttons set that
    // flag. Every other change to the stack left the drawn queue out of date: a synced command that
    // executes a tick after the click (including the Reorder and InsertBill redirects above), the
    // other player's adds/deletes/reorders, bridge or vanilla paths, and - in single player too - a
    // pawn finishing a "do X times" bill, which BillStack.Delete removes. A deleted bill stayed drawn
    // with live buttons. Seen 2026-10-07: three bills added on the client through synced AddBill were
    // in both stacks but never shown, even after reselecting the table (same table -> no ClearCache).
    // A prefix on DrawLeftPart fingerprints the stack (count + bill identities in order) and raises
    // the flag when it differs from the last frame, which covers every mutation path at a cost of
    // one pass over a handful of bills per frame.
    [MpCompatFor("andromeda.nicebilltab")]
    public class NiceBillTab
    {
        private static FieldInfo useLocalIdsOverrideField;

        private static ISyncField[] syncBillFields;
        private static ISyncField[] syncBillProductionFields;

        private static AccessTools.FieldRef<int> draggedBillIndexField;
        private static AccessTools.FieldRef<bool> shouldRefreshFilterField;
        private static Func<List<Bill>, Vector2, float, int> getDropIndex;
        private static MethodInfo insertBillMethod;
        private static AccessTools.FieldRef<object, ThingDef> selectionMaterialField;

        public NiceBillTab(ModContentPack mod)
        {
            PatchStatScan();
            // TabBillsDrawer's static constructor reads ThingDefOf (defaultMaterial, whiteListIngredients);
            // patching its methods here would run it before DefOfs are bound, logging "uninitialized DefOf"
            // and leaving those readonly fields null for the whole session.
            LongEventHandler.ExecuteWhenFinished(PatchBillQueue);
        }

        #region Load-time stat scan

        private static void PatchStatScan()
        {
            useLocalIdsOverrideField = AccessTools.Field(
                AccessTools.TypeByName("Multiplayer.Client.Patches.UniqueIdsPatch"), "useLocalIdsOverride");

            if (useLocalIdsOverrideField == null)
            {
                Log.Error("MPCompat :: Nice Bill Tab: could not resolve UniqueIdsPatch.useLocalIdsOverride, "
                          + "the stat scan will keep consuming shared thing ids.");
                return;
            }

            MpCompat.harmony.Patch(
                AccessTools.DeclaredMethod("NiceBillTab.ModIntegration:DoPostPatches"),
                prefix: new HarmonyMethod(typeof(NiceBillTab), nameof(PreDoPostPatches)),
                finalizer: new HarmonyMethod(typeof(NiceBillTab), nameof(PostDoPostPatches)));
        }

        private static void PreDoPostPatches()
        {
            useLocalIdsOverrideField.SetValue(null, true);
            Rand.PushState();
        }

        private static void PostDoPostPatches()
        {
            Rand.PopState();
            useLocalIdsOverrideField.SetValue(null, false);
        }

        #endregion

        #region Bill queue

        private static void PatchBillQueue()
        {
            var drawerType = AccessTools.TypeByName("NiceBillTab.TabBillsDrawer");
            if (drawerType == null)
            {
                Log.Error("MPCompat :: Nice Bill Tab: could not find NiceBillTab.TabBillsDrawer, bill queue edits will not be synced.");
                return;
            }

            // Rebuild the cached queue whenever the bill stack changed outside the mod's own UI.
            shouldRefreshFilterField = AccessTools.StaticFieldRefAccess<bool>(AccessTools.DeclaredField(drawerType, "shouldRefreshFilter"));
            var drawLeftPart = AccessTools.DeclaredMethod(drawerType, "DrawLeftPart");
            if (drawLeftPart == null)
                Log.Error("MPCompat :: Nice Bill Tab: could not find TabBillsDrawer.DrawLeftPart, the bill queue will not refresh on outside bill changes.");
            else
                MpCompat.harmony.Patch(drawLeftPart,
                    prefix: new HarmonyMethod(typeof(NiceBillTab), nameof(PreDrawLeftPart)));

            // +/- and suspend: watch the fields the row buttons write.
            syncBillFields = new[]
            {
                MP.RegisterSyncField(typeof(Bill), nameof(Bill.suspended)),
            };
            syncBillProductionFields = new[]
            {
                MP.RegisterSyncField(typeof(Bill_Production), nameof(Bill_Production.repeatMode)),
                MP.RegisterSyncField(typeof(Bill_Production), nameof(Bill_Production.repeatCount)),
                MP.RegisterSyncField(typeof(Bill_Production), nameof(Bill_Production.targetCount)),
                MP.RegisterSyncField(typeof(Bill_Production), nameof(Bill_Production.unpauseWhenYouHave)),
            };

            var drawBillPreview = AccessTools.DeclaredMethod(drawerType, "DrawBillPreview");
            if (drawBillPreview == null)
                Log.Error("MPCompat :: Nice Bill Tab: could not find TabBillsDrawer.DrawBillPreview, the +/- and suspend buttons will not be synced.");
            else
                MpCompat.harmony.Patch(drawBillPreview,
                    prefix: new HarmonyMethod(typeof(NiceBillTab), nameof(PreDrawBillPreview)),
                    finalizer: new HarmonyMethod(typeof(NiceBillTab), nameof(FinalizeDrawBillPreview)));

            // Drag-and-drop reorder.
            var handleBillDrop = AccessTools.DeclaredMethod(drawerType, "HandleBillDrop");
            var getDropIndexMethod = AccessTools.DeclaredMethod(drawerType, "GetDropIndex");
            if (handleBillDrop == null || getDropIndexMethod == null)
            {
                Log.Error("MPCompat :: Nice Bill Tab: could not find TabBillsDrawer.HandleBillDrop/GetDropIndex, reordering bills will not be synced.");
            }
            else
            {
                draggedBillIndexField = AccessTools.StaticFieldRefAccess<int>(AccessTools.DeclaredField(drawerType, "draggedBillIndex"));
                getDropIndex = AccessTools.MethodDelegate<Func<List<Bill>, Vector2, float, int>>(getDropIndexMethod);
                MpCompat.harmony.Patch(handleBillDrop,
                    prefix: new HarmonyMethod(typeof(NiceBillTab), nameof(PreHandleBillDrop)));
            }

            // Paste a clipboard bill at a position.
            insertBillMethod = AccessTools.DeclaredMethod(drawerType, "InsertBill");
            if (insertBillMethod == null)
            {
                Log.Error("MPCompat :: Nice Bill Tab: could not find TabBillsDrawer.InsertBill, pasting bills will not be synced.");
            }
            else
            {
                MP.RegisterSyncMethod(typeof(NiceBillTab), nameof(SyncedInsertBill)).ExposeParameter(1);
                MpCompat.harmony.Patch(insertBillMethod,
                    prefix: new HarmonyMethod(typeof(NiceBillTab), nameof(PreInsertBill)));
            }

            // Material of an existing bill.
            var setMaterialToBill = AccessTools.DeclaredMethod(drawerType, "SetMaterialToBill");
            var selectionType = AccessTools.TypeByName("NiceBillTab.RecipeSelection");
            if (setMaterialToBill == null || selectionType == null)
            {
                Log.Error("MPCompat :: Nice Bill Tab: could not find TabBillsDrawer.SetMaterialToBill/RecipeSelection, choosing a bill material will not be synced.");
            }
            else
            {
                selectionMaterialField = AccessTools.FieldRefAccess<ThingDef>(selectionType, "material");
                MP.RegisterSyncMethod(typeof(NiceBillTab), nameof(SyncedSetBillMaterial));
                MpCompat.harmony.Patch(setMaterialToBill,
                    prefix: new HarmonyMethod(typeof(NiceBillTab), nameof(PreSetMaterialToBill)));
            }
        }

        private static List<Bill> lastBillList;
        private static int lastBillFingerprint;

        // DrawLeftPart(Rect rect, Building_WorkTable SelTable)
        private static void PreDrawLeftPart(Building_WorkTable SelTable)
        {
            var bills = SelTable?.billStack?.Bills;
            if (bills == null)
                return;

            var fingerprint = bills.Count;
            for (var i = 0; i < bills.Count; i++)
                fingerprint = unchecked(fingerprint * 31 + RuntimeHelpers.GetHashCode(bills[i]));

            if (ReferenceEquals(bills, lastBillList) && fingerprint == lastBillFingerprint)
                return;

            lastBillList = bills;
            lastBillFingerprint = fingerprint;
            shouldRefreshFilterField() = true;
        }

        // DrawBillPreview(Rect recipePreviewRect, Bill bill, bool selected, BillStatus status, bool dragging, bool drawButtons)
        private static void PreDrawBillPreview(Bill bill, bool drawButtons, ref bool __state)
        {
            if (!MP.IsInMultiplayer || !drawButtons || bill == null)
                return;

            MP.WatchBegin();
            __state = true;

            foreach (var field in syncBillFields)
                field.Watch(bill);

            if (bill is Bill_Production)
            {
                foreach (var field in syncBillProductionFields)
                    field.Watch(bill);
            }
        }

        private static void FinalizeDrawBillPreview(bool __state)
        {
            if (__state)
                MP.WatchEnd();
        }

        // HandleBillDrop(List<Bill> filteredBills, Vector2 mousePosition, float width)
        private static bool PreHandleBillDrop(List<Bill> filteredBills, Vector2 mousePosition, float width)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            var draggedIndex = draggedBillIndexField();
            if (filteredBills == null || draggedIndex < 0 || draggedIndex >= filteredBills.Count)
                return false;

            var dropIndex = getDropIndex(filteredBills, mousePosition, width);
            if (dropIndex < 0 || dropIndex == draggedIndex)
                return false;

            var bill = filteredBills[draggedIndex];
            var stack = bill.billStack;
            if (stack == null)
                return false;

            // The mod removes the bill and inserts it at dropIndex of the whole stack;
            // BillStack.Reorder does exactly that for offset = dropIndex - current index.
            stack.Reorder(bill, dropIndex - stack.IndexOf(bill));
            shouldRefreshFilterField() = true;
            return false;
        }

        // InsertBill(Building_WorkTable SelTable, Bill bill, int index)
        private static bool PreInsertBill(Building_WorkTable SelTable, Bill bill, int index)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            SyncedInsertBill(SelTable, bill, index);
            return false;
        }

        private static void SyncedInsertBill(Building_WorkTable table, Bill bill, int index)
        {
            if (table?.billStack == null || bill == null)
                return;

            // The clone was made in the interface, where Multiplayer hands out local negative ids;
            // give it a real one now that every peer runs this in the same tick (as Multiplayer's
            // own BillStack.AddBill prefix does).
            if (bill.loadID < 0)
                bill.loadID = Find.UniqueIDsManager.GetNextBillID();

            index = Mathf.Clamp(index, 0, table.billStack.Count);
            insertBillMethod.Invoke(null, new object[] { table, bill, index });
        }

        // SetMaterialToBill(RecipeSelection selection, RecipeDef recipe, Bill bill)
        private static bool PreSetMaterialToBill(object selection, Bill bill)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            // A bill that is not in a stack yet is the local object of an AddBill call that
            // Multiplayer already turned into a command; editing it changes nothing shared.
            if (bill?.billStack == null || !bill.billStack.Bills.Contains(bill))
                return true;

            var material = selection == null ? null : selectionMaterialField(selection);
            if (material == null)
                return false;

            SyncedSetBillMaterial(bill, material);
            return false;
        }

        private static void SyncedSetBillMaterial(Bill bill, ThingDef material)
        {
            if (bill?.ingredientFilter == null || material == null)
                return;

            var producedThingDef = bill.recipe?.ProducedThingDef;
            if (producedThingDef == null || !producedThingDef.MadeFromStuff)
                return;

            bill.ingredientFilter.SetDisallowAll();
            bill.ingredientFilter.SetAllow(material, true);
        }

        #endregion
    }
}
