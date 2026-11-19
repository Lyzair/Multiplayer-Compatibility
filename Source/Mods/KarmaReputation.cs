using System;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Karma &amp; Reputation by Astryl</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3750130764"/>
    [MpCompatFor("astryl.karmareputation")]
    public class KarmaReputation
    {
        public KarmaReputation(ModContentPack mod)
        {
            PatchInterfaceColonyReads();

            // MP syncs PawnBanishUtility.Banish(Pawn, PlanetTile, bool) and Pawn_RoyaltyTracker.SetTitle
            // (title renouncing) by intercepting at the start of the method body. These postfixes then
            // run on the issuing client in interface as well as on every peer at execution, so the issuer
            // applies the karma/reputation change twice (banish: -16 vs -8 for every free colonist).
            // Skip them in interface; they still run once everywhere in synced context.
            PatchingUtilities.PatchCancelInInterface(
                "AstrylMods.KarmaReputation.Patches.Patch_Banish:Postfix",
                "AstrylMods.KarmaReputation.Patches.Patch_Fame_RoyalTitle:Postfix");
        }

        // ColonyKarma / ColonyReputation rebuild their cached value when a dirty flag is set and keep it until the flag is
        // set again. The flag follows karma/fame changes, the reputation one also every 2500 ticks - not the colonist set
        // the values average over (colonists joining, leaving, dying, entering caravans). The karma tab, the overview
        // window and the caravan gizmo read them every frame, so the viewing peer cleared the flag and kept a value from
        // that frame, while the others rebuilt at their next simulation read (faction drift every 30000 ticks, raid
        // morale, trader steering, quest bias, incident chances) - after the colonist set had changed, with a different
        // result (sync-lint proof ui-state). In the interface a dirty cache is now computed without being stored.
        private static AccessTools.FieldRef<object, bool> readKarmaDirty;
        private static AccessTools.FieldRef<object, bool> readRepDirty;
        private static AccessTools.FieldRef<object, float> readRepBase;
        private static FastInvokeHandler getPawnKarma;
        private static FastInvokeHandler getPawnReputation;

        private static void PatchInterfaceColonyReads()
        {
            var trackerType = AccessTools.TypeByName("AstrylMods.KarmaReputation.GameComponent_KarmaTracker");
            var karmaGetter = AccessTools.DeclaredMethod("AstrylMods.KarmaReputation.GameComponent_KarmaTracker:get_ColonyKarma");
            var repGetter = AccessTools.DeclaredMethod("AstrylMods.KarmaReputation.GameComponent_KarmaTracker:get_ColonyReputation");
            var pawnKarma = AccessTools.DeclaredMethod("AstrylMods.KarmaReputation.GameComponent_KarmaTracker:GetPawnKarma", [typeof(Pawn)]);
            var pawnRep = AccessTools.DeclaredMethod("AstrylMods.KarmaReputation.GameComponent_KarmaTracker:GetPawnReputation", [typeof(Pawn)]);
            if (trackerType == null || karmaGetter == null || repGetter == null || pawnKarma == null || pawnRep == null ||
                AccessTools.DeclaredField(trackerType, "colonyKarmaDirty") == null || AccessTools.DeclaredField(trackerType, "colonyRepDirty") == null ||
                AccessTools.DeclaredField(trackerType, "colonyRepBase") == null)
            {
                Log.Warning("MPCompat :: Karma & Reputation - could not find the colony karma/reputation getters or their cache fields, interface reads keep filling the colony caches");
                return;
            }

            readKarmaDirty = AccessTools.FieldRefAccess<bool>(trackerType, "colonyKarmaDirty");
            readRepDirty = AccessTools.FieldRefAccess<bool>(trackerType, "colonyRepDirty");
            readRepBase = AccessTools.FieldRefAccess<float>(trackerType, "colonyRepBase");
            getPawnKarma = MethodInvoker.GetHandler(pawnKarma);
            getPawnReputation = MethodInvoker.GetHandler(pawnRep);
            MpCompat.harmony.Patch(karmaGetter, prefix: new HarmonyMethod(typeof(KarmaReputation), nameof(PreColonyKarma)));
            MpCompat.harmony.Patch(repGetter, prefix: new HarmonyMethod(typeof(KarmaReputation), nameof(PreColonyReputation)));
        }

        private static bool PreColonyKarma(object __instance, ref float __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || !readKarmaDirty(__instance))
                return true;

            // GameComponent_KarmaTracker.RebuildColonyKarma without the stores: mean karma of the free colonists.
            var sum = 0f;
            var count = 0;
            foreach (var pawn in ColonyPawns())
            {
                sum += (float)getPawnKarma(__instance, pawn);
                count++;
            }

            __result = count > 0 ? sum / count : 0f;
            return false;
        }

        private static bool PreColonyReputation(object __instance, ref float __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || !readRepDirty(__instance))
                return true;

            // RebuildColonyReputation without the stores: fame base plus a quarter of the most famous colonist's fame.
            var strongest = 0f;
            foreach (var pawn in ColonyPawns())
            {
                var rep = (float)getPawnReputation(__instance, pawn);
                if (Math.Abs(rep) > Math.Abs(strongest))
                    strongest = rep;
            }

            __result = Current.Game == null ? readRepBase(__instance) : UnityEngine.Mathf.Clamp(readRepBase(__instance) + 0.25f * strongest, -1000f, 1000f);
            return false;
        }

        private static System.Collections.Generic.IEnumerable<Pawn> ColonyPawns()
        {
            if (Current.Game == null)
                yield break;
            foreach (var map in Find.Maps)
            foreach (var pawn in map.mapPawns.FreeColonistsSpawned)
                yield return pawn;
            foreach (var caravan in Find.WorldObjects.Caravans)
            {
                if (caravan.Faction != Faction.OfPlayer)
                    continue;
                foreach (var pawn in caravan.pawns.InnerListForReading)
                {
                    if (pawn != null && pawn.IsColonist)
                        yield return pawn;
                }
            }
        }
    }
}
