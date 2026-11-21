using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    // Dynamic Anime Combat (tiuchnir.dac)
    //
    // Root cause: two ThingComps each add one gizmo whose action lambda mutates Scribe-saved comp
    // state directly, with no MP.RegisterSyncMethod* anywhere (mod ships no source, both files are
    // decompiles under DynamicAnimeCombat.Components/):
    //
    //  - CompHoldFormation.CompGetGizmosExtra() adds a "Hold Formation" Command_Toggle whose
    //    toggleAction lambda flips `_holdFormation` directly. `_holdFormation` is Scribe-saved
    //    (PostExposeData, "holdFormation") and read by combat AI to decide whether the pawn holds
    //    formation - not cosmetic.
    //  - CompForceExchange.CompGetGizmosExtra() adds a "Force Exchange" Command_Action whose action
    //    lambda calls the private instance method TryForceExchange(), which redistributes an
    //    ability-cooldown between the pawn and its current job target (SetCooldownTicks on both
    //    pawns) - a real simulation mutation affecting two pawns' combat cooldowns.
    //
    // Both lambdas capture only `this` (confirmed via ilspycmd -l c against the built
    // DynamicAnimeCombat.dll, Steam Workshop item 3775675828/1.6/Assemblies/
    // DynamicAnimeCombat.dll: neither CompHoldFormation nor CompForceExchange has a
    // <>c__DisplayClass, only the iterator state machine for CompGetGizmosExtra itself), so they
    // compile to plain private instance methods - registered via RegisterLambdaMethod, not
    // RegisterLambdaDelegate.
    //
    // CompHoldFormation.CompGetGizmosExtra contains two lambdas, in source order: ordinal 0 is the
    // Command_Toggle's isActive getter (`() => _holdFormation`), ordinal 1 is its toggleAction.
    // Only ordinal 1 mutates state; syncing ordinal 0 sends a command every frame the gizmo is
    // drawn and leaves the toggle itself unsynced. CompForceExchange.CompGetGizmosExtra has a
    // single lambda, its Command_Action action, so ordinal 0 is correct there.
    [MpCompatFor("tiuchnir.dac")]
    public class DynamicAnimeCombat
    {
        public DynamicAnimeCombat(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var holdFormationType = AccessTools.TypeByName("DynamicAnimeCombat.Components.CompHoldFormation");
            if (holdFormationType == null)
            {
                Log.Warning("MPCompat :: DynamicAnimeCombat - could not find type DynamicAnimeCombat.Components.CompHoldFormation, skipping");
            }
            else
            {
                MpCompat.RegisterLambdaMethod(holdFormationType, "CompGetGizmosExtra", MethodType.Normal, 1);
            }

            var forceExchangeType = AccessTools.TypeByName("DynamicAnimeCombat.Components.CompForceExchange");
            if (forceExchangeType == null)
            {
                Log.Warning("MPCompat :: DynamicAnimeCombat - could not find type DynamicAnimeCombat.Components.CompForceExchange, skipping");
            }
            else
            {
                MpCompat.RegisterLambdaMethod(forceExchangeType, "CompGetGizmosExtra", MethodType.Normal, 0);
            }

            InitLocalSettings(holdFormationType);
            InitSpiritCaches();
            InitSettingsInvertButton();
        }

        #region Settings window: invert hold formation on every pawn

        // Mod settings > "Vanilla mode: invert all" (CombatMod.InvertAllHoldFormation, called from
        // DoSettingsWindowContents) flips CompHoldFormation._holdFormation on every pawn of every map. Scribe-saved and
        // read by combat AI, but run from the window it flipped the clicking peer's pawns only (not idempotent, so
        // the settings file sync does not cover it). The call site is redirected to a synced wrapper (settings-sweep q13).
        private static MethodInfo invertAllMethod;
        private static Type combatModType;

        private static void InitSettingsInvertButton()
        {
            combatModType = AccessTools.TypeByName("DynamicAnimeCombat.CombatMod");
            invertAllMethod = combatModType == null ? null : AccessTools.DeclaredMethod(combatModType, "InvertAllHoldFormation");
            var window = combatModType == null ? null : AccessTools.DeclaredMethod(combatModType, "DoSettingsWindowContents");
            if (invertAllMethod == null || window == null)
            {
                Log.Warning("MPCompat :: DynamicAnimeCombat - could not find CombatMod.InvertAllHoldFormation/DoSettingsWindowContents, the invert button stays per peer");
                return;
            }

            MP.RegisterSyncMethod(typeof(DynamicAnimeCombat), nameof(SyncedInvertAllHoldFormation));
            MpCompat.harmony.Patch(window, transpiler: new HarmonyMethod(typeof(DynamicAnimeCombat), nameof(InvertButtonToWrapper)));
        }

        private static void SyncedInvertAllHoldFormation()
            => invertAllMethod.Invoke(LoadedModManager.runningModClasses[combatModType], null);

        // Stack at the call site: the mod instance. Outside a session the original runs.
        private static void InvertAllFromSettings(object mod)
        {
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand)
                SyncedInvertAllHoldFormation();
            else
                invertAllMethod.Invoke(mod, null);
        }

        private static IEnumerable<CodeInstruction> InvertButtonToWrapper(IEnumerable<CodeInstruction> instructions)
        {
            var wrapper = AccessTools.DeclaredMethod(typeof(DynamicAnimeCombat), nameof(InvertAllFromSettings));
            var replaced = 0;
            foreach (var ins in instructions)
            {
                if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt) && ins.operand is MethodInfo mi && mi == invertAllMethod)
                {
                    ins.opcode = OpCodes.Call;
                    ins.operand = wrapper;
                    replaced++;
                }
                yield return ins;
            }
            if (replaced != 1)
                Log.Warning($"MPCompat :: DynamicAnimeCombat - settings invert button: redirected {replaced} of 1 calls");
        }

        #endregion

        #region Per-pawn combat settings

        // CompHoldFormation's "local settings" gizmo opens LocalPawnSettingsWindow, whose Close() runs SaveSettings:
        // it writes the per-pawn overrides (parry/dodge/... disabled, base chances, flanking multiplier,
        // _hasLocalSettings - all scribed) into every selected pawn's CompHoldFormation through Traverse, on the
        // closing peer only. SettingsResolver reads them for combat (parry, dodge, counter-attack, deflect rolls), so
        // the pawns fought differently per peer (sync-lint proof ui-state). In MP the window's values are sent as one
        // synced call and the local write is skipped.
        private static Type holdFormationCompType;
        private static FieldInfo windowComps;
        private static FieldInfo[] windowFlagFields;
        private static FieldInfo[] windowTextFields;
        private static FieldInfo[] compFlagFields;
        private static FieldInfo[] compValueFields;
        private static FieldInfo compHasLocalSettings;
        private static readonly float[] valueMax = [100f, 100f, 500f];

        private static void InitLocalSettings(Type compType)
        {
            var windowType = AccessTools.TypeByName("DynamicAnimeCombat.Components.LocalPawnSettingsWindow");
            var saveSettings = AccessTools.DeclaredMethod("DynamicAnimeCombat.Components.LocalPawnSettingsWindow:SaveSettings");
            if (compType == null || windowType == null || saveSettings == null)
            {
                Log.Warning("MPCompat :: DynamicAnimeCombat - could not find LocalPawnSettingsWindow:SaveSettings, per-pawn combat settings are not synced");
                return;
            }

            holdFormationCompType = compType;
            windowFlagFields = new[]
            {
                "_partialBlockDisabled", "_counterAttackDisabled", "_danceDisabled", "_dodgeDisabled",
                "_rangedDodgeDisabled", "_parryDisabled", "_deflectDisabled", "_glancingBlowDisabled",
            }.Select(name => AccessTools.DeclaredField(windowType, name)).ToArray();
            windowTextFields = new[] { "_dodgeBaseChanceText", "_parryBaseChanceText", "_flankingMultiplierText" }
                .Select(name => AccessTools.DeclaredField(windowType, name)).ToArray();
            compFlagFields = new[]
            {
                "_partialBlockDisabled", "_counterAttackDisabled", "_localDanceDisabled", "_localDodgeDisabled",
                "_localRangedDodgeDisabled", "_localParryDisabled", "_localDeflectDisabled", "_localGlancingBlowDisabled",
            }.Select(name => AccessTools.DeclaredField(compType, name)).ToArray();
            compValueFields = new[] { "_localDodgeBaseChance", "_localParryBaseChance", "_localFlankingMultiplier" }
                .Select(name => AccessTools.DeclaredField(compType, name)).ToArray();
            compHasLocalSettings = AccessTools.DeclaredField(compType, "_hasLocalSettings");
            var compsField = AccessTools.DeclaredField(windowType, "_comps");

            if (compsField == null || compHasLocalSettings == null ||
                windowFlagFields.Concat(windowTextFields).Concat(compFlagFields).Concat(compValueFields).Any(f => f == null))
            {
                Log.Warning("MPCompat :: DynamicAnimeCombat - LocalPawnSettingsWindow/CompHoldFormation fields changed, per-pawn combat settings are not synced");
                return;
            }

            windowComps = compsField;
            MP.RegisterSyncMethod(typeof(DynamicAnimeCombat), nameof(SyncedSaveLocalSettings));
            MpCompat.harmony.Patch(saveSettings,
                prefix: new HarmonyMethod(typeof(DynamicAnimeCombat), nameof(PreSaveSettings)));
        }

        private static bool PreSaveSettings(Window __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            var pawns = new List<Pawn>();
            if (windowComps.GetValue(__instance) is IEnumerable comps)
            {
                foreach (var comp in comps)
                {
                    if ((comp as ThingComp)?.parent is Pawn pawn)
                        pawns.Add(pawn);
                }
            }

            var flags = windowFlagFields.Select(f => (bool)f.GetValue(__instance)).ToArray();
            var values = windowTextFields
                .Select(f => float.TryParse(f.GetValue(__instance) as string, out var v) ? v : float.NaN)
                .ToArray();
            if (pawns.Count > 0)
                SyncedSaveLocalSettings(pawns, flags, values);
            return false;
        }

        // Same writes as LocalPawnSettingsWindow.SaveSettings; NaN = the text field did not parse (left as it was).
        private static void SyncedSaveLocalSettings(List<Pawn> pawns, bool[] flags, float[] values)
        {
            if (pawns == null || flags == null || values == null ||
                flags.Length != compFlagFields.Length || values.Length != compValueFields.Length)
                return;

            foreach (var pawn in pawns)
            {
                var comp = pawn?.AllComps?.FirstOrDefault(c => holdFormationCompType.IsInstanceOfType(c));
                if (comp == null)
                    continue;
                for (var i = 0; i < flags.Length; i++)
                    compFlagFields[i].SetValue(comp, flags[i]);
                for (var i = 0; i < values.Length; i++)
                {
                    if (!float.IsNaN(values[i]))
                        compValueFields[i].SetValue(comp, Mathf.Clamp(values[i], 0f, valueMax[i]));
                }
                compHasLocalSettings.SetValue(comp, true);
            }
        }

        #endregion

        #region Fighting spirit caches

        // CompFightingSpirit caches its ResolvedSettings (global settings + the pawn's CompHoldFormation overrides)
        // and its max spirit (best body-part max health x multiplier) on first read and drops them only on spawn or
        // a mod settings change. The first read is often the interface (the comp's inspect string), so the viewing
        // peer froze the values of that frame - before a later per-pawn settings change or part loss - while the
        // others computed them at their first simulation read (parry/dodge thresholds, spirit regen and break)
        // (sync-lint proof ui-state). An interface read keeps its answer, the empty cache is put back afterwards.
        private static FieldInfo cachedSettingsField;
        private static FieldInfo cachedMaxSpiritField;

        private static void InitSpiritCaches()
        {
            var resolvedSettings = AccessTools.DeclaredPropertyGetter("DynamicAnimeCombat.Components.CompFightingSpirit:ResolvedSettings");
            var maxSpirit = AccessTools.DeclaredPropertyGetter("DynamicAnimeCombat.Components.CompFightingSpirit:MaxSpirit");
            cachedSettingsField = AccessTools.DeclaredField("DynamicAnimeCombat.Components.CompFightingSpirit:_cachedSettings");
            cachedMaxSpiritField = AccessTools.DeclaredField("DynamicAnimeCombat.Components.CompFightingSpirit:_cachedMaxSpirit");
            if (resolvedSettings == null || maxSpirit == null || cachedSettingsField == null || cachedMaxSpiritField == null)
            {
                Log.Warning("MPCompat :: DynamicAnimeCombat - could not find CompFightingSpirit caches, the interface keeps filling them");
                return;
            }

            MpCompat.harmony.Patch(resolvedSettings,
                prefix: new HarmonyMethod(typeof(DynamicAnimeCombat), nameof(PreResolvedSettings)),
                finalizer: new HarmonyMethod(typeof(DynamicAnimeCombat), nameof(FinalizeResolvedSettings)));
            MpCompat.harmony.Patch(maxSpirit,
                prefix: new HarmonyMethod(typeof(DynamicAnimeCombat), nameof(PreMaxSpirit)),
                finalizer: new HarmonyMethod(typeof(DynamicAnimeCombat), nameof(FinalizeMaxSpirit)));
        }

        private static void PreResolvedSettings(ThingComp __instance, out bool __state)
            => __state = MP.IsInMultiplayer && MP.InInterface && cachedSettingsField.GetValue(__instance) == null;

        private static Exception FinalizeResolvedSettings(Exception __exception, ThingComp __instance, bool __state)
        {
            if (__state)
                cachedSettingsField.SetValue(__instance, null);
            return __exception;
        }

        private static void PreMaxSpirit(ThingComp __instance, out bool __state)
            => __state = MP.IsInMultiplayer && MP.InInterface && (float)cachedMaxSpiritField.GetValue(__instance) < 0f;

        private static Exception FinalizeMaxSpirit(Exception __exception, ThingComp __instance, bool __state)
        {
            if (__state)
                cachedMaxSpiritField.SetValue(__instance, -1f);
            return __exception;
        }

        #endregion
    }
}
