using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Smart Medicine - Continued (memegoddess.smartmedicine), source shipped in its
    // Steam Workshop package (id 3526251680, no public repo).
    //
    // Root cause: "Stock Up" settings are held
    // per-pawn in SmartMedicineGameComp's dictionary, but every entry point that touches
    // them - Dialog_StockUp.DoWindowContents, the gear-tab +/- buttons
    // (DrawStockUpButton/LabelIncDecButton in Source/StockUp/StockUpGUI.cs), and the
    // InterfaceDrop_Patch postfix - mutates that dictionary directly from interface code
    // with zero sync. Matches the report ("the mod does not sync at all").
    //
    // This project's own SmartMedicine.cs already fixes this exact bug, but only for the
    // original mod's packageId ("Uuugggg.SmartMedicine") - this Continued fork ships under a
    // different packageId, so that patch's guard rail never activates for it, and the fork
    // has diverged enough (StockUpUtility methods are now Pawn extension methods, a
    // different/simpler GameComponent, no CompactHediffs or NiceHealthTab hooks) that
    // SmartMedicine.cs's logic doesn't fully carry over anyway. This ports just the Stock Up
    // sync itself (the mod's core, and the specifically-reported-broken feature).
    [MpCompatFor("memegoddess.smartmedicine")]
    public class SmartMedicineContinued
    {
        private static MethodInfo setStockCountMethod;
        private static MethodInfo stockUpCountMethod;
        private static MethodInfo stockUpPasteSettingsMethod;
        private static MethodInfo getGameCompMethod;
        private static AccessTools.FieldRef<object, Pawn> copiedPawnField;

        public SmartMedicineContinued(ModContentPack mod)
        {
            var utilType = AccessTools.TypeByName("SmartMedicine.StockUpUtility");
            var compType = AccessTools.TypeByName("SmartMedicine.SmartMedicineGameComp");

            if (utilType == null || compType == null)
            {
                Log.Warning("MPCompat :: SmartMedicineContinued - could not resolve core types, skipping patch");
                return;
            }

            setStockCountMethod = AccessTools.Method(utilType, "SetStockCount", new[] { typeof(Pawn), typeof(ThingDef), typeof(int) });
            stockUpCountMethod = AccessTools.Method(utilType, "StockUpCount", new[] { typeof(Pawn), typeof(ThingDef) });
            stockUpPasteSettingsMethod = AccessTools.Method(utilType, "StockUpPasteSettings", new[] { typeof(Pawn) });
            var stockUpStopMethod = AccessTools.Method(utilType, "StockUpStop", new[] { typeof(Pawn), typeof(ThingDef) });
            var stockUpClearSettingsMethod = AccessTools.Method(utilType, "StockUpClearSettings", new[] { typeof(Pawn) });
            getGameCompMethod = AccessTools.Method(compType, "Get");
            copiedPawnField = AccessTools.FieldRefAccess<Pawn>(compType, "copiedPawn");

            // SetStockCount is called every GUI frame the count field is on-screen (not
            // just on change) - cancel it and re-issue as a synced call, deduped against
            // the current value so we don't spam a sync command every frame.
            MpCompat.harmony.Patch(setStockCountMethod,
                prefix: new HarmonyMethod(typeof(SmartMedicineContinued), nameof(PreSetStockCount)));

            // Paste reads the game-wide "copied pawn" pointer, which is itself un-synced
            // (only meaningful as a same-client convenience) - carry its current value
            // explicitly through the synced call instead of relying on it matching
            // cross-client.
            MpCompat.harmony.Patch(stockUpPasteSettingsMethod,
                prefix: new HarmonyMethod(typeof(SmartMedicineContinued), nameof(PrePasteSettings)));

            // Real (non-lambda) methods - can be registered directly as sync targets.
            if (stockUpStopMethod != null)
                MP.RegisterSyncMethod(stockUpStopMethod);
            if (stockUpClearSettingsMethod != null)
                MP.RegisterSyncMethod(stockUpClearSettingsMethod);

            MP.RegisterSyncMethod(typeof(SmartMedicineContinued), nameof(SyncedSetStockCount));
            MP.RegisterSyncMethod(typeof(SmartMedicineContinued), nameof(SyncedPasteSettings));

            // Temporary tend spot "Cancel" gizmo, ordinal 0 = this.Destroy()
            MpCompat.RegisterLambdaMethod("SmartMedicine.Building_TempTendSpot", "GetGizmos", 0);

            // Dropping an item from the gear tab also calls StockUpStop directly
            // (un-synced) as a side effect - skip that side effect when triggered straight
            // from interface code rather than let it desync, mirroring SmartMedicine.cs's
            // fix for the original mod.
            var interfaceDropPatchType = AccessTools.TypeByName("SmartMedicine.InterfaceDrop_Patch");
            var interfaceDropPostfix = interfaceDropPatchType == null
                ? null
                : AccessTools.Method(interfaceDropPatchType, "Postfix");
            if (interfaceDropPostfix != null)
                MpCompat.harmony.Patch(interfaceDropPostfix,
                    prefix: new HarmonyMethod(typeof(SmartMedicineContinued), nameof(CancelInInterface)));
        }

        private static bool CancelInInterface() => !MP.InInterface;

        private static bool PreSetStockCount(Pawn pawn, ThingDef thingDef, int count)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            var current = (int)stockUpCountMethod.Invoke(null, new object[] { pawn, thingDef });
            if (current != count)
                SyncedSetStockCount(pawn, thingDef, count);

            return false;
        }

        private static void SyncedSetStockCount(Pawn pawn, ThingDef thingDef, int count)
            => setStockCountMethod.Invoke(null, new object[] { pawn, thingDef, count });

        private static bool PrePasteSettings(Pawn pawn)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            var comp = getGameCompMethod.Invoke(null, null);
            var copiedPawn = copiedPawnField(comp);
            SyncedPasteSettings(pawn, copiedPawn);

            return false;
        }

        private static void SyncedPasteSettings(Pawn pawn, Pawn copiedPawn)
        {
            var comp = getGameCompMethod.Invoke(null, null);
            var original = copiedPawnField(comp);

            // Briefly point the shared "copied pawn" at the one the initiating client
            // actually had selected, so the real paste logic (which reads it back off the
            // comp) copies the right settings on every client, then restore it.
            copiedPawnField(comp) = copiedPawn;
            stockUpPasteSettingsMethod.Invoke(null, new object[] { pawn });
            copiedPawnField(comp) = original;
        }
    }
}
