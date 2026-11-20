using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Itemization Overhaul - Core by astryl</summary>
/// <remarks>
/// Diablo-style loot affixes, a Luminary/Horadric cube workbench and an ideology "Cleansing" ritual.
/// The mod ships no multiplayer support of its own, so everything here is registration of the
/// mutators its gizmos and float menus reach.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3741866746"/>
[MpCompatFor("astryl.itemizationoverhaulcore")]
public class ItemizationOverhaul
{
    // GameComponent_LootAffixes.pendingCleanseItem - see PreStartCleanse below.
    private static Type gameCompType;
    private static ISyncField pendingCleanseItemField;

    // AuraUtility.shareCache - see PreNearbyAllyAuraBonus below.
    private static IDictionary shareCache;
    private static int lastCacheTick = -1;

    public ItemizationOverhaul(ModContentPack mod)
    {
        var compAffixesType = AccessTools.TypeByName("LootAffixes.CompAffixes");
        var compCubeContentsType = AccessTools.TypeByName("LootAffixes.CompCubeContents");
        var cubeType = AccessTools.TypeByName("LootAffixes.Building_LuminaryCube");

        // Building_LuminaryCube: the "Transmute" / "Cube gear" gizmo (SendUserToCube) and the
        // building's own float menu option both end in OrderUse, which calls
        // Pawn_JobTracker.TryTakeOrderedJob. Nothing in the mod syncs it, so only the clicking
        // client ever hands out the job.
        //
        // SendUserToCube picks its pawn out of Find.Selector.SelectedObjects (falling back to the
        // nearest reachable colonist), which is per-client state - but the choice is made before
        // OrderUse is called and the pawn arrives as an argument, so syncing OrderUse is enough and
        // no SyncContext is needed: whichever pawn the clicking player's selection resolved to is
        // the pawn every client queues the job on.
        if (cubeType == null)
            Log.Warning("MPCompat :: Itemization Overhaul - could not find type LootAffixes.Building_LuminaryCube, skipping the cube job orders");
        else
            MP.RegisterSyncMethod(AccessTools.DeclaredMethod(cubeType, "OrderUse"));

        // CompCubeContents.DropAll spills the whole cube onto the ground. It is reached from the
        // "Empty cube" gizmo, whose body is nothing but `cc.DropAll()`, so syncing the method
        // rather than the lambda covers the gizmo completely and keeps us off an ordinal that
        // would shift with the next mod build.
        if (compCubeContentsType == null)
            Log.Warning("MPCompat :: Itemization Overhaul - could not find type LootAffixes.CompCubeContents, skipping the empty-cube gizmo");
        else
            MP.RegisterSyncMethod(AccessTools.DeclaredMethod(compCubeContentsType, "DropAll"));

        if (compAffixesType == null)
        {
            Log.Warning("MPCompat :: Itemization Overhaul - could not find type LootAffixes.CompAffixes, skipping the cleansing patches");
            return;
        }

        // CompAffixes.CompGetGizmosExtra offers "Begin Cleansing" on a corrupted item, whose action
        // is StartCleanse. StartCleanse itself only opens UI (the ritual begin window with
        // Ideology, a float menu without it), so it must stay unsynced - syncing it would pop the
        // dialog on every client.
        //
        // Without Ideology it builds one "Bond to <pawn>" option per colonist. That lambda is the
        // whole transaction: it consumes the holy water (CubeGearUtil.Consume) and then calls
        // CompAffixes.Cleanse, which flips the item to a cleansed, bonded, faction relic and rolls
        // its cleanse effect. Cleanse's bool return is used in the `&&` that guards the message and
        // fleck, so it cannot be synced on its own - a synced call returns false locally and the
        // holy water would be consumed on the clicking client only. The captured delegate is the
        // correct unit of sync here.
        //
        // StartCleanse contains exactly one lambda (that float menu option), so it is ordinal 0.
        MpCompat.RegisterLambdaDelegate(compAffixesType, "StartCleanse", 0);

        // With Ideology the cleansing runs as a ritual instead: StartCleanse parks the item in
        // GameComponent_LootAffixes.pendingCleanseItem and opens the ritual begin window.
        // RitualOutcome_Cleansing.Apply then reads that field back during the ritual outcome, which
        // is simulation and runs on every client - but the field was only ever written on the
        // client that pressed the gizmo, so everyone else resolves it to null and reports the item
        // as "gone" while the initiator cleanses it. Watch the field across StartCleanse so the
        // assignment is replicated before the ritual can resolve.
        gameCompType = AccessTools.TypeByName("LootAffixes.GameComponent_LootAffixes");
        var startCleanse = AccessTools.DeclaredMethod(compAffixesType, "StartCleanse");

        if (gameCompType == null || startCleanse == null)
        {
            Log.Warning("MPCompat :: Itemization Overhaul - could not set up the pendingCleanseItem sync field, the Ideology cleansing ritual may desync");
        }
        else
        {
            pendingCleanseItemField = MP.RegisterSyncField(gameCompType, "pendingCleanseItem");
            MpCompat.harmony.Patch(startCleanse,
                prefix: new HarmonyMethod(typeof(ItemizationOverhaul), nameof(PreStartCleanse)),
                finalizer: new HarmonyMethod(typeof(ItemizationOverhaul), nameof(PostStartCleanse)));
        }

        SetUpRelicName(compAffixesType);

        SetUpAuraShareCache();
    }

    private static void PreStartCleanse()
    {
        if (!MP.IsInMultiplayer)
            return;

        MP.WatchBegin();
        var comp = Current.Game?.GetComponent(gameCompType);
        if (comp != null)
            pendingCleanseItemField.Watch(comp);
    }

    private static void PostStartCleanse()
    {
        if (!MP.IsInMultiplayer)
            return;

        MP.WatchEnd();
    }

    // CompAffixes.EnsureRelicName - see SetUpRelicName.
    private static FastInvokeHandler ensureRelicName;
    private static AccessTools.FieldRef<object, bool> relicTierField;
    private static AccessTools.FieldRef<object, string> relicNameField;
    private static readonly HashSet<ThingComp> RelicNameRequested = new();

    private static void SetUpRelicName(Type compAffixesType)
    {
        // CompAffixes.TransformLabel and the RelicName getter call EnsureRelicName, which gives a relic-tier item
        // without a name one from RelicNameGen (Verse.Rand) and stores it in the saved relicName. Every roll path
        // names relic-tier items itself, but an item that reaches relic tier without a name (compact-string loads,
        // other modules setting the tier) got its name from whichever peer drew its label first - a different
        // name per peer and a Rand draw on that peer only, or later in simulation on the others. In MP interface
        // code the name is not drawn locally; the first such read sends a synced EnsureRelicName instead.
        var method = compAffixesType == null ? null : AccessTools.DeclaredMethod(compAffixesType, "EnsureRelicName");
        var relicTier = compAffixesType == null ? null : AccessTools.DeclaredField(compAffixesType, "relicTier");
        var relicName = compAffixesType == null ? null : AccessTools.DeclaredField(compAffixesType, "relicName");
        if (method == null || relicTier == null || relicName == null)
        {
            Log.Warning("MPCompat :: Itemization Overhaul - could not find CompAffixes.EnsureRelicName/relicTier/relicName, relic names stay drawn from the interface");
            return;
        }

        ensureRelicName = MethodInvoker.GetHandler(method);
        relicTierField = AccessTools.FieldRefAccess<object, bool>(relicTier);
        relicNameField = AccessTools.FieldRefAccess<object, string>(relicName);
        MpCompat.harmony.Patch(method, prefix: new HarmonyMethod(typeof(ItemizationOverhaul), nameof(PreEnsureRelicName)));
        MP.RegisterSyncMethod(typeof(ItemizationOverhaul), nameof(SyncedEnsureRelicName));
    }

    private static bool PreEnsureRelicName(ThingComp __instance)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface)
            return true;

        if (__instance?.parent != null && relicTierField(__instance) && string.IsNullOrEmpty(relicNameField(__instance)) &&
            RelicNameRequested.Add(__instance))
            SyncedEnsureRelicName(__instance);
        return false;
    }

    private static void SyncedEnsureRelicName(ThingComp comp)
    {
        if (comp?.parent != null && !comp.parent.Destroyed)
            ensureRelicName(comp);
    }

    private static void SetUpAuraShareCache()
    {
        // AuraUtility.NearbyAllyAuraBonus memoizes its result per (pawn, aura type) for 30 ticks in
        // the static `shareCache` dictionary, keyed on the tick the entry was computed at.
        //
        // That method is reached from two very different directions. GameComponent_LootAffixes
        // calls it every 250 ticks for the Prayer and Cleansing regeneration, and
        // AuraUtility.StatMultiplier calls it from the mod's StatWorker.FinalizeValue postfix -
        // which fires for *any* stat query, including pure UI ones (character tab, stat tooltips,
        // the mod's own mouseover readout). So the tick an entry is computed at depends on what the
        // local player happened to look at, and a client that opened a tooltip keeps serving a
        // stale multiplier for up to 30 ticks while a client that did not recomputes it. The
        // affected stats are not cosmetic: MoveSpeed, MeleeDamageFactor, armor ratings and the
        // regeneration amounts all run through it.
        //
        // Dropping the cache lifetime to a single tick removes the dependence on local UI activity
        // without touching how the value is computed: within one tick every client sees the same
        // world state, and simulation always reaches the method before that tick is rendered. The
        // cache still absorbs the many stat queries made within a tick, so this is far cheaper than
        // bypassing it outright.
        var auraUtilityType = AccessTools.TypeByName("LootAffixes.AuraUtility");
        var target = auraUtilityType == null ? null : AccessTools.DeclaredMethod(auraUtilityType, "NearbyAllyAuraBonus");
        var cacheField = auraUtilityType == null ? null : AccessTools.DeclaredField(auraUtilityType, "shareCache");

        if (target == null || cacheField == null)
        {
            Log.Warning("MPCompat :: Itemization Overhaul - could not find LootAffixes.AuraUtility:NearbyAllyAuraBonus or its shareCache field, aura sharing may desync");
            return;
        }

        shareCache = cacheField.GetValue(null) as IDictionary;
        if (shareCache == null)
        {
            Log.Warning("MPCompat :: Itemization Overhaul - LootAffixes.AuraUtility:shareCache was not a dictionary, aura sharing may desync");
            return;
        }

        MpCompat.harmony.Patch(target,
            prefix: new HarmonyMethod(typeof(ItemizationOverhaul), nameof(PreNearbyAllyAuraBonus)));
    }

    private static void PreNearbyAllyAuraBonus()
    {
        if (!MP.IsInMultiplayer)
            return;

        var tick = Find.TickManager?.TicksGame ?? 0;
        if (tick == lastCacheTick)
            return;

        lastCacheTick = tick;
        shareCache.Clear();
    }
}
