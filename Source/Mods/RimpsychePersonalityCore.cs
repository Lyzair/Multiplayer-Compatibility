using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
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
        var sexualityTrackerType = AccessTools.TypeByName("Maux36.RimPsyche.Pawn_SexualityTracker");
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
