using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace Multiplayer.Compat
{
    /// <summary>Vanilla Factions Expanded - Medieval 2 by Oskar Potocki, Taranchuk</summary>
    /// <see href="https://github.com/Vanilla-Expanded/VanillaFactionsExpanded-Medieval2"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3444347874"/>
    [MpCompatFor("OskarPotocki.VFE.Medieval2")]
    public class VanillaFactionsMedieval2
    {
        // Barter dialog
        private static Type barterDealType;
        private static MethodInfo tryExecuteMethod;
        private static AccessTools.FieldRef<object, List<Tradeable>> barterDealTradeablesPlayerField;
        private static AccessTools.FieldRef<object, List<Tradeable>> barterDealTradeablesTraderField;
        private static Type dialogBarterType;

        // Stock generation guard
        private static bool inStockGeneration;
        private static AccessTools.FieldRef<CompForbiddable, bool> forbiddenIntField;

        public VanillaFactionsMedieval2(ModContentPack mod)
        {
            // Archery target uses RNG for fleck visuals - but only when the player is looking at it,
            // which may not be the case in MP for all players.
            PatchingUtilities.PatchPushPopRand("VFEMedieval.JobDriver_PlayArchery:ThrowObjectAt");

            // Rally ability gizmo - adds hediff to wearer
            MP.RegisterSyncMethod(AccessTools.DeclaredMethod("VFEMedieval.CompRallyAbility:ActivateAbility"));

            // Apiary dev gizmos
            MpCompat.RegisterLambdaMethod("VFEMedieval.Building_Apiary", nameof(Thing.GetGizmos), 0, 1).SetDebugOnly();

            LongEventHandler.ExecuteWhenFinished(PatchMaynardCostFactor);
            LongEventHandler.ExecuteWhenFinished(LatePatchBarter);
            LongEventHandler.ExecuteWhenFinished(PatchHeraldry);
        }

        #region Maynard research cost factor

        // ResearchPatchesHelper.GetMaynardCostFactor caches 1 + 0.01 * finished projects for 30 ticks, stamped
        // by whoever asks first. ResearchManager.ResearchPerformed (simulation, divides every research
        // amount by it) and the research bench inspect string / cost labels (interface) share the cache, so
        // with the Maynard storyteller a peer that had a bench selected refreshed the factor at its own tick
        // and divided the research progress by a different count than the others after a project finished.
        // In the interface the factor is now computed into a separate cache; only simulation stamps the mod's.
        private static StorytellerDef maynardStoryteller;
        private static int interfaceFactorTick = -1;
        private static Game interfaceFactorGame;
        private static float interfaceFactor = 1f;

        private static void PatchMaynardCostFactor()
        {
            var method = AccessTools.DeclaredMethod("VFEMedieval.ResearchPatchesHelper:GetMaynardCostFactor");
            if (method == null)
            {
                Log.Error("MPCompat :: VFE Medieval 2 - could not find ResearchPatchesHelper:GetMaynardCostFactor");
                return;
            }

            maynardStoryteller = DefDatabase<StorytellerDef>.GetNamedSilentFail("VFEM_MaynardMedieval");
            MpCompat.harmony.Patch(method, prefix: new HarmonyMethod(typeof(VanillaFactionsMedieval2), nameof(PreMaynardCostFactor)));
        }

        private static bool PreMaynardCostFactor(ref float __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (maynardStoryteller == null || Find.Storyteller?.def != maynardStoryteller)
            {
                __result = 1f;
                return false;
            }

            var tick = GenTicks.TicksGame;
            if (interfaceFactorGame != Current.Game || interfaceFactorTick < 0 || tick >= interfaceFactorTick + 30)
            {
                interfaceFactorTick = tick;
                interfaceFactorGame = Current.Game;
                interfaceFactor = 1f + DefDatabase<ResearchProjectDef>.AllDefsListForReading.Count(x => x.IsFinished) * 0.01f;
            }

            __result = interfaceFactor;
            return false;
        }

        #endregion

        private static void LatePatchBarter()
        {
            // Barter dialog sync
            barterDealType = AccessTools.TypeByName("VFEMedieval.BarterDeal");
            tryExecuteMethod = AccessTools.DeclaredMethod(barterDealType, "TryExecute");
            barterDealTradeablesPlayerField = AccessTools.FieldRefAccess<List<Tradeable>>(barterDealType, "tradeablesPlayer");
            barterDealTradeablesTraderField = AccessTools.FieldRefAccess<List<Tradeable>>(barterDealType, "tradeablesTrader");
            dialogBarterType = AccessTools.TypeByName("VFEMedieval.Dialog_Barter");

            // Stock generation guard - MerchantGuild.RegenerateStock creates unspawned things.
            // MP tries to sync CompForbiddable.Forbidden and StorageSettings.CopyFrom on these
            // things, which fails because they're not on any map. We bypass the synced setters
            // entirely during stock generation since trader stock doesn't need sync.
            forbiddenIntField = AccessTools.FieldRefAccess<CompForbiddable, bool>("forbiddenInt");

            MpCompat.harmony.Patch(
                AccessTools.DeclaredMethod("VFEMedieval.MerchantGuild:RegenerateStock"),
                prefix: new HarmonyMethod(typeof(VanillaFactionsMedieval2), nameof(PreRegenerateStock)),
                finalizer: new HarmonyMethod(typeof(VanillaFactionsMedieval2), nameof(PostRegenerateStock)));

            // Bypass CompForbiddable.Forbidden setter during stock gen (skip MP sync transpiler)
            MpCompat.harmony.Patch(
                AccessTools.DeclaredPropertySetter(typeof(CompForbiddable), nameof(CompForbiddable.Forbidden)),
                prefix: new HarmonyMethod(typeof(VanillaFactionsMedieval2), nameof(PreSetForbidden)));

            // Bypass StorageSettings.CopyFrom during stock gen (skip MP sync transpiler)
            MpCompat.harmony.Patch(
                typeof(StorageSettings).GetMethod(nameof(StorageSettings.CopyFrom),
                    BindingFlags.Instance | BindingFlags.Public,
                    null, new[] { typeof(StorageSettings) }, null),
                prefix: new HarmonyMethod(typeof(VanillaFactionsMedieval2), nameof(PreCopyFrom)));

            // Intercept trade execution to sync it
            MpCompat.harmony.Patch(tryExecuteMethod,
                prefix: new HarmonyMethod(typeof(VanillaFactionsMedieval2), nameof(PreTryExecute)));

            // Synced trade execution
            MP.RegisterSyncMethod(typeof(VanillaFactionsMedieval2), nameof(SyncedBarterExecute));
        }

        #region Stock generation guard

        private static void PreRegenerateStock()
        {
            if (MP.IsInMultiplayer)
                inStockGeneration = true;
        }

        private static void PostRegenerateStock(Exception __exception)
        {
            inStockGeneration = false;
        }

        // Skip the Forbidden setter entirely during stock gen.
        // MP's sync transpiler is in the method body — returning false from prefix skips it.
        // Trader stock forbidden state doesn't matter.
        private static bool PreSetForbidden(CompForbiddable __instance, bool value)
        {
            if (!inStockGeneration)
                return true;

            forbiddenIntField(__instance) = value;
            return false;
        }

        // Skip CopyFrom sync during stock gen. Copy filter manually.
        // Storage settings on trader stock items don't need syncing.
        private static bool PreCopyFrom(StorageSettings __instance, StorageSettings other)
        {
            if (!inStockGeneration)
                return true;

            __instance.filter.CopyAllowancesFrom(other.filter);
            return false;
        }

        #endregion

        #region Barter sync

        // Intercept BarterDeal.TryExecute: in MP, sync the trade instead of executing locally
        private static bool PreTryExecute(object __instance, ref bool actuallyTraded)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            // Collect trade counts from current dialog state
            var playerTradeables = barterDealTradeablesPlayerField(__instance);
            var traderTradeables = barterDealTradeablesTraderField(__instance);

            var playerCounts = new int[playerTradeables.Count];
            for (var i = 0; i < playerTradeables.Count; i++)
                playerCounts[i] = playerTradeables[i].CountToTransfer;

            var traderCounts = new int[traderTradeables.Count];
            for (var i = 0; i < traderTradeables.Count; i++)
                traderCounts[i] = traderTradeables[i].CountToTransfer;

            // Sync the trade to all clients
            SyncedBarterExecute(
                TradeSession.playerNegotiator,
                (WorldObject)(object)TradeSession.trader,
                playerCounts, traderCounts);

            // Close dialog on the initiating player (synced method closes on all clients)
            actuallyTraded = true;
            return false;
        }

        // Synced method: recreates the trade session and executes with the specified counts
        private static void SyncedBarterExecute(Pawn negotiator, WorldObject traderObj,
            int[] playerCounts, int[] traderCounts)
        {
            if (negotiator == null || traderObj == null)
                return;

            // Setup trade session on all clients
            TradeSession.SetupWith((ITrader)traderObj, negotiator, false);

            // Create new BarterDeal (deterministic: same items, same seeded prices)
            var deal = Activator.CreateInstance(barterDealType);

            // Apply the trade counts from the initiating player
            var playerTradeables = barterDealTradeablesPlayerField(deal);
            for (var i = 0; i < playerCounts.Length && i < playerTradeables.Count; i++)
                playerTradeables[i].AdjustTo(playerCounts[i]);

            var traderTradeables = barterDealTradeablesTraderField(deal);
            for (var i = 0; i < traderCounts.Length && i < traderTradeables.Count; i++)
                traderTradeables[i].AdjustTo(traderCounts[i]);

            // Execute the trade (calls through Harmony-patched method, prefix allows it via IsExecutingSyncCommand)
            var args = new object[] { false };
            tryExecuteMethod.Invoke(deal, args);
            var actuallyTraded = (bool)args[0];

            if (actuallyTraded)
            {
                SoundDefOf.ExecuteTrade.PlayOneShotOnCamera();
                negotiator.GetCaravan()?.RecacheInventory();
            }

            // Close barter dialog on all clients
            Find.WindowStack.TryRemove(dialogBarterType);
        }

        #endregion

        #region Heraldry dialog (ui-audit q8)
        // Dialog_Heraldic styles a thing/pawn/faction by writing VEF tagged colour/text entries
        // (TaggedItemHelper.Set*/Remove*Tag -> TaggedPropManagerBase.taggedItems, scribed game-component state)
        // straight from the window, so only the clicking peer got the new heraldry. While that dialog is drawing,
        // the four tag writers are redirected to one synced call; every peer (the clicker included) then runs the
        // original writer and re-dirties the graphics.
        private static bool inHeraldryDialog;
        private static MethodInfo[] tagWriters; // 0 SetColorTag, 1 SetStringTag, 2 RemoveColorTag, 3 RemoveStringTag
        private static MethodInfo refreshAllGraphics;

        private static void PatchHeraldry()
        {
            var dialog = AccessTools.TypeByName("VFEMedieval.Dialog_Heraldic");
            var helper = AccessTools.TypeByName("VEF.Graphics.TaggedItemHelper");
            refreshAllGraphics = AccessTools.DeclaredMethod(dialog, "RefreshAllGraphics");
            var draw = AccessTools.DeclaredMethod(dialog, "DoWindowContents");
            if (dialog == null || helper == null || draw == null || refreshAllGraphics == null)
            {
                Log.Warning("MPCompat :: VanillaFactionsMedieval2 - could not find Dialog_Heraldic / TaggedItemHelper, heraldry edits stay unsynced");
                return;
            }

            tagWriters = new[] { "SetColorTag", "SetStringTag", "RemoveColorTag", "RemoveStringTag" }
                .Select(n => AccessTools.DeclaredMethod(helper, n)).ToArray();
            if (tagWriters.Any(m => m == null))
            {
                Log.Warning("MPCompat :: VanillaFactionsMedieval2 - could not find a TaggedItemHelper tag writer, heraldry edits stay unsynced");
                return;
            }

            MpCompat.harmony.Patch(draw,
                prefix: new HarmonyMethod(typeof(VanillaFactionsMedieval2), nameof(PreHeraldryDraw)),
                finalizer: new HarmonyMethod(typeof(VanillaFactionsMedieval2), nameof(PostHeraldryDraw)));
            for (var i = 0; i < tagWriters.Length; i++)
            {
                MpCompat.harmony.Patch(tagWriters[i],
                    prefix: new HarmonyMethod(typeof(VanillaFactionsMedieval2), nameof(PreTagWriter)) { priority = HarmonyLib.Priority.First });
            }
            MP.RegisterSyncMethod(typeof(VanillaFactionsMedieval2), nameof(SyncedTagWrite));
        }

        private static void PreHeraldryDraw() => inHeraldryDialog = true;
        private static void PostHeraldryDraw() => inHeraldryDialog = false;

        private static bool PreTagWriter(MethodBase __originalMethod, ILoadReferenceable obj, string tag, object[] __args)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !inHeraldryDialog)
                return true;

            var op = Array.IndexOf(tagWriters, (MethodInfo)__originalMethod);
            if (op < 0)
                return true;

            string payload;
            switch (op)
            {
                case 0:
                    var c = (Color)__args[2];
                    payload = string.Join("\t", tag, c.r.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                        c.g.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                        c.b.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                        c.a.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case 1:
                    payload = tag + "\t" + (string)__args[2];
                    break;
                default:
                    payload = tag;
                    break;
            }

            switch (obj)
            {
                case Thing thing: SyncedTagWrite(thing, null, null, op, payload); return false;
                case Faction faction: SyncedTagWrite(null, faction, null, op, payload); return false;
                case Ideo ideo: SyncedTagWrite(null, null, ideo, op, payload); return false;
                default: return true;
            }
        }

        private static void SyncedTagWrite(Thing thing, Faction faction, Ideo ideo, int op, string payload)
        {
            ILoadReferenceable obj = (ILoadReferenceable)thing ?? (ILoadReferenceable)faction ?? ideo;
            if (obj == null || op < 0 || op >= tagWriters.Length)
                return;

            var parts = payload.Split('\t');
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            object[] args;
            switch (op)
            {
                case 0: args = new object[] { obj, parts[0], new Color(float.Parse(parts[1], inv), float.Parse(parts[2], inv), float.Parse(parts[3], inv), float.Parse(parts[4], inv)) }; break;
                case 1: args = new object[] { obj, parts[0], parts.Length > 1 ? parts[1] : null }; break;
                default: args = new object[] { obj, parts[0] }; break;
            }

            tagWriters[op].Invoke(null, args);
            refreshAllGraphics.Invoke(null, null);
        }
        #endregion
    }
}
