using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>RimRelations by reo</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3737617982"/>
    /// The simulation (RimRelationsComponent.GameComponentTick, the interaction/tend/damage patches)
    /// runs on every peer and is deterministic once its inputs are; the inputs it shares with the
    /// interface are not:
    /// - RimRelationsUtility.SupportWorkBonusFor/CombatSupportBonusFor cache the bonus per pawn for
    ///   250 ticks in static dictionaries. The GetStatValue postfix fills them from interface reads
    ///   too (inspect pane, stat tooltips, bridge colony reads) on the viewing peer only, so the
    ///   simulation later read a value computed at another tick - work speed and melee/shooting
    ///   stats differed per peer. Interface calls get their own dictionaries.
    /// - EnsureSpawnedColonistCache keys its colonist list on TicksGame alone, but fills it through
    ///   Faction.OfPlayer: under multifaction the world tick (spectator faction), each map tick (the
    ///   map's faction) and the interface (the local player's faction) can share a TicksGame value.
    ///   The list is rebuilt whenever the faction or interface/simulation side changes.
    /// - The Relations tab calls RimRelationsComponent.GetOrCreate for the selected pair, adding a
    ///   saved BondProfile on the viewing peer only; the social moment and sabotage rolls iterate
    ///   that list in random order. Interface calls get an unsaved profile instead.
    /// TicksGame in the world tick itself is pinned by Multiplayer (AsyncWorldTimeComp.PreContext).
    [MpCompatFor("reo.rimrelations")]
    public class RimRelations
    {
        private static FieldInfo supportBonusCacheField;
        private static FieldInfo combatSupportBonusCacheField;
        private static IDictionary uiSupportBonusCache;
        private static IDictionary uiCombatSupportBonusCache;
        private static AccessTools.FieldRef<int> spawnedColonistCacheTick;
        private static Faction cachedForFaction;
        private static bool cachedForInterface;
        private static bool cacheKeyValid;
        private static MethodInfo tryGetMethod;
        private static ConstructorInfo bondProfileCtor;

        public RimRelations(ModContentPack mod)
        {
            var utilityType = AccessTools.TypeByName("RimRelations.RimRelationsUtility");
            var componentType = AccessTools.TypeByName("RimRelations.RimRelationsComponent");
            var profileType = AccessTools.TypeByName("RimRelations.BondProfile");
            if (utilityType == null || componentType == null || profileType == null)
            {
                Log.Warning("MPCompat :: RimRelations - could not find RimRelationsUtility/RimRelationsComponent/BondProfile, skipping");
                return;
            }

            // Support bonus caches: interface calls use a private copy.
            supportBonusCacheField = AccessTools.DeclaredField(utilityType, "supportBonusCache");
            combatSupportBonusCacheField = AccessTools.DeclaredField(utilityType, "combatSupportBonusCache");
            if (supportBonusCacheField != null && combatSupportBonusCacheField != null)
            {
                uiSupportBonusCache = (IDictionary)Activator.CreateInstance(supportBonusCacheField.FieldType);
                uiCombatSupportBonusCache = (IDictionary)Activator.CreateInstance(combatSupportBonusCacheField.FieldType);
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(utilityType, "SupportWorkBonusFor"),
                    prefix: new HarmonyMethod(typeof(RimRelations), nameof(PreSupportBonus)),
                    finalizer: new HarmonyMethod(typeof(RimRelations), nameof(PostSupportBonus)));
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(utilityType, "CombatSupportBonusFor"),
                    prefix: new HarmonyMethod(typeof(RimRelations), nameof(PreCombatSupportBonus)),
                    finalizer: new HarmonyMethod(typeof(RimRelations), nameof(PostCombatSupportBonus)));
            }
            else
                Log.Warning("MPCompat :: RimRelations - could not find supportBonusCache/combatSupportBonusCache, support bonuses may desync");

            // Spawned colonist cache: rebuild when faction or interface/simulation side changes.
            spawnedColonistCacheTick = AccessTools.StaticFieldRefAccess<int>(AccessTools.DeclaredField(utilityType, "spawnedColonistCacheTick"));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(utilityType, "EnsureSpawnedColonistCache"),
                prefix: new HarmonyMethod(typeof(RimRelations), nameof(PreEnsureSpawnedColonistCache)));

            // GetOrCreate from the interface must not add a saved profile on one peer.
            tryGetMethod = AccessTools.DeclaredMethod(componentType, "TryGet");
            bondProfileCtor = AccessTools.DeclaredConstructor(profileType, [typeof(Pawn), typeof(Pawn)]);
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(componentType, "GetOrCreate"),
                prefix: new HarmonyMethod(typeof(RimRelations), nameof(PreGetOrCreate)));
        }

        private static void PreSupportBonus(ref object __state) => SwapIn(supportBonusCacheField, uiSupportBonusCache, ref __state);
        private static void PostSupportBonus(object __state) => SwapOut(supportBonusCacheField, ref uiSupportBonusCache, __state);
        private static void PreCombatSupportBonus(ref object __state) => SwapIn(combatSupportBonusCacheField, uiCombatSupportBonusCache, ref __state);
        private static void PostCombatSupportBonus(object __state) => SwapOut(combatSupportBonusCacheField, ref uiCombatSupportBonusCache, __state);

        private static void SwapIn(FieldInfo field, IDictionary uiCache, ref object __state)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface) return;
            __state = field.GetValue(null);
            field.SetValue(null, uiCache);
        }

        private static void SwapOut(FieldInfo field, ref IDictionary uiCache, object __state)
        {
            if (__state == null) return;
            // The method may have replaced the dictionary; keep whatever it holds as the interface copy.
            uiCache = (IDictionary)field.GetValue(null);
            field.SetValue(null, __state);
        }

        private static void PreEnsureSpawnedColonistCache()
        {
            if (!MP.IsInMultiplayer) return;

            var faction = Faction.OfPlayerSilentFail;
            var inInterface = MP.InInterface;
            if (!cacheKeyValid || faction != cachedForFaction || inInterface != cachedForInterface)
            {
                spawnedColonistCacheTick() = int.MinValue;
                cachedForFaction = faction;
                cachedForInterface = inInterface;
                cacheKeyValid = true;
            }
        }

        private static bool PreGetOrCreate(object __instance, Pawn first, Pawn second, ref object __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || first == null || second == null) return true;

            // Existing profile: return it (read-only use). Missing: an unsaved one, so the tab still draws.
            __result = tryGetMethod?.Invoke(__instance, [first, second]) ?? bondProfileCtor?.Invoke([first, second]);
            return __result == null;
        }
    }
}
