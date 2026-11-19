using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Comforts by astryl</summary>
/// <remarks>
/// Gives every colonist a generated set of likes and dislikes (foods, apparel, a colour, a weapon
/// class, recreation kinds) that feed a pile of custom <c>ThoughtWorker</c>s, a custom
/// <c>Need</c>, and mood/mental-break hooks.
/// <para>
/// The generated preferences themselves are not saved: <c>PreferenceGenerator.Generate</c> rolls
/// them inside a <c>Rand.PushState</c> seeded from the pawn's <c>thingIDNumber</c> and the result
/// is kept in a client-local cache, so every client reproduces the same preferences without
/// touching the shared random stream. What *is* saved is the <c>ComfortsShiftTracker</c> game
/// component - the per-pawn preference drift and the player's manual edits - and the manual-edit
/// half of it is written straight out of the editor window's buttons with no sync layer.
/// </para>
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3743625015"/>
[MpCompatFor("astryl.comforts")]
public class Comforts
{
    // Comforts.ComfortsShiftTracker, a singleton GameComponent. Looked up again on the receiving
    // side rather than serialised, so the sync worker below needs its runtime type.
    private static Type shiftTrackerType;

    // Comforts.PrefOverride - the edited preference set the editor window hands to
    // ComfortsShiftTracker.SetOverride. Plain public fields, no base class we can lean on, so it
    // is serialised field by field. See SyncPrefOverride.
    private static FieldInfo[] prefOverrideFields;

    // Comforts.PreferenceUtility.InvalidateCache - see InvalidateCachePostfix.
    private static MethodInfo invalidateCacheMethod;

    public Comforts(ModContentPack mod)
    {
        shiftTrackerType = AccessTools.TypeByName("Comforts.ComfortsShiftTracker");
        if (shiftTrackerType == null)
        {
            Log.Warning("MPCompat :: Comforts - could not find type Comforts.ComfortsShiftTracker, skipping the preference editor patches");
            return;
        }

        invalidateCacheMethod = AccessTools.Method("Comforts.PreferenceUtility:InvalidateCache");
        if (invalidateCacheMethod == null)
        {
            Log.Warning("MPCompat :: Comforts - could not find Comforts.PreferenceUtility:InvalidateCache, skipping the preference editor patches");
            return;
        }

        MP.RegisterSyncWorker<GameComponent>(SyncShiftTracker, shiftTrackerType);

        #region The preference editor window

        // Dialog_EditComforts edits a client-local PrefOverride copy while it is open (that part
        // needs no syncing) and commits it from three buttons in DoWindowContents:
        //
        //   Apply       -> ComfortsShiftTracker.SetOverride(work)
        //   Reset       -> ComfortsShiftTracker.RemoveOverride(pawnId)
        //   ClearShifts -> ComfortsShiftTracker.ClearShiftsFor(pawnId)
        //
        // All three write the game component that ExposeData scribes, and the override decides
        // which preferences PreferenceUtility.Get hands to every PP_* ThoughtWorker - so an
        // unsynced edit gives the editing player's colonist different thoughts, a different mood
        // and a different mental-break roll from everyone else's copy of the same pawn.
        //
        // The window is not a sync target itself: each of these three is the method that actually
        // mutates, and each takes its operand as an argument, so they sync as-is with no context.
        // Nothing else in the mod calls them - the drift and grief hooks go through AddShift
        // instead, which runs from simulation and is deliberately left alone.
        if (TryResolvePrefOverrideFields())
        {
            MP.RegisterSyncWorker<object>(SyncPrefOverride, AccessTools.TypeByName("Comforts.PrefOverride"), shouldConstruct: true);
            SyncAndInvalidate("SetOverride");
        }

        SyncAndInvalidate("RemoveOverride");
        SyncAndInvalidate("ClearShiftsFor");

        #endregion

        #region Thought memory granted from the needs tab

        // IsekaiBridge.RefreshLevel is called from PreferenceUtility.Get, and Get runs from the UI
        // as well as from simulation - Need_Comforts.DrawOnGUI/ShowOnNeedList, the editor window
        // and every tooltip built by PreferenceUtility go through it. RefreshLevel compares the
        // pawn's Isekai Leveling level against prefs.isekaiLastLevel and, on an increase, grants
        // the PP_LeveledUp memory through MemoryHelper.GainOrRenew.
        //
        // prefs.isekaiLastLevel lives in the client-local preference cache and is seeded by
        // whichever call to Get happens first on that client, so whether the memory is granted at
        // all depends on who had the pawn's needs tab open across the level-up. A thought memory
        // is saved state, which makes this a desync rather than a cosmetic difference.
        //
        // There is no way to make the grant deterministic from out here - the trigger is a field
        // in a per-client cache, not anything shared - so the bridge is turned off in multiplayer.
        // The only thing lost is that one mood memory, and only for players who also run Isekai
        // Leveling; the "gain levels" want still shows and still counts in the Comforts need.
        var refreshLevelMethod = AccessTools.Method("Comforts.IsekaiBridge:RefreshLevel");
        if (refreshLevelMethod == null)
            Log.Warning("MPCompat :: Comforts - could not find Comforts.IsekaiBridge:RefreshLevel, skipping");
        else
            MpCompat.harmony.Patch(refreshLevelMethod,
                prefix: new HarmonyMethod(typeof(Comforts), nameof(DisableInMultiplayerPrefix)));

        // The client-local PawnPrefs cache also carries simulation timelines: PreferenceUtility.Get re-reads VAE
        // aspirations (extraFoods/extraJoy/extraWeapons), Rimpsyche interests and Chronicle story tags at most every
        // 2500 ticks (extrasTick/psycheTick/storyTick), and BuildIcons stamps lastSatisfied per category
        // (MarkSatisfied, read back through TicksSinceSatisfied by the icon states, Need_Comforts.NeedInterval's
        // CurLevel and the PP_* thought workers). The needs tab (ShowOnNeedList/DrawOnGUI), tooltips and the editor
        // window run both on the viewing peer between ticks, which moved that peer's refresh and satisfaction stamps
        // (sync-lint proof ui-state). In the interface Get now answers from the cache without refreshing (a missing
        // entry is generated - seeded, see above - and not stored) and MarkSatisfied stamps nothing. The editor's
        // InvalidateFor after Apply/Reset/ClearShifts is skipped there too: it dropped the pawn's entry (and its
        // stamps) on the clicking peer ahead of the synced command, whose InvalidateCachePostfix clears every peer.
        var getMethod = AccessTools.DeclaredMethod("Comforts.PreferenceUtility:Get", [typeof(Pawn)]);
        prefsCacheField = AccessTools.DeclaredField("Comforts.PreferenceUtility:cache");
        generateMethod = AccessTools.DeclaredMethod("Comforts.PreferenceGenerator:Generate", [typeof(Pawn)]);
        fromOverrideMethod = AccessTools.DeclaredMethod("Comforts.PreferenceGenerator:FromOverride");
        overrideForMethod = AccessTools.DeclaredMethod(shiftTrackerType, "OverrideFor", [typeof(int)]);
        var markSatisfiedMethod = AccessTools.DeclaredMethod("Comforts.PreferenceUtility:MarkSatisfied");
        var invalidateForMethod = AccessTools.DeclaredMethod("Comforts.PreferenceUtility:InvalidateFor");
        if (getMethod == null || prefsCacheField == null || generateMethod == null || fromOverrideMethod == null || overrideForMethod == null || markSatisfiedMethod == null || invalidateForMethod == null)
            Log.Warning("MPCompat :: Comforts - could not find PreferenceUtility:Get/MarkSatisfied/InvalidateFor or the generator, the interface keeps refreshing the preference cache");
        else
        {
            MpCompat.harmony.Patch(getMethod,
                prefix: new HarmonyMethod(typeof(Comforts), nameof(PreGetInInterface)));
            MpCompat.harmony.Patch(markSatisfiedMethod,
                prefix: new HarmonyMethod(typeof(Comforts), nameof(SkipInInterface)));
            MpCompat.harmony.Patch(invalidateForMethod,
                prefix: new HarmonyMethod(typeof(Comforts), nameof(SkipInInterface)));
        }

        #region The preference cache across a join

        // The same cache is never saved and ComfortsShiftTracker.FinalizeInit clears it: a joining client (or a resync)
        // starts with no entries while the host keeps its lastSatisfied stamps, refresh ticks and refreshed extras, so the
        // client's Need_Comforts CurLevel and PP_* thoughts drift until every stamp is renewed, and its 2500-tick refresh
        // phase stays offset from the host's for good (ISSUES #433 lead). In multiplayer the tracker's ExposeData also
        // saves every cached PawnPrefs (all fields, by reflection); a load puts them back after FinalizeInit's clear. The
        // mod settings' WriteSettings (closing the settings window, one player) no longer clears the cache in MP.
        if (prefsCacheField != null && TryResolvePawnPrefsFields())
        {
            var exposeData = AccessTools.DeclaredMethod(shiftTrackerType, "ExposeData");
            var finalizeInit = AccessTools.DeclaredMethod(shiftTrackerType, "FinalizeInit");
            if (exposeData == null || finalizeInit == null)
                Log.Warning("MPCompat :: Comforts - could not find ComfortsShiftTracker.ExposeData/FinalizeInit, the preference cache is not saved for joining players");
            else
            {
                MpCompat.harmony.Patch(exposeData, postfix: new HarmonyMethod(typeof(Comforts), nameof(PostShiftTrackerExposeData)));
                MpCompat.harmony.Patch(finalizeInit, postfix: new HarmonyMethod(typeof(Comforts), nameof(PostShiftTrackerFinalizeInit)));
            }

            var writeSettings = AccessTools.DeclaredMethod("Comforts.ComfortsMod:WriteSettings");
            if (writeSettings == null)
                Log.Warning("MPCompat :: Comforts - could not find ComfortsMod.WriteSettings, closing the mod settings keeps clearing one player's preference cache");
            else
                MpCompat.harmony.Patch(writeSettings, transpiler: new HarmonyMethod(typeof(Comforts), nameof(ReplaceSettingsInvalidate)));
        }

        #endregion

        #endregion

        #region Not patched

        // Left deliberately unpatched: ComfortsMod.Settings is per client and is read from
        // simulation rather than only from the settings window.
        //
        // techLevelLock, genderLockMode, quirksEnabled and maxQuirks all feed
        // PreferenceGenerator.Generate, which is what fills the preference cache - so two players
        // on different settings generate different likes for the same pawn and therefore get
        // different PP_* thoughts out of the same save. positiveOnly gates the branch in
        // Patch_Thing_Ingested that strips the vanilla "ate food" memories and adds
        // PP_AteDislikedFood, and maxComforts caps PreferenceUtility.ActiveCats, which reaches
        // Need_Comforts.NeedInterval through BuildIcons and ends up as the need's saved CurLevel.
        //
        // The settings are not part of the save and there is no single entry point that could
        // stand in for them, so until the mod reads them through shared state every player in a
        // session has to be on identical Comforts settings.

        #endregion
    }

    /// <summary>
    /// Registers one <c>ComfortsShiftTracker</c> mutator for syncing and hangs the cache drop off
    /// it, warning instead of throwing if it is missing - a wrong AccessTools string would
    /// otherwise be a startup exception in every session.
    /// </summary>
    private static void SyncAndInvalidate(string methodName)
    {
        var method = AccessTools.DeclaredMethod(shiftTrackerType, methodName);

        if (method == null)
        {
            Log.Warning($"MPCompat :: Comforts - could not find ComfortsShiftTracker:{methodName}, skipping");
            return;
        }

        MP.RegisterSyncMethod(method);

        // The editor window drops the edited pawn out of PreferenceUtility's cache itself, but it
        // only does so on the client that pressed the button - everyone else would keep serving
        // the pre-edit preferences to the ThoughtWorkers until something else invalidated them.
        //
        // The postfix clears the whole cache rather than the one pawn, because that needs no
        // argument and so does not depend on the mod's parameter names, and because it is cheap
        // and deterministic: every entry is regenerated on demand from the same seeded roll. On the
        // issuing client's interface call (body skipped by MP) it does nothing - see the postfix.
        MpCompat.harmony.Patch(method,
            postfix: new HarmonyMethod(typeof(Comforts), nameof(InvalidateCachePostfix)));
    }

    /// <summary>
    /// Resolves every field of <c>PrefOverride</c> up front. All or nothing: if one is missing or
    /// has a type the sync worker cannot write, the override sync is skipped entirely rather than
    /// shipping a half-serialised preference set.
    /// </summary>
    private static bool TryResolvePrefOverrideFields()
    {
        var type = AccessTools.TypeByName("Comforts.PrefOverride");

        if (type == null)
        {
            Log.Warning("MPCompat :: Comforts - could not find type Comforts.PrefOverride, skipping the preference override sync");
            return false;
        }

        var names = new[]
        {
            "pawnId",
            "likedFoods",
            "dislikedFood",
            "likedApparel",
            "hasColor",
            "colorR",
            "colorG",
            "colorB",
            "likedColorLabel",
            "colorFromIdeology",
            "hasWeaponPref",
            "prefersMelee",
            "strongClassPref",
            "weaponSpecific",
            "likedWeapons",
            "likedJoyKinds",
            "lovesNature",
            "lovesPreaching",
            "wantsRole",
            "wantsLevels",
            "wantsFineLoot",
            "quirks",
        };

        var fields = new FieldInfo[names.Length];

        for (var i = 0; i < names.Length; i++)
        {
            var field = AccessTools.Field(type, names[i]);

            if (field == null)
            {
                Log.Warning($"MPCompat :: Comforts - could not find Comforts.PrefOverride:{names[i]}, skipping the preference override sync");
                return false;
            }

            if (field.FieldType != typeof(int) && field.FieldType != typeof(float) &&
                field.FieldType != typeof(bool) && field.FieldType != typeof(string) &&
                field.FieldType != typeof(List<string>))
            {
                Log.Warning($"MPCompat :: Comforts - Comforts.PrefOverride:{names[i]} has unexpected type {field.FieldType}, skipping the preference override sync");
                return false;
            }

            fields[i] = field;
        }

        prefOverrideFields = fields;
        return true;
    }

    private static bool DisableInMultiplayerPrefix() => !MP.IsInMultiplayer;

    // Not on the issuing client's interface call (MP skipped the body there): the cache also holds the refresh and
    // satisfaction stamps, so it is cleared only when the command executes, on every peer at the same tick.
    private static void InvalidateCachePostfix()
    {
        if (MP.IsInMultiplayer && MP.InInterface)
            return;
        invalidateCacheMethod.Invoke(null, Array.Empty<object>());
    }

    private static FieldInfo prefsCacheField;
    private static MethodInfo generateMethod;
    private static MethodInfo fromOverrideMethod;
    private static MethodInfo overrideForMethod;

    private static bool PreGetInInterface(Pawn pawn, ref object __result)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface)
            return true;
        if (pawn == null || pawn.Dead || pawn.story == null || !pawn.RaceProps.Humanlike)
            return true;

        if (prefsCacheField.GetValue(null) is System.Collections.IDictionary cache && cache.Contains(pawn.thingIDNumber))
        {
            __result = cache[pawn.thingIDNumber];
            return false;
        }

        var tracker = Current.Game?.components?.FirstOrDefault(c => c.GetType() == shiftTrackerType);
        var prefOverride = tracker == null ? null : overrideForMethod.Invoke(tracker, [pawn.thingIDNumber]);
        __result = prefOverride != null
            ? fromOverrideMethod.Invoke(null, [pawn, prefOverride])
            : generateMethod.Invoke(null, [pawn]);
        return false;
    }

    private static bool SkipInInterface() => !MP.IsInMultiplayer || !MP.InInterface;

    private static Type pawnPrefsType;
    private static FieldInfo[] pawnPrefsFields;
    private static List<CachedPrefs> loadedPrefs;

    private static readonly HashSet<Type> ScribedValueTypes = [typeof(int), typeof(bool), typeof(float), typeof(string), typeof(Color)];

    private static bool TryResolvePawnPrefsFields()
    {
        pawnPrefsType = AccessTools.TypeByName("Comforts.PawnPrefs");
        if (pawnPrefsType == null)
        {
            Log.Warning("MPCompat :: Comforts - could not find type Comforts.PawnPrefs, the preference cache is not saved for joining players");
            return false;
        }

        var fields = pawnPrefsType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        foreach (var field in fields)
        {
            var type = field.FieldType;
            if (ScribedValueTypes.Contains(type) || type == typeof(ThingDef) || type == typeof(List<ThingDef>) ||
                type == typeof(List<JoyKindDef>) || type == typeof(List<string>) || type == typeof(HashSet<string>) ||
                type == typeof(Dictionary<string, int>))
                continue;

            Log.Warning($"MPCompat :: Comforts - PawnPrefs.{field.Name} has unexpected type {type}, the preference cache is not saved for joining players");
            return false;
        }

        pawnPrefsFields = fields;
        return true;
    }

    private static void PostShiftTrackerExposeData()
    {
        if (Scribe.mode == LoadSaveMode.Saving)
        {
            if (!MP.IsInMultiplayer || prefsCacheField.GetValue(null) is not System.Collections.IDictionary cache)
                return;
            var entries = new List<CachedPrefs>();
            foreach (System.Collections.DictionaryEntry entry in cache)
                entries.Add(new CachedPrefs { pawnId = (int)entry.Key, prefs = entry.Value });
            Scribe_Collections.Look(ref entries, "mpCompatPrefsCache", LookMode.Deep);
        }
        else if (Scribe.mode == LoadSaveMode.LoadingVars)
        {
            List<CachedPrefs> entries = null;
            Scribe_Collections.Look(ref entries, "mpCompatPrefsCache", LookMode.Deep);
            loadedPrefs = entries;
        }
    }

    // FinalizeInit cleared the cache; refill it from the save. A save without the node leaves it cleared.
    private static void PostShiftTrackerFinalizeInit()
    {
        var entries = loadedPrefs;
        loadedPrefs = null;
        if (entries == null || prefsCacheField.GetValue(null) is not System.Collections.IDictionary cache)
            return;

        cache.Clear();
        foreach (var entry in entries)
            if (entry?.prefs != null)
                cache[entry.pawnId] = entry.prefs;
    }

    private static IEnumerable<CodeInstruction> ReplaceSettingsInvalidate(IEnumerable<CodeInstruction> instr)
        => instr.ReplaceMethod(invalidateCacheMethod,
            AccessTools.DeclaredMethod(typeof(Comforts), nameof(InvalidateCacheOutsideMultiplayer)),
            expectedReplacements: 1);

    private static void InvalidateCacheOutsideMultiplayer()
    {
        if (!MP.IsInMultiplayer)
            invalidateCacheMethod.Invoke(null, Array.Empty<object>());
    }

    public class CachedPrefs : IExposable
    {
        public int pawnId;
        public object prefs;

        public void ExposeData()
        {
            if (Scribe.mode != LoadSaveMode.Saving && Scribe.mode != LoadSaveMode.LoadingVars)
                return;

            Scribe_Values.Look(ref pawnId, "pawnId");
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                prefs = Activator.CreateInstance(pawnPrefsType);
            if (!Scribe.EnterNode("prefs"))
                return;
            try
            {
                foreach (var field in pawnPrefsFields)
                    ExposeField(field);
            }
            finally
            {
                Scribe.ExitNode();
            }
        }

        private void ExposeField(FieldInfo field)
        {
            var type = field.FieldType;
            var name = field.Name;
            if (type == typeof(int)) Look<int>(field, name);
            else if (type == typeof(bool)) Look<bool>(field, name);
            else if (type == typeof(float)) Look<float>(field, name);
            else if (type == typeof(string)) Look<string>(field, name);
            else if (type == typeof(Color)) Look<Color>(field, name);
            else if (type == typeof(ThingDef))
            {
                var value = (ThingDef)field.GetValue(prefs);
                Scribe_Defs.Look(ref value, name);
                if (Scribe.mode == LoadSaveMode.LoadingVars) field.SetValue(prefs, value);
            }
            else if (type == typeof(List<ThingDef>)) LookList<ThingDef>(field, name, LookMode.Def);
            else if (type == typeof(List<JoyKindDef>)) LookList<JoyKindDef>(field, name, LookMode.Def);
            else if (type == typeof(List<string>)) LookList<string>(field, name, LookMode.Value);
            else if (type == typeof(HashSet<string>))
            {
                var value = (HashSet<string>)field.GetValue(prefs);
                Scribe_Collections.Look(ref value, name, LookMode.Value);
                if (Scribe.mode == LoadSaveMode.LoadingVars) field.SetValue(prefs, value ?? []);
            }
            else if (type == typeof(Dictionary<string, int>))
            {
                var value = (Dictionary<string, int>)field.GetValue(prefs);
                Scribe_Collections.Look(ref value, name, LookMode.Value, LookMode.Value);
                if (Scribe.mode == LoadSaveMode.LoadingVars) field.SetValue(prefs, value ?? new Dictionary<string, int>());
            }
        }

        private void Look<T>(FieldInfo field, string name)
        {
            var value = (T)field.GetValue(prefs);
            // forceSave: a missing node would load as default(T), not the field's initial value (-999999 stamps).
            Scribe_Values.Look(ref value, name, default, forceSave: true);
            if (Scribe.mode == LoadSaveMode.LoadingVars) field.SetValue(prefs, value);
        }

        private void LookList<T>(FieldInfo field, string name, LookMode mode)
        {
            var value = (List<T>)field.GetValue(prefs);
            Scribe_Collections.Look(ref value, name, mode);
            if (Scribe.mode == LoadSaveMode.LoadingVars) field.SetValue(prefs, value ?? []);
        }
    }

    private static void SyncShiftTracker(SyncWorker sync, ref GameComponent comp)
    {
        // Singleton, so there is nothing to write - the reader looks it up again.
        if (!sync.isWriting)
            comp = Current.Game?.components?.FirstOrDefault(c => c.GetType() == shiftTrackerType);
    }

    // MP constructs the instance for us (shouldConstruct), which runs PrefOverride's own field
    // initialisers, so every list field is non-null before this is called.
    private static void SyncPrefOverride(SyncWorker sync, ref object obj)
    {
        foreach (var field in prefOverrideFields)
        {
            if (field.FieldType == typeof(int))
            {
                if (sync.isWriting)
                    sync.Write((int)field.GetValue(obj));
                else
                    field.SetValue(obj, sync.Read<int>());
            }
            else if (field.FieldType == typeof(float))
            {
                if (sync.isWriting)
                    sync.Write((float)field.GetValue(obj));
                else
                    field.SetValue(obj, sync.Read<float>());
            }
            else if (field.FieldType == typeof(bool))
            {
                if (sync.isWriting)
                    sync.Write((bool)field.GetValue(obj));
                else
                    field.SetValue(obj, sync.Read<bool>());
            }
            else if (field.FieldType == typeof(string))
            {
                // The mod treats null and empty the same everywhere it reads these (dislikedFood
                // and likedColorLabel both go through NullOrEmpty checks), so an empty string
                // stands in for null on the wire and is turned back into null on arrival.
                if (sync.isWriting)
                {
                    sync.Write((string)field.GetValue(obj) ?? string.Empty);
                }
                else
                {
                    var text = sync.Read<string>();
                    field.SetValue(obj, string.IsNullOrEmpty(text) ? null : text);
                }
            }
            else
            {
                // Written as a length plus the entries rather than as a List<string>, so the
                // serialisation does not depend on MP's collection support for a type it only
                // ever sees through this worker.
                if (sync.isWriting)
                {
                    var list = (List<string>)field.GetValue(obj);
                    sync.Write(list?.Count ?? 0);

                    if (list != null)
                        foreach (var entry in list)
                            sync.Write(entry ?? string.Empty);
                }
                else
                {
                    var count = sync.Read<int>();
                    var list = new List<string>(count);

                    for (var i = 0; i < count; i++)
                        list.Add(sync.Read<string>());

                    field.SetValue(obj, list);
                }
            }
        }
    }
}
