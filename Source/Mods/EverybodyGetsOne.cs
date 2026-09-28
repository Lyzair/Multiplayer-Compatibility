using System.Collections;
using System.Reflection;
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
    private static AccessTools.FieldRef<object, IDictionary> billPersonCountersField;
    private static MethodInfo makePersonCounterMethod;
    private static bool openingEditor;

    public EverybodyGetsOne(ModContentPack mod)
    {
        var type = AccessTools.TypeByName("Everybody_Gets_One.PersonCountWorldComp");
        var getPersonCounter = type == null ? null : AccessTools.DeclaredMethod(type, "GetPersonCounter");
        var openPersonCounter = type == null ? null : AccessTools.DeclaredMethod(type, "OpenPersonCounter");
        makePersonCounterMethod = type == null ? null : AccessTools.DeclaredMethod(type, "MakePersonCounter");

        if (getPersonCounter == null || openPersonCounter == null || makePersonCounterMethod == null)
        {
            Log.Warning("MPCompat :: Everybody Gets One - could not find PersonCountWorldComp methods, skipping");
            return;
        }

        billPersonCountersField = AccessTools.FieldRefAccess<IDictionary>(type, "billPersonCounters");

        // GetPersonCounter creates and stores a bill's person counter on first request. It is
        // reached from bill labels and dialogs as well as from Bill_Production.ShouldDoNow, so
        // drawing a bill on one client wrote a new counter into saved world state on that client
        // only. From the interface, hand out an unstored counter instead; simulation creates the
        // stored one on every client at the same point. Opening the counter editor still stores,
        // as the editor has to work on the live counter.
        MpCompat.harmony.Patch(getPersonCounter,
            prefix: new HarmonyMethod(typeof(EverybodyGetsOne), nameof(PreGetPersonCounter)));
        MpCompat.harmony.Patch(openPersonCounter,
            prefix: new HarmonyMethod(typeof(EverybodyGetsOne), nameof(PreOpenPersonCounter)),
            finalizer: new HarmonyMethod(typeof(EverybodyGetsOne), nameof(FinalizeOpenPersonCounter)));
    }

    private static bool PreGetPersonCounter(object __instance, Bill_Production bill, ref object __result)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface || openingEditor || bill == null)
            return true;

        if (billPersonCountersField(__instance).Contains(bill))
            return true;

        __result = makePersonCounterMethod.Invoke(__instance, [bill]);
        return false;
    }

    private static void PreOpenPersonCounter() => openingEditor = true;

    private static void FinalizeOpenPersonCounter() => openingEditor = false;
}
