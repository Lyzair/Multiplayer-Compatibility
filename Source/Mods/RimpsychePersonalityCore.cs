using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Rimpsyche - Personality Core by Maux36</summary>
/// <see href="https://github.com/jagerguy36/Rimpsyche"/>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3535112473"/>
[MpCompatFor("maux36.rimpsyche")]
public class RimpsychePersonalityCore
{
    private static MethodInfo compPsycheGetter;
    private static MethodInfo personalityGetter;
    private static MethodInfo interestsGetter;
    private static MethodInfo sexualityGetter;

    private static AccessTools.FieldRef<object, Pawn> personalityTrackerPawnField;
    private static AccessTools.FieldRef<object, Pawn> interestTrackerPawnField;
    private static AccessTools.FieldRef<object, Pawn> sexualityTrackerPawnField;

    private static MethodInfo personalityInitializeMethod;
    private static MethodInfo personalityDirtyCacheMethod;

    private static FieldInfo compPsycheSexualityField;
    private static FieldInfo sexualityShouldValidateField;

    private static Type interestType;
    private static AccessTools.FieldRef<object, string> interestNameField;
    private static FieldInfo interestListField;

    private static Type prefEntryType;

    // #293: lazy generation from interface reads
    private static Type sexualityTrackerType;
    private static ConstructorInfo sexualityTrackerConstructor;
    private static MethodInfo sexualityInitializeMethod;
    private static MethodInfo getPreferenceRawMethod;
    private static readonly ConditionalWeakTable<object, object> interfaceSexuality = new();

    // #292: preference editors work on a copy, committed through the synced SetPreference
    private static MethodInfo setPreferenceMethod;
    private static Type prefEntryListType;
    private static Pawn editingPawn;
    private static readonly Dictionary<(object tracker, string defName), PreferenceEdit> preferenceEdits = new();

    private class PreferenceEdit
    {
        public object tracker;
        public Def def;
        public IList working;
        public IList sent;
    }
    private static ConstructorInfo prefEntryConstructor;
    private static AccessTools.FieldRef<object, string> prefEntryStringKeyField;
    private static AccessTools.FieldRef<object, int> prefEntryIntKeyField;
    private static AccessTools.FieldRef<object, float> prefEntryTargetField;
    private static AccessTools.FieldRef<object, float> prefEntryImportanceField;

    public RimpsychePersonalityCore(ModContentPack mod) => LongEventHandler.ExecuteWhenFinished(LatePatch);

    private static void LatePatch()
    {
        var compPsycheType = AccessTools.TypeByName("Maux36.RimPsyche.CompPsyche");
        var personalityTrackerType = AccessTools.TypeByName("Maux36.RimPsyche.Pawn_PersonalityTracker");
        var interestTrackerType = AccessTools.TypeByName("Maux36.RimPsyche.Pawn_InterestTracker");
        sexualityTrackerType = AccessTools.TypeByName("Maux36.RimPsyche.Pawn_SexualityTracker");
        interestType = AccessTools.TypeByName("Maux36.RimPsyche.Interest");
        prefEntryType = AccessTools.TypeByName("Maux36.RimPsyche.PrefEntry");

        if (compPsycheType == null || personalityTrackerType == null || interestTrackerType == null || sexualityTrackerType == null || interestType == null)
        {
            Log.Warning("MPCompat :: Rimpsyche - could not find the psyche types, skipping");
            return;
        }

        compPsycheGetter = AccessTools.DeclaredMethod("Maux36.RimPsyche.PsycheCacheManager:GetCompPsycheCached");
        personalityGetter = AccessTools.DeclaredPropertyGetter(compPsycheType, "Personality");
        interestsGetter = AccessTools.DeclaredPropertyGetter(compPsycheType, "Interests");
        sexualityGetter = AccessTools.DeclaredPropertyGetter(compPsycheType, "Sexuality");

        personalityTrackerPawnField = AccessTools.FieldRefAccess<Pawn>(personalityTrackerType, "pawn");
        interestTrackerPawnField = AccessTools.FieldRefAccess<Pawn>(interestTrackerType, "pawn");
        sexualityTrackerPawnField = AccessTools.FieldRefAccess<Pawn>(sexualityTrackerType, "pawn");

        personalityInitializeMethod = AccessTools.DeclaredMethod(personalityTrackerType, "Initialize");
        personalityDirtyCacheMethod = AccessTools.DeclaredMethod(personalityTrackerType, "DirtyCache");

        interestNameField = AccessTools.FieldRefAccess<string>(interestType, "name");
        interestListField = AccessTools.DeclaredField("Maux36.RimPsyche.RimpsycheDatabase:InterestList");

        MP.RegisterSyncWorker<IExposable>(SyncPersonalityTracker, personalityTrackerType);
        MP.RegisterSyncWorker<IExposable>(SyncInterestTracker, interestTrackerType);
        MP.RegisterSyncWorker<IExposable>(SyncSexualityTracker, sexualityTrackerType);
        MP.RegisterSyncWorker<object>(SyncInterest, interestType);

        MP.RegisterSyncMethod(AccessTools.DeclaredMethod(personalityTrackerType, "SetFacetValue"));
        MP.RegisterSyncMethod(AccessTools.DeclaredMethod(personalityTrackerType, "SetPersonalityRating"));
        MP.RegisterSyncMethod(AccessTools.DeclaredMethod(interestTrackerType, "SetInterestScore"));
        MP.RegisterSyncMethod(AccessTools.DeclaredMethod(sexualityTrackerType, "SetmKinsey"));
        MP.RegisterSyncMethod(AccessTools.DeclaredMethod(sexualityTrackerType, "SetAttraction"));
        MP.RegisterSyncMethod(AccessTools.DeclaredMethod(sexualityTrackerType, "SetSexdrive"));

        if (prefEntryType != null)
        {
            prefEntryConstructor = AccessTools.DeclaredConstructor(prefEntryType, Type.EmptyTypes);
            prefEntryStringKeyField = AccessTools.FieldRefAccess<string>(prefEntryType, "stringKey");
            prefEntryIntKeyField = AccessTools.FieldRefAccess<int>(prefEntryType, "intKey");
            prefEntryTargetField = AccessTools.FieldRefAccess<float>(prefEntryType, "target");
            prefEntryImportanceField = AccessTools.FieldRefAccess<float>(prefEntryType, "importance");

            MP.RegisterSyncWorker<IExposable>(SyncPrefEntry, prefEntryType);
            MP.RegisterSyncMethod(AccessTools.DeclaredMethod(sexualityTrackerType, "SetPreference"));
        }

        MP.RegisterSyncMethod(AccessTools.DeclaredMethod(compPsycheType, "InjectPsycheData")).ExposeParameter(0);

        MP.RegisterSyncMethod(typeof(RimpsychePersonalityCore), nameof(SyncedResetPsyche));

        MpCompat.harmony.Patch(personalityInitializeMethod,
            prefix: new HarmonyMethod(typeof(RimpsychePersonalityCore), nameof(PreInitializePersonality)));
        MpCompat.harmony.Patch(AccessTools.DeclaredMethod(personalityTrackerType, "SetFacetValue"),
            postfix: new HarmonyMethod(typeof(RimpsychePersonalityCore), nameof(PostSetFacetValue)));

        // A sexuality trait gained or lost in simulation only flags the tracker (shouldValidate); the next read of
        // CompPsyche.Sexuality re-derives the orientation from the traits and rolls kinsey/attraction with Verse.Rand.
        // That read is usually the interface (psyche card, Word of Love targeting, tooltips) on whichever peer
        // looks first, so only that peer re-rolled (sync-lint 0.8.24 r2). Validate right away in simulation.
        compPsycheSexualityField = AccessTools.DeclaredField(compPsycheType, "sexuality");
        sexualityShouldValidateField = AccessTools.DeclaredField(sexualityTrackerType, "shouldValidate");
        var dirtyTraitCache = AccessTools.DeclaredMethod(compPsycheType, "DirtyTraitCache", [typeof(TraitDef)]);
        if (compPsycheSexualityField == null || sexualityShouldValidateField == null || dirtyTraitCache == null || sexualityGetter == null)
            Log.Warning("MPCompat :: Rimpsyche - could not find CompPsyche.DirtyTraitCache/sexuality or Pawn_SexualityTracker.shouldValidate, sexuality trait changes are validated on first read");
        else
            MpCompat.harmony.Patch(dirtyTraitCache,
                postfix: new HarmonyMethod(typeof(RimpsychePersonalityCore), nameof(PostDirtyTraitCache)));

        PatchInterfaceGeneration(compPsycheType);
        PatchPersonalityInterestGeneration(compPsycheType, personalityTrackerType, interestTrackerType);
        PatchPreferenceEditors();
    }

    // CompPsyche.Sexuality creates and initializes a missing tracker (Initialize rolls kinsey, attraction and sex drive
    // with Verse.Rand) and validates a flagged one on read; Pawn_SexualityTracker.GetPreference runs the def worker's
    // TryGenerate (Rand) for a preference not generated yet and stores it. Read first by the interface (Word of Love
    // targeting, psyche card, tooltips, the edit popup), the reading peer alone rolled and kept the values (ISSUES
    // #293). In MP interface code neither generates nor stores: a missing tracker is answered with a throwaway one that
    // is never stored, a flagged one is returned unvalidated (#282 validates in simulation right away) and a missing
    // preference reads as none. Simulation reads generate on every peer alike.
    private static void PatchInterfaceGeneration(Type compPsycheType)
    {
        sexualityTrackerConstructor = AccessTools.DeclaredConstructor(sexualityTrackerType, [typeof(Pawn), compPsycheType]);
        sexualityInitializeMethod = AccessTools.DeclaredMethod(sexualityTrackerType, "Initialize", [typeof(bool), typeof(bool)]);
        if (sexualityGetter == null || compPsycheSexualityField == null || sexualityShouldValidateField == null ||
            sexualityTrackerConstructor == null || sexualityInitializeMethod == null)
            Log.Warning("MPCompat :: Rimpsyche - could not find CompPsyche.Sexuality or the Pawn_SexualityTracker constructor/Initialize, the interface can still generate a pawn's sexuality");
        else
            MpCompat.harmony.Patch(sexualityGetter,
                prefix: new HarmonyMethod(typeof(RimpsychePersonalityCore), nameof(PreSexualityGetter)));

        if (prefEntryType == null)
            return;

        var getPreference = AccessTools.DeclaredMethod(sexualityTrackerType, "GetPreference");
        getPreferenceRawMethod = AccessTools.DeclaredMethod(sexualityTrackerType, "GetPreferenceRaw");
        if (getPreference == null || getPreferenceRawMethod == null)
            Log.Warning("MPCompat :: Rimpsyche - could not find Pawn_SexualityTracker.GetPreference/GetPreferenceRaw, the interface can still generate preferences");
        else
            MpCompat.harmony.Patch(getPreference,
                prefix: new HarmonyMethod(typeof(RimpsychePersonalityCore), nameof(PreGetPreference)));
    }

    private static bool PreSexualityGetter(ThingComp __instance, ref object __result)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface)
            return true;

        var sexuality = compPsycheSexualityField.GetValue(__instance);
        if (sexuality != null)
        {
            if (!(bool)sexualityShouldValidateField.GetValue(sexuality))
                return true;
            __result = sexuality;
            return false;
        }

        __result = interfaceSexuality.GetValue(__instance, CreateInterfaceSexuality);
        return false;
    }

    private static object CreateInterfaceSexuality(object comp)
    {
        var tracker = sexualityTrackerConstructor.Invoke([((ThingComp)comp).parent as Pawn, comp]);
        Rand.PushState();
        try
        {
            sexualityInitializeMethod.Invoke(tracker, [false, true]);
        }
        finally
        {
            Rand.PopState();
        }

        return tracker;
    }

    // CompPsyche.Personality and .Interests have the same shape: nothing creates them at pawn generation, the first
    // read creates the tracker and Initialize() rolls the facets (Rand.Range/Gaussian) and interest scores (Rand.Range,
    // from the personality). A pawn first read by the interface (psyche tab, edit popup, tooltips, social cards of a
    // visitor, quest or trade pawn simulation has not evaluated yet) got its personality and interests from that
    // peer's interface Rand and kept them; the other peers rolled them later in simulation, so thoughts, opinions and
    // interaction outcomes diverged (sync-lint ui-state, low confidence). Answered like Sexuality (#293): in MP
    // interface code a missing tracker is a throwaway one, never stored; edits go through the synced setters, whose
    // tracker sync worker resolves the pawn's real (simulation-created) tracker.
    private static FieldInfo compPsychePersonalityField;
    private static FieldInfo compPsycheInterestsField;
    private static ConstructorInfo personalityTrackerConstructor;
    private static ConstructorInfo interestTrackerConstructor;
    private static MethodInfo interestInitializeMethod;
    private static readonly ConditionalWeakTable<object, object> interfacePersonality = new();
    private static readonly ConditionalWeakTable<object, object> interfaceInterests = new();

    private static void PatchPersonalityInterestGeneration(Type compPsycheType, Type personalityTrackerType, Type interestTrackerType)
    {
        compPsychePersonalityField = AccessTools.DeclaredField(compPsycheType, "personality");
        compPsycheInterestsField = AccessTools.DeclaredField(compPsycheType, "interests");
        personalityTrackerConstructor = AccessTools.DeclaredConstructor(personalityTrackerType, [typeof(Pawn), compPsycheType]);
        interestTrackerConstructor = AccessTools.DeclaredConstructor(interestTrackerType, [typeof(Pawn), compPsycheType]);
        interestInitializeMethod = AccessTools.DeclaredMethod(interestTrackerType, "Initialize");

        if (personalityGetter == null || compPsychePersonalityField == null || personalityTrackerConstructor == null || personalityInitializeMethod == null)
            Log.Warning("MPCompat :: Rimpsyche - could not find CompPsyche.Personality or the Pawn_PersonalityTracker constructor/Initialize, the interface can still generate a pawn's personality");
        else
            MpCompat.harmony.Patch(personalityGetter,
                prefix: new HarmonyMethod(typeof(RimpsychePersonalityCore), nameof(PrePersonalityGetter)));

        if (interestsGetter == null || compPsycheInterestsField == null || interestTrackerConstructor == null || interestInitializeMethod == null)
            Log.Warning("MPCompat :: Rimpsyche - could not find CompPsyche.Interests or the Pawn_InterestTracker constructor/Initialize, the interface can still generate a pawn's interests");
        else
            MpCompat.harmony.Patch(interestsGetter,
                prefix: new HarmonyMethod(typeof(RimpsychePersonalityCore), nameof(PreInterestsGetter)));

        // Pawn_InterestTracker.GetOrGenerateInterestScore rolls (Rand.Range) and stores a score for an interest the saved
        // tracker has no entry for - an interest added after the save (Rimpsyche update, a compat sub-mod like Talking
        // Isn't Everything) or a pawn whose psyche was injected from a preset made without it. The first reader is
        // usually the psyche card / edit popup (GenerateSortedInterestData reads every interest), so that peer stored its
        // own roll and the others rolled theirs later in simulation (conversation topics, interest-weighted opinions).
        // In MP the roll is made on a state seeded from the pawn and the interest name: every peer and every caller
        // (interface, simulation, the throwaway interface trackers) gets the same score.
        var generateInterestScore = AccessTools.DeclaredMethod(interestTrackerType, "GenerateInterestScore");
        if (generateInterestScore == null)
            Log.Warning("MPCompat :: Rimpsyche - could not find Pawn_InterestTracker.GenerateInterestScore, a missing interest score is rolled by its first reader");
        else
            MpCompat.harmony.Patch(generateInterestScore,
                prefix: new HarmonyMethod(typeof(RimpsychePersonalityCore), nameof(PreGenerateInterestScore)),
                finalizer: new HarmonyMethod(typeof(RimpsychePersonalityCore), nameof(FinalizeGenerateInterestScore)));
    }

    private static void PreGenerateInterestScore(object __instance, string __0, ref bool __state)
    {
        __state = false;
        if (!MP.IsInMultiplayer)
            return;

        var pawn = interestTrackerPawnField(__instance);
        Rand.PushState(Gen.HashCombineInt(pawn?.thingIDNumber ?? 0, GenText.StableStringHash(__0 ?? string.Empty)));
        __state = true;
    }

    private static Exception FinalizeGenerateInterestScore(Exception __exception, bool __state)
    {
        if (__state)
            Rand.PopState();
        return __exception;
    }

    private static bool PrePersonalityGetter(ThingComp __instance, ref object __result)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface || compPsychePersonalityField.GetValue(__instance) != null)
            return true;

        __result = interfacePersonality.GetValue(__instance, comp => CreateInterfaceTracker(comp, personalityTrackerConstructor, personalityInitializeMethod));
        return false;
    }

    private static bool PreInterestsGetter(ThingComp __instance, ref object __result)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface || compPsycheInterestsField.GetValue(__instance) != null)
            return true;

        __result = interfaceInterests.GetValue(__instance, comp => CreateInterfaceTracker(comp, interestTrackerConstructor, interestInitializeMethod));
        return false;
    }

    private static object CreateInterfaceTracker(object comp, ConstructorInfo constructor, MethodInfo initialize)
    {
        var tracker = constructor.Invoke([((ThingComp)comp).parent as Pawn, comp]);
        Rand.PushState();
        try
        {
            initialize.Invoke(tracker, [null]);
        }
        finally
        {
            Rand.PopState();
        }

        return tracker;
    }

    private static bool PreGetPreference(object __instance, object __0, ref object __result)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface || __0 is not Def prefDef)
            return true;

        var stored = (IDictionary)getPreferenceRawMethod.Invoke(__instance, Array.Empty<object>());
        var live = stored != null && stored.Contains(prefDef.defName) ? stored[prefDef.defName] as IList : null;

        if (editingPawn != null && live != null && sexualityTrackerPawnField(__instance) == editingPawn)
        {
            var key = (__instance, prefDef.defName);
            if (!preferenceEdits.TryGetValue(key, out var edit))
                preferenceEdits[key] = edit = new PreferenceEdit { tracker = __instance, def = prefDef, working = ClonePrefList(live), sent = ClonePrefList(live) };
            __result = edit.working;
            return false;
        }

        if (live != null)
            return true;

        __result = null;
        return false;
    }

    // PsycheEditPopup draws each active PreferenceDef's worker.DrawEditor with the popup's edit flag (editMode from the
    // bio-tab button, or dev mode). The editors (sliders, float-menu options) write the PrefEntry list GetPreference
    // returns - the pawn's live, saved list - so only the editing peer changed it; SetPreference is synced but never
    // called (ISSUES #292). In MP an editing DrawEditor gets a working copy from GetPreference; the popup sends a
    // changed copy through SetPreference once the mouse is released (slider drags send once) and when it closes.
    private static void PatchPreferenceEditors()
    {
        var workerType = AccessTools.TypeByName("Maux36.RimPsyche.PreferenceWorker");
        var popupType = AccessTools.TypeByName("Maux36.RimPsyche.PsycheEditPopup");
        setPreferenceMethod = AccessTools.DeclaredMethod(sexualityTrackerType, "SetPreference");
        var doWindowContents = popupType == null ? null : AccessTools.DeclaredMethod(popupType, "DoWindowContents");
        var preOpen = popupType == null ? null : AccessTools.DeclaredMethod(popupType, "PreOpen");
        var postClose = popupType == null ? null : AccessTools.DeclaredMethod(popupType, "PostClose");
        if (workerType == null || prefEntryType == null || getPreferenceRawMethod == null || setPreferenceMethod == null ||
            doWindowContents == null || preOpen == null || postClose == null)
        {
            Log.Warning("MPCompat :: Rimpsyche - could not find PreferenceWorker/PsycheEditPopup members, preference edits stay local");
            return;
        }

        prefEntryListType = typeof(List<>).MakeGenericType(prefEntryType);

        var patched = 0;
        foreach (var type in GenTypes.AllSubclassesNonAbstract(workerType))
        {
            var drawEditor = AccessTools.DeclaredMethod(type, "DrawEditor");
            if (drawEditor == null)
                continue;
            MpCompat.harmony.Patch(drawEditor,
                prefix: new HarmonyMethod(typeof(RimpsychePersonalityCore), nameof(PreDrawEditor)),
                finalizer: new HarmonyMethod(typeof(RimpsychePersonalityCore), nameof(DrawEditorFinalizer)));
            patched++;
        }

        if (patched == 0)
            Log.Warning("MPCompat :: Rimpsyche - no PreferenceWorker.DrawEditor found, preference edits stay local");

        MpCompat.harmony.Patch(preOpen,
            prefix: new HarmonyMethod(typeof(RimpsychePersonalityCore), nameof(ClearPreferenceEdits)));
        MpCompat.harmony.Patch(doWindowContents,
            postfix: new HarmonyMethod(typeof(RimpsychePersonalityCore), nameof(PostPopupContents)));
        MpCompat.harmony.Patch(postClose,
            prefix: new HarmonyMethod(typeof(RimpsychePersonalityCore), nameof(PrePopupClose)));
    }

    private static void PreDrawEditor(Pawn __1, bool __2, out Pawn __state)
    {
        __state = editingPawn;
        if (MP.IsInMultiplayer && __2)
            editingPawn = __1;
    }

    private static Exception DrawEditorFinalizer(Exception __exception, Pawn __state)
    {
        editingPawn = __state;
        return __exception;
    }

    private static void ClearPreferenceEdits() => preferenceEdits.Clear();

    private static void PostPopupContents()
    {
        if (preferenceEdits.Count > 0 && MP.IsInMultiplayer && !Input.GetMouseButton(0))
            SendPreferenceEdits();
    }

    private static void PrePopupClose()
    {
        if (preferenceEdits.Count > 0 && MP.IsInMultiplayer)
            SendPreferenceEdits();
        preferenceEdits.Clear();
    }

    private static void SendPreferenceEdits()
    {
        foreach (var edit in preferenceEdits.Values)
        {
            if (PrefListsEqual(edit.working, edit.sent))
                continue;
            edit.sent = ClonePrefList(edit.working);
            setPreferenceMethod.Invoke(edit.tracker, [edit.def, ClonePrefList(edit.working)]);
        }
    }

    private static IList ClonePrefList(IList source)
    {
        var list = (IList)Activator.CreateInstance(prefEntryListType);
        foreach (var entry in source)
        {
            var copy = prefEntryConstructor.Invoke(Array.Empty<object>());
            prefEntryStringKeyField(copy) = prefEntryStringKeyField(entry);
            prefEntryIntKeyField(copy) = prefEntryIntKeyField(entry);
            prefEntryTargetField(copy) = prefEntryTargetField(entry);
            prefEntryImportanceField(copy) = prefEntryImportanceField(entry);
            list.Add(copy);
        }

        return list;
    }

    private static bool PrefListsEqual(IList a, IList b)
    {
        if (a.Count != b.Count)
            return false;
        for (var i = 0; i < a.Count; i++)
        {
            object x = a[i], y = b[i];
            if (prefEntryStringKeyField(x) != prefEntryStringKeyField(y) || prefEntryIntKeyField(x) != prefEntryIntKeyField(y) ||
                prefEntryTargetField(x) != prefEntryTargetField(y) || prefEntryImportanceField(x) != prefEntryImportanceField(y))
                return false;
        }

        return true;
    }

    private static void PostDirtyTraitCache(object __instance)
    {
        if (!MP.IsInMultiplayer || MP.InInterface)
            return;

        var sexuality = compPsycheSexualityField.GetValue(__instance);
        if (sexuality == null || !(bool)sexualityShouldValidateField.GetValue(sexuality))
            return;

        // The getter runs Pawn_SexualityTracker.Validate while shouldValidate is set.
        sexualityGetter.Invoke(__instance, Array.Empty<object>());
    }

    private static object CompPsycheOf(Pawn pawn)
        => pawn == null ? null : compPsycheGetter.Invoke(null, new object[] { pawn });

    private static void SyncTracker(SyncWorker sync, ref IExposable tracker, AccessTools.FieldRef<object, Pawn> pawnField, MethodInfo trackerGetter)
    {
        if (sync.isWriting)
        {
            sync.Write(pawnField(tracker));
        }
        else
        {
            var comp = CompPsycheOf(sync.Read<Pawn>());
            if (comp != null)
                tracker = (IExposable)trackerGetter.Invoke(comp, Array.Empty<object>());
        }
    }

    private static void SyncPersonalityTracker(SyncWorker sync, ref IExposable tracker)
        => SyncTracker(sync, ref tracker, personalityTrackerPawnField, personalityGetter);

    private static void SyncInterestTracker(SyncWorker sync, ref IExposable tracker)
        => SyncTracker(sync, ref tracker, interestTrackerPawnField, interestsGetter);

    private static void SyncSexualityTracker(SyncWorker sync, ref IExposable tracker)
        => SyncTracker(sync, ref tracker, sexualityTrackerPawnField, sexualityGetter);

    private static void SyncInterest(SyncWorker sync, ref object interest)
    {
        if (sync.isWriting)
        {
            sync.Write(interestNameField(interest));
        }
        else
        {
            var name = sync.Read<string>();
            foreach (var entry in (IEnumerable)interestListField.GetValue(null))
            {
                if (interestNameField(entry) == name)
                {
                    interest = entry;
                    return;
                }
            }
        }
    }

    private static void SyncPrefEntry(SyncWorker sync, ref IExposable entry)
    {
        if (sync.isWriting)
        {
            sync.Write(prefEntryStringKeyField(entry));
            sync.Write(prefEntryIntKeyField(entry));
            sync.Write(prefEntryTargetField(entry));
            sync.Write(prefEntryImportanceField(entry));
        }
        else
        {
            entry = (IExposable)prefEntryConstructor.Invoke(Array.Empty<object>());
            prefEntryStringKeyField(entry) = sync.Read<string>();
            prefEntryIntKeyField(entry) = sync.Read<int>();
            prefEntryTargetField(entry) = sync.Read<float>();
            prefEntryImportanceField(entry) = sync.Read<float>();
        }
    }

    private static bool PreInitializePersonality(object __instance, object[] __args)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface || __args[0] != null)
            return true;

        SyncedResetPsyche(personalityTrackerPawnField(__instance));
        return false;
    }

    private static void PostSetFacetValue(object __instance, bool __result)
    {
        if (__result && MP.IsInMultiplayer && MP.IsExecutingSyncCommand)
            personalityDirtyCacheMethod.Invoke(__instance, Array.Empty<object>());
    }

    private static void SyncedResetPsyche(Pawn pawn)
    {
        var comp = CompPsycheOf(pawn);
        if (comp == null)
            return;

        var personality = personalityGetter.Invoke(comp, Array.Empty<object>());
        personalityInitializeMethod.Invoke(personality, new object[] { null });
    }
}
