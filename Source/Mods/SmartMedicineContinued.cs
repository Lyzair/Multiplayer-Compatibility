using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    // Smart Medicine - Continued (memegoddess.smartmedicine), source archived in
    // public-sourceonly/Smart-Medicine-Continued (Steam Workshop id 3526251680, no public repo).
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

            // Pawn.Destroy postfix (StockUpClearSettings + SurgeryUnlimited reset): interface code destroys throwaway
            // preview pawns (tabs, editors), and the synced StockUpClearSettings then went out as a command whose pawn
            // resolves to null on every peer (ArgumentNullException in Dictionary.Remove, 4 failing world commands per
            // tab open - seen on 0.8.23). A preview pawn has no stock-up settings to clear; real pawns die in simulation.
            var destroyPostfix = AccessTools.Method(AccessTools.TypeByName("SmartMedicine.Destroy_Pawn_Patch"), "Postfix");
            if (destroyPostfix != null)
                MpCompat.harmony.Patch(destroyPostfix,
                    prefix: new HarmonyMethod(typeof(SmartMedicineContinued), nameof(CancelInInterface)));

            PatchLintFindings();
        }

        private static bool CancelInInterface() => !MP.InInterface;

        // ---- Sync-lint 0.8.24 r2 (first look at the 1.7 DLL; the lint read the 1.1 copy before) ----

        private static System.Type defaultCareFixType;
        private static FieldInfo originalCareField;
        private static FieldInfo originalCareExpiryField;

        private static FastInvokeHandler getSurgeryComp;
        private static AccessTools.FieldRef<object, HashSet<Pawn>> surgeryUnlimitedField;
        private static AccessTools.FieldRef<object, bool> surgeryUnlimitedDefaultField;

        private static FastInvokeHandler getHediffCare;
        private static FastInvokeHandler getIgnoredHediffs;

        private static void PatchLintFindings()
        {
            // 1. GetMedicineCountToFullyHeal_Patch.FilterInjuriesForMedCount (transpiled into
            //    Medicine.GetMedicineCountToFullyHeal) raises the patient's medCare to the highest per-hediff priority
            //    care and stores the old value in DefaultCareFix.OriginalCare/OriginalCareExpiry (saved; rolled back when
            //    the tend job's driver cleans up). The drafted-tend and work-giver float menus reach it through
            //    HealthAIUtility.FindBestMedicine, so opening a menu changed the patient's medical care on that peer
            //    only. In the interface the method still runs (the menu's medicine count is the same), and the pawn's
            //    medCare and both DefaultCareFix entries are put back afterwards.
            //    (ui-cache DefaultCareFix.AddWithExpiry -> OriginalCare / OriginalCareExpiry)
            defaultCareFixType = AccessTools.TypeByName("SmartMedicine.DefaultCareFix");
            var filter = AccessTools.DeclaredMethod("SmartMedicine.GetMedicineCountToFullyHeal_Patch:FilterInjuriesForMedCount");
            if (defaultCareFixType == null || filter == null
                || AccessTools.DeclaredField(defaultCareFixType, "OriginalCare") == null
                || AccessTools.DeclaredField(defaultCareFixType, "OriginalCareExpiry") == null)
                Log.Warning("MPCompat :: SmartMedicineContinued - could not find DefaultCareFix / FilterInjuriesForMedCount, float menus keep raising medical care locally");
            else
            {
                originalCareField = AccessTools.DeclaredField(defaultCareFixType, "OriginalCare");
                originalCareExpiryField = AccessTools.DeclaredField(defaultCareFixType, "OriginalCareExpiry");
                MpCompat.harmony.Patch(filter,
                    prefix: new HarmonyMethod(typeof(SmartMedicineContinued), nameof(PreFilterInjuries)),
                    finalizer: new HarmonyMethod(typeof(SmartMedicineContinued), nameof(FinalizeFilterInjuries)));
            }

            // 2. Unlimited surgery: the health tab checkbox (SurgergyUnlimitedPawnSettings.DrawSurgeryOption), the
            //    assign-tab column (PawnColumnWorker_UnlimitedSurgery.DoCell) and the medical defaults dialog checkbox
            //    (SurgeryUnlimitedSetting.Postfix) write SurgeryUnlimitedGameComponent.surgeryUnlimited /
            //    surgeryUnlimitedDefault straight from the GUI; WorkGiver_DoBill.GetMedicalCareCategory (surgery
            //    medicine) and Pawn_PlayerSettings.ResetMedicalCare read them. A change is reverted and sent as a command.
            //    (ui-write SurgeryUnlimitedGameComponent.Set -> surgeryUnlimited)
            var surgeryCompType = AccessTools.TypeByName("SmartMedicine.SurgeryUnlimited.SurgeryUnlimitedGameComponent");
            var surgeryGet = surgeryCompType == null ? null : AccessTools.DeclaredMethod(surgeryCompType, "Get", System.Type.EmptyTypes);
            var drawOption = AccessTools.DeclaredMethod("SmartMedicine.SurgeryUnlimited.SurgergyUnlimitedPawnSettings:DrawSurgeryOption");
            var doCell = AccessTools.DeclaredMethod("SmartMedicine.SurgeryUnlimited.PawnColumnWorker_UnlimitedSurgery:DoCell");
            var defaultSetting = AccessTools.DeclaredMethod("SmartMedicine.SurgeryUnlimited.SurgeryUnlimitedSetting:Postfix");
            if (surgeryGet == null || drawOption == null || doCell == null || defaultSetting == null)
                Log.Warning("MPCompat :: SmartMedicineContinued - could not find the unlimited surgery settings, they stay unsynced");
            else
            {
                getSurgeryComp = MethodInvoker.GetHandler(surgeryGet);
                surgeryUnlimitedField = AccessTools.FieldRefAccess<HashSet<Pawn>>(surgeryCompType, "surgeryUnlimited");
                surgeryUnlimitedDefaultField = AccessTools.FieldRefAccess<bool>(surgeryCompType, "surgeryUnlimitedDefault");
                foreach (var method in new[] { drawOption, doCell })
                    MpCompat.harmony.Patch(method,
                        prefix: new HarmonyMethod(typeof(SmartMedicineContinued), nameof(PreSurgeryCheckbox)),
                        postfix: new HarmonyMethod(typeof(SmartMedicineContinued), nameof(PostSurgeryCheckbox)));
                MpCompat.harmony.Patch(defaultSetting,
                    prefix: new HarmonyMethod(typeof(SmartMedicineContinued), nameof(PreSurgeryDefault)),
                    postfix: new HarmonyMethod(typeof(SmartMedicineContinued), nameof(PostSurgeryDefault)));
                MP.RegisterSyncMethod(typeof(SmartMedicineContinued), nameof(SyncedSetSurgeryUnlimited));
                MP.RegisterSyncMethod(typeof(SmartMedicineContinued), nameof(SyncedSetSurgeryDefault));
            }

            // 3. Per-hediff priority care (health tab right-click, Nice Health Tab icons): the options built by
            //    HediffRowPriorityCare.CreateCareMenuOptionsWithList write PriorityCareSettingsComp.hediffCare /
            //    ignoredHediffs (saved; read by tending, TendPriority, bed rest) from the float menu. Their actions are
            //    replaced by synced calls carrying the affected hediffs. Layout: [0] bed rest toggle, [1] default care,
            //    [2..6] MedicalCareCategory 0..4.
            var careCompType = AccessTools.TypeByName("SmartMedicine.PriorityCareSettingsComp");
            var careMenu = AccessTools.DeclaredMethod("SmartMedicine.HediffRowPriorityCare:CreateCareMenuOptionsWithList");
            var careGet = careCompType == null ? null : AccessTools.DeclaredMethod(careCompType, "Get", System.Type.EmptyTypes);
            var ignoreGet = careCompType == null ? null : AccessTools.DeclaredMethod(careCompType, "GetIgnore", System.Type.EmptyTypes);
            if (careMenu == null || careGet == null || ignoreGet == null)
                Log.Warning("MPCompat :: SmartMedicineContinued - could not find the priority care menu, per-hediff care stays unsynced");
            else
            {
                getHediffCare = MethodInvoker.GetHandler(careGet);
                getIgnoredHediffs = MethodInvoker.GetHandler(ignoreGet);
                MpCompat.harmony.Patch(careMenu, postfix: new HarmonyMethod(typeof(SmartMedicineContinued), nameof(PostCareMenu)));
                MP.RegisterSyncMethod(typeof(SmartMedicineContinued), nameof(SyncedToggleIgnore));
                MP.RegisterSyncMethod(typeof(SmartMedicineContinued), nameof(SyncedDefaultCare));
                MP.RegisterSyncMethod(typeof(SmartMedicineContinued), nameof(SyncedSetCare));
            }
        }

        private sealed class CareSnapshot
        {
            public Pawn pawn;
            public MedicalCareCategory? medCare;
            public IDictionary originalCare;
            public IDictionary originalCareExpiry;
            public bool hadCare;
            public object care;
            public bool hadExpiry;
            public object expiry;
        }

        private static void PreFilterInjuries(List<Hediff> hediffs, out CareSnapshot __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || !MP.InInterface || hediffs == null || hediffs.Count == 0 || hediffs[0]?.pawn is not { } pawn)
                return;
            var comp = Current.Game?.components.FirstOrDefault(c => c.GetType() == defaultCareFixType);
            if (comp == null)
                return;

            var care = originalCareField.GetValue(comp) as IDictionary;
            var expiry = originalCareExpiryField.GetValue(comp) as IDictionary;
            __state = new CareSnapshot
            {
                pawn = pawn,
                medCare = pawn.playerSettings?.medCare,
                originalCare = care,
                originalCareExpiry = expiry,
                hadCare = care != null && care.Contains(pawn),
                hadExpiry = expiry != null && expiry.Contains(pawn),
            };
            if (__state.hadCare)
                __state.care = care[pawn];
            if (__state.hadExpiry)
                __state.expiry = expiry[pawn];
        }

        private static void FinalizeFilterInjuries(CareSnapshot __state)
        {
            if (__state == null)
                return;

            if (__state.medCare is { } medCare && __state.pawn.playerSettings != null)
                __state.pawn.playerSettings.medCare = medCare;
            Restore(__state.originalCare, __state.pawn, __state.hadCare, __state.care);
            Restore(__state.originalCareExpiry, __state.pawn, __state.hadExpiry, __state.expiry);
        }

        private static void Restore(IDictionary dict, Pawn pawn, bool had, object value)
        {
            if (dict == null)
                return;
            if (had)
                dict[pawn] = value;
            else
                dict.Remove(pawn);
        }

        private static HashSet<Pawn> SurgeryUnlimitedSet() => getSurgeryComp(null) is { } comp ? surgeryUnlimitedField(comp) : null;

        private static void PreSurgeryCheckbox(Pawn pawn, out bool __state) => __state = pawn != null && SurgeryUnlimitedSet()?.Contains(pawn) == true;

        private static void PostSurgeryCheckbox(Pawn pawn, bool __state)
        {
            if (!MP.IsInMultiplayer || pawn == null || SurgeryUnlimitedSet() is not { } set)
                return;
            var value = set.Contains(pawn);
            if (value == __state)
                return;

            if (__state)
                set.Add(pawn);
            else
                set.Remove(pawn);
            SyncedSetSurgeryUnlimited(pawn, value);
        }

        private static void SyncedSetSurgeryUnlimited(Pawn pawn, bool value)
        {
            if (pawn == null || SurgeryUnlimitedSet() is not { } set)
                return;
            if (value)
                set.Add(pawn);
            else
                set.Remove(pawn);
        }

        private static void PreSurgeryDefault(out bool __state)
            => __state = getSurgeryComp(null) is { } comp && surgeryUnlimitedDefaultField(comp);

        private static void PostSurgeryDefault(bool __state)
        {
            if (!MP.IsInMultiplayer || getSurgeryComp(null) is not { } comp)
                return;
            var value = surgeryUnlimitedDefaultField(comp);
            if (value == __state)
                return;

            surgeryUnlimitedDefaultField(comp) = __state;
            SyncedSetSurgeryDefault(value);
        }

        private static void SyncedSetSurgeryDefault(bool value)
        {
            if (getSurgeryComp(null) is { } comp)
                surgeryUnlimitedDefaultField(comp) = value;
        }

        private static void PostCareMenu(List<FloatMenuOption> __result, List<Hediff> affectedHediffs)
        {
            if (!MP.IsInMultiplayer || __result == null || __result.Count != 7 || affectedHediffs == null || affectedHediffs.Count == 0)
                return;

            var affected = affectedHediffs.ToList();
            __result[0].action = () => SyncedToggleIgnore(affected);
            __result[1].action = () => SyncedDefaultCare(affected[0]);
            for (var i = 0; i < 5; i++)
            {
                var care = (MedicalCareCategory)i;
                __result[i + 2].action = () => SyncedSetCare(affected, care);
            }
        }

        private static void SyncedToggleIgnore(List<Hediff> affected)
        {
            affected?.RemoveAll(h => h == null);
            if (affected == null || affected.Count == 0 || getIgnoredHediffs(null) is not HashSet<Hediff> set)
                return;

            if (!set.Add(affected[0]))
                set.RemoveWhere(affected.Contains);
            else
                set.AddRange(affected);
        }

        private static void SyncedDefaultCare(Hediff primary)
        {
            if (primary != null && getHediffCare(null) is Dictionary<Hediff, MedicalCareCategory> dict)
                dict.Remove(primary);
        }

        private static void SyncedSetCare(List<Hediff> affected, MedicalCareCategory care)
        {
            if (affected == null || getHediffCare(null) is not Dictionary<Hediff, MedicalCareCategory> dict)
                return;
            foreach (var hediff in affected)
                if (hediff != null)
                    dict[hediff] = care;
        }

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
