using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Custom Prisoner Interactions by Mlie</summary>
    /// <see href="https://github.com/emipa606/CustomPrisonerInteractions"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2841231775"/>
    [MpCompatFor("Mlie.CustomPrisonerInteractions")]
    public class CustomPrisonerInteractions
    {
        private static MethodInfo trackerSetter;
        private static MethodInfo getTracker;
        private static MethodInfo tryGetMode;
        private static MethodInfo tryMigrate;
        private static Type modeType;

        // Interface writes already sent and not yet executed here: (pawn id, mode) / pawn id -> realtime of the send.
        // FillTab runs every frame, so without this the same write would be sent once per frame until it lands.
        private static readonly Dictionary<(int, int), float> pendingSets = new();
        private static readonly Dictionary<int, float> pendingMigrations = new();
        private const float ResendSeconds = 2f;

        public CustomPrisonerInteractions(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("CustomPrisonerInteractions.ITab_Pawn_Visitor_FillTab");
            // Prefix used to build 11 individually-inlined FloatMenuOption delegates, one
            // per ExtraMode - each ordinal implicitly *was* the chosen mode, baked in as a
            // compile-time constant. It's since been refactored into 2 foreach loops (one
            // per switch case) sharing a single delegate literal each, so there are only 2
            // lambdas (ordinals 0 and 1) rather than 11, and the mode is now the captured
            // loop variable `extraMode` instead of a constant - RegisterLambdaDelegate
            // already syncs captured closure fields (see QualityBuilder.cs's ToggleCommand
            // fix for the same pattern), so registering the 2 real ordinals is sufficient.
            MpCompat.RegisterLambdaDelegate(type, "Prefix", 0, 1);
            MpCompat.RegisterLambdaDelegate(type, "Postfix", 0);

            // Besides the menu choices, the visitor tab's Prefix/Postfix write the saved ExtraInteractionsTracker
            // (map component, read by the warden work givers and the conversion/interaction patches) on their own,
            // every frame the tab is open on the viewing peer only: reset to Undefined when the vanilla interaction
            // mode no longer matches, the issuer's default release/convert mode when it is Undefined, and
            // TryMigrateExtraInteraction moving a mode from another map's tracker (sync-lint ui-cache, 0.8.24).
            // In the interface those writes become synced commands (deduplicated until they execute); simulation and
            // synced command execution keep calling the mod directly.
            var modType = AccessTools.TypeByName("CustomPrisonerInteractions.CustomPrisonerInteractions");
            var trackerType = AccessTools.TypeByName("CustomPrisonerInteractions.ExtraInteractionsTracker");
            modeType = modType == null ? null : AccessTools.Inner(modType, "ExtraMode");
            trackerSetter = trackerType == null ? null : AccessTools.DeclaredIndexerSetter(trackerType, new[] { typeof(Pawn) });
            tryGetMode = trackerType == null ? null : AccessTools.DeclaredMethod(trackerType, "TryGet");
            getTracker = modType == null ? null : AccessTools.DeclaredMethod(modType, "GetExtraInteractionsTracker");
            tryMigrate = modType == null ? null : AccessTools.DeclaredMethod(modType, "TryMigrateExtraInteraction");
            if (modeType == null || trackerSetter == null || tryGetMode == null || getTracker == null || tryMigrate == null)
            {
                Log.Warning("MPCompat :: CustomPrisonerInteractions - could not find ExtraInteractionsTracker indexer/TryGet or " +
                            "GetExtraInteractionsTracker/TryMigrateExtraInteraction, the visitor tab's implicit writes stay unsynced");
                return;
            }

            MP.RegisterSyncMethod(typeof(CustomPrisonerInteractions), nameof(SyncedSetMode)).CancelIfAnyArgNull();
            MP.RegisterSyncMethod(typeof(CustomPrisonerInteractions), nameof(SyncedMigrate)).CancelIfAnyArgNull();
            MpCompat.harmony.Patch(trackerSetter,
                prefix: new HarmonyMethod(typeof(CustomPrisonerInteractions), nameof(PreSetMode)));
            MpCompat.harmony.Patch(tryMigrate,
                prefix: new HarmonyMethod(typeof(CustomPrisonerInteractions), nameof(PreTryMigrate)));
        }

        private static bool InterfaceWrite => MP.IsInMultiplayer && MP.InInterface;

        private static bool Pending<T>(Dictionary<T, float> pending, T key)
            => pending.TryGetValue(key, out var sent) && Time.realtimeSinceStartup - sent < ResendSeconds;

        private static bool PreSetMode(object __instance, object[] __args)
        {
            if (!InterfaceWrite)
                return true;

            if (__args[0] is not Pawn prisoner)
                return false;

            var mode = Convert.ToInt32(__args[1]);
            var args = new object[] { prisoner, null };
            if ((bool)tryGetMode.Invoke(__instance, args) && Convert.ToInt32(args[1]) == mode)
                return false;

            // A migration sent before must land first, or this default would overwrite the migrated mode.
            var key = (prisoner.thingIDNumber, mode);
            if (Pending(pendingMigrations, prisoner.thingIDNumber) || Pending(pendingSets, key))
                return false;

            pendingSets[key] = Time.realtimeSinceStartup;
            SyncedSetMode(prisoner, mode);
            return false;
        }

        private static bool PreTryMigrate(Pawn pawn, ref bool __result)
        {
            if (!InterfaceWrite)
                return true;

            // In the interface only report "nothing migrated"; the move itself runs as a command on every peer.
            __result = false;
            if (pawn?.Map == null || getTracker.Invoke(null, new object[] { pawn.Map }) is not { } tracker)
                return false;
            var args = new object[] { pawn, null };
            if ((bool)tryGetMode.Invoke(tracker, args))
            {
                __result = true;
                return false;
            }

            var others = Find.Maps.Where(m => m != pawn.Map).Select(m => getTracker.Invoke(null, new object[] { m })).Where(t => t != null);
            if (!others.Any(t => (bool)tryGetMode.Invoke(t, new object[] { pawn, null })) || Pending(pendingMigrations, pawn.thingIDNumber))
                return false;

            pendingMigrations[pawn.thingIDNumber] = Time.realtimeSinceStartup;
            SyncedMigrate(pawn);
            return false;
        }

        private static void SyncedSetMode(Pawn prisoner, int mode)
        {
            pendingSets.Remove((prisoner.thingIDNumber, mode));
            if (prisoner.Map == null || getTracker.Invoke(null, new object[] { prisoner.Map }) is not { } tracker)
                return;
            trackerSetter.Invoke(tracker, new[] { prisoner, Enum.ToObject(modeType, mode) });
        }

        private static void SyncedMigrate(Pawn pawn)
        {
            pendingMigrations.Remove(pawn.thingIDNumber);
            // The mod looks in a lazily filled static Map -> tracker cache; fill it for every map first so each peer
            // searches the same trackers.
            foreach (var map in Find.Maps)
                getTracker.Invoke(null, new object[] { map });
            tryMigrate.Invoke(null, new object[] { pawn, null });
        }
    }
}
