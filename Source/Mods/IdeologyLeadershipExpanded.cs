using System;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Ideology Leadership Expanded by Astryl</summary>
/// <remarks>
/// Turns the ideoligion leader slot into a political simulation: nine government forms, elections,
/// ritual challenges, succession, and roughly forty "edicts" the leader can proclaim. All of that
/// state lives in a <c>LeadershipManager</c> game component and is driven from one big custom
/// window (<c>Window_Leadership</c>) plus two dialogs, none of which has a sync layer of its own.
///
/// The autonomous half (elections, challenges, succession, crises) is fine as-is: it runs from the
/// game component's tick and uses RimWorld's own <c>Rand</c>, which multiplayer already keeps in
/// step. What needs routing through MP is the player-driven half:
/// <list type="bullet">
/// <item>enacting and repealing edicts, including the silver/karma/development-point cost,</item>
/// <item>abdication, heir designation and cabinet appointments,</item>
/// <item>the per-ideo government override and the "leader ignores precepts" toggle.</item>
/// </list>
/// See <see cref="SyncIdeoLeadershipData"/> for why none of this needs the game component itself
/// serialised, and the "known gaps" region at the bottom of the constructor for what is left.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3743069183"/>
[MpCompatFor("astryl.ideologyleadershipexpanded")]
public class IdeologyLeadershipExpanded
{
    private const string Ns = "IdeologyLeadershipExpanded.";

    // IdeoLeadershipData is the per-ideoligion state blob. It is not ILoadReferenceable - it is
    // reached only through LeadershipManager.DataFor(ideo) - so the sync worker below keys it by
    // its Ideo and looks it up again on the receiving side.
    private static Type ideoLeadershipDataType;
    private static FieldInfo ideoLeadershipDataIdeoField;
    private static MethodInfo managerInstanceGetter;
    private static MethodInfo dataForMethod;

    // The costed-edict path, see TryPayCostPrefix.
    private static MethodInfo canAffordMethod;
    private static MethodInfo tryPayCostMethod;
    private static Type costKindType;

    // Fields the Leadership window writes straight out of its draw code.
    private static ISyncField ignoringPreceptsField;
    private static ISyncField heirField;
    private static ISyncField governmentOverrideField;
    private static FieldInfo governmentOverrideRawField;
    private static FieldInfo windowSelectedIdeoField;

    // World Domination's real-time-keyed snapshot, see EnsureSnapshotPrefix.
    private static FieldInfo worldDominationCacheStampField;

    public IdeologyLeadershipExpanded(ModContentPack mod)
    {
        #region Per-ideology state blob

        ideoLeadershipDataType = AccessTools.TypeByName(Ns + "IdeoLeadershipData");
        var managerType = AccessTools.TypeByName(Ns + "LeadershipManager");

        if (ideoLeadershipDataType != null && managerType != null)
        {
            ideoLeadershipDataIdeoField = AccessTools.Field(ideoLeadershipDataType, "ideo");
            managerInstanceGetter = AccessTools.PropertyGetter(managerType, "Instance");
            dataForMethod = AccessTools.Method(managerType, "DataFor");
        }

        if (ideoLeadershipDataIdeoField == null || managerInstanceGetter == null || dataForMethod == null)
        {
            Log.Warning("MPCompat :: Ideology Leadership Expanded - could not resolve IdeoLeadershipData or LeadershipManager, skipping the whole patch");
            return;
        }

        MP.RegisterSyncWorker<object>(SyncIdeoLeadershipData, ideoLeadershipDataType);

        #endregion

        #region Edicts

        // DecisionUtility.Enact is the single entry point for every edict, decree and diplomatic or
        // covert action in the mod: it moves the ideoligion's political alignment, runs the def's
        // effect workers (mood, certainty, faction goodwill, pact bookkeeping, forced weddings,
        // meme and precept edits) and, for government-changing edicts, reforms the ideoligion. It
        // is called from exactly two places, both of them UI - the Dialog_DecisionConfirm callback
        // built by Dialog_DecisionPicker.TryDecree, and the equivalent one in Window_Diplomacy -
        // so syncing the method itself covers both dialogs and needs no context.
        TrySyncMethod(Ns + "DecisionUtility:Enact");

        // Repeal is reached from the small repeal button on an active edict in the Leadership window (through
        // a Dialog_MessageBox confirmation lambda) and also from DecisionUtility.TickExpiry when a
        // temporary edict runs out. The tick path is unaffected: MP only intercepts a synced method
        // when it is called from the interface.
        TrySyncMethod(Ns + "DecisionUtility:Repeal");

        // Costed edicts are the one awkward shape here. Dialog_DecisionConfirm draws one button per
        // offered currency and does:
        //
        //     if (DecisionUtility.TryPayCost(def, ideo, leader, kind)) Commit();
        //
        // TryPayCost destroys silver stacks on the map / spends karma / spends ideoligion
        // development points, so it has to be synced - but a synced method returns default(bool) on
        // the issuing client, which would mean the cost is paid everywhere and the edict is never
        // enacted. So the payment is split out into SyncedPayCost below and TryPayCost itself is
        // prefixed to answer the question the button is really asking.
        canAffordMethod = AccessTools.Method(Ns + "DecisionUtility:CanAfford");
        tryPayCostMethod = AccessTools.Method(Ns + "DecisionUtility:TryPayCost");
        costKindType = AccessTools.TypeByName(Ns + "DecisionUtility+CostKind");

        if (canAffordMethod != null && tryPayCostMethod != null && costKindType != null)
        {
            MpCompat.harmony.Patch(tryPayCostMethod,
                prefix: new HarmonyMethod(typeof(IdeologyLeadershipExpanded), nameof(TryPayCostPrefix)));
            MP.RegisterSyncMethod(typeof(IdeologyLeadershipExpanded), nameof(SyncedPayCost));
        }
        else
        {
            Log.Warning("MPCompat :: Ideology Leadership Expanded - could not resolve DecisionUtility:CanAfford/TryPayCost or DecisionUtility+CostKind, edict costs will not be synced");
        }

        #endregion

        #region Royal succession

        // Abdication. The Leadership window's abdicate icon opens a confirmation whose callback
        // calls RoyalUtility.Abdicate(ideo, leaderRole, leader); all three arguments are explicit
        // and referenceable, so the named method is a cleaner target than the confirmation lambda.
        // Abdicate has no other caller, so this does not touch the autonomous succession path.
        TrySyncMethod(Ns + "RoyalUtility:Abdicate");

        // Heir designation, from the float menu behind the heir slot.
        //   ordinal 0 = the "clear heir" option (d.heir = null)
        //   ordinal 1 = the OrderByDescending comparer - not registered, it is a pure read
        //   ordinal 2 = picking a pawn (d.heir = local, mirrors the title to Titular Royalty)
        TryLambdaDelegate(Ns + "RoyalUtility", "OpenHeirPicker", null, 0, 2);

        // Cabinet appointments, from the "appoint advisor" icon. This menu is two levels deep:
        //   ordinal 0 = the role option, which only builds and opens the second float menu - it is
        //               pure UI and must NOT be synced
        //   ordinal 1 = "vacate role" (Precept_RoleSingle.Assign(null, addThoughts: true))
        //   ordinal 2 = the OrderByDescending comparer - a pure read
        //   ordinal 3 = appointing a pawn (RoleAssignGuard.SafeAssign(..., "leader appointment"))
        // SafeAssign is not synced as a method on purpose: its other eleven call sites are all
        // autonomous succession code, and this is its only interface caller.
        TryLambdaDelegate(Ns + "RoyalUtility", "OpenCabinetMenu", null, 1, 3);

        #endregion

        #region Government override

        // The government chip's dropdown writes IdeoLeadershipData.governmentOverride, which
        // GovernanceUtility.Classify reads - it decides how the ideoligion picks its next leader,
        // so it is simulation state, not a display preference.
        //
        //   Window_Leadership.OpenGovMenu ordinal 0 = the "Automatic" option (override = -1). Only
        //       the captured `d` is synced: the closure also captures the window instance, which
        //       has no sync worker and is not used by this lambda.
        //   Window_Leadership.OpenGovMenu ordinal 1 = the per-type option. NOT registered - it
        //       calls ApplyGovOverride, which usually opens a confirmation dialog, and syncing it
        //       would pop that dialog on every client.
        //   Window_Leadership.ApplyGovOverride ordinal 0 = the confirmation's callback.
        TryLambdaDelegate(Ns + "Window_Leadership", "OpenGovMenu", new[] { "d" }, 0);
        TryLambdaDelegate(Ns + "Window_Leadership", "ApplyGovOverride", null, 0);

        // ApplyGovOverride's early return writes the field inline when the chosen type already
        // matches what the memes imply, with no dialog and therefore no lambda to register. The
        // prefix below routes just that branch through SyncedSetGovernmentOverride and lets the
        // dialog branch fall through to the mod's own code.
        var applyGovOverride = AccessTools.Method(Ns + "Window_Leadership:ApplyGovOverride");
        governmentOverrideRawField = AccessTools.Field(ideoLeadershipDataType, "governmentOverride");
        if (applyGovOverride != null && governmentOverrideRawField != null)
        {
            MpCompat.harmony.Patch(applyGovOverride,
                prefix: new HarmonyMethod(typeof(IdeologyLeadershipExpanded), nameof(ApplyGovOverridePrefix)));
            MP.RegisterSyncMethod(typeof(IdeologyLeadershipExpanded), nameof(SyncedSetGovernmentOverride));
        }
        else
        {
            Log.Warning("MPCompat :: Ideology Leadership Expanded - could not find Window_Leadership:ApplyGovOverride or IdeoLeadershipData:governmentOverride, skipping the matching-government fast path");
        }

        #endregion

        #region Fields written inline by the Leadership window

        // Two of the window's icon buttons assign to IdeoLeadershipData straight from the draw
        // code, with no method or lambda in between:
        //   leaderIgnoringPrecepts - toggled by the "ignore precepts" badge on both the single
        //       leader card and the triumvirate card. Read every tick by the postfix on
        //       Pawn_IdeoTracker.CertaintyChangePerDay, so it really is simulation state.
        //   heir - the clear button next to the heir slot clears it in place.
        //
        // Both are plain field writes inside Window_Leadership.DoWindowContents, which is exactly
        // what sync fields plus a watch around the draw call are for. governmentOverride is watched
        // too, harmlessly: its own writes happen in float menus outside this scope, but catching it
        // here as well costs nothing and guards against the window growing an inline setter later.
        if (AccessTools.Field(ideoLeadershipDataType, "leaderIgnoringPrecepts") != null
            && AccessTools.Field(ideoLeadershipDataType, "heir") != null
            && governmentOverrideRawField != null)
        {
            ignoringPreceptsField = MP.RegisterSyncField(ideoLeadershipDataType, "leaderIgnoringPrecepts");
            heirField = MP.RegisterSyncField(ideoLeadershipDataType, "heir");
            governmentOverrideField = MP.RegisterSyncField(ideoLeadershipDataType, "governmentOverride");
        }

        windowSelectedIdeoField = AccessTools.Field(Ns + "Window_Leadership:selected");
        var doWindowContents = AccessTools.Method(Ns + "Window_Leadership:DoWindowContents");

        if (windowSelectedIdeoField != null && doWindowContents != null && ignoringPreceptsField != null)
        {
            MpCompat.harmony.Patch(doWindowContents,
                prefix: new HarmonyMethod(typeof(IdeologyLeadershipExpanded), nameof(WatchWindowFieldsPrefix)),
                postfix: new HarmonyMethod(typeof(IdeologyLeadershipExpanded), nameof(WatchWindowFieldsPostfix)));
        }
        else
        {
            Log.Warning("MPCompat :: Ideology Leadership Expanded - could not resolve Window_Leadership:selected, Window_Leadership:DoWindowContents or the watched IdeoLeadershipData fields, the ignore-precepts and clear-heir buttons will not be synced");
        }

        #endregion

        #region World Domination bridge

        // WorldDominationCompat caches per-faction world strength for two real seconds
        // (Time.realtimeSinceStartup) because the underlying call scans every world settlement.
        // That is a sensible UI cache, but Statecraft.Acceptance and Statecraft.CoercionChance feed
        // the cached numbers into Rand.Chance inside edict effect workers - so two clients running
        // the same synced command can roll against different odds purely because one of them
        // happened to have a fresher snapshot.
        //
        // The cache is only invalidated, never bypassed, and only outside the interface, so the
        // diplomacy window keeps its two-second cache while anything running inside a tick or a
        // synced command recomputes from World Domination's own (shared) world state.
        worldDominationCacheStampField = AccessTools.Field(Ns + "WorldDominationCompat:_cacheStamp");
        var ensureSnapshot = AccessTools.Method(Ns + "WorldDominationCompat:EnsureSnapshot");

        if (worldDominationCacheStampField != null && ensureSnapshot != null)
            MpCompat.harmony.Patch(ensureSnapshot,
                prefix: new HarmonyMethod(typeof(IdeologyLeadershipExpanded), nameof(EnsureSnapshotPrefix)));
        else
            Log.Warning("MPCompat :: Ideology Leadership Expanded - could not find WorldDominationCompat:EnsureSnapshot or its cache stamp, skipping the snapshot invalidation");

        #endregion

        #region Known gaps

        // Mod settings. ILESettings is per-client ModSettings, not part of the save, and it is read
        // from simulation in sixteen files: LeadershipManager's tick alone consults
        // electionIntervalDays, vacancyGraceHours, leadershipCrises, termLimits, emergentDrift,
        // approvalDrivesUnrest, autoLeaderAbilities, autoAssignRoles, governmentMode,
        // enableStatecraft, enableSuffrage and affectFixedIdeos. Two players with different
        // settings therefore simulate different colonies from the first election onwards.
        //
        // This is not fixable from out here without deciding what the settings should mean in a
        // multiplayer game - forcing the host's values on everyone, or promoting the whole object
        // into the save. Both are the mod author's call, and both change singleplayer behaviour, so
        // this patch deliberately leaves them alone. Players should agree on identical settings.

        // Reign records. Window_Leadership's pin badges write LeadershipRecord.pinned and generate
        // LeadershipRecord.blurb from the draw code, and both are saved. Nothing in the simulation
        // reads either - they are the history tab's own bookmarks - and the blurb generator wraps
        // itself in Rand.PushState/PopState with a seed derived from the reign, so it neither reads
        // nor disturbs the shared random state. Left unsynced: the cost of a sync worker keyed by
        // (ideo, history index) plus a per-record watch every frame is not worth a bookmark.

        // Debug actions. ILE_DebugActions starts elections, conclaves, challenges and crises
        // directly; multiplayer handles dev-mode actions through its own path and they are not
        // expected to be desync-free anyway.

        #endregion
    }

    /// <summary>
    /// Registers a sync method by its full <c>Type:Method</c> name, warning instead of throwing if
    /// it is missing - a wrong AccessTools string would otherwise be a startup exception in every
    /// session.
    /// </summary>
    private static void TrySyncMethod(string methodName)
    {
        var method = AccessTools.Method(methodName);

        if (method == null)
        {
            Log.Warning($"MPCompat :: Ideology Leadership Expanded - could not find {methodName}, skipping");
            return;
        }

        MP.RegisterSyncMethod(method);
    }

    /// <summary>
    /// Registers compiler-generated lambdas. <c>MpMethodUtil.GetLambda</c> throws when an ordinal
    /// no longer exists, which after a mod update would take down every session at startup, so a
    /// missing lambda degrades to a warning and an unsynced button instead.
    /// </summary>
    private static void TryLambdaDelegate(string typeName, string methodName, string[] fields, params int[] ordinals)
    {
        try
        {
            MpCompat.RegisterLambdaDelegate(typeName, methodName, fields, ordinals);
        }
        catch (Exception e)
        {
            Log.Warning($"MPCompat :: Ideology Leadership Expanded - could not register the lambdas of {typeName}:{methodName} ({e.Message}), skipping");
        }
    }

    /// <summary>
    /// IdeoLeadershipData has no id of its own; it is always reached as
    /// <c>LeadershipManager.Instance.DataFor(ideo)</c>, and that lookup creates the entry when it is
    /// missing. So only the Ideo travels, and the receiving side resolves the blob itself - which
    /// also means a client that has never opened the Leadership window ends up with the same entry
    /// as everyone else.
    /// </summary>
    private static void SyncIdeoLeadershipData(SyncWorker sync, ref object data)
    {
        if (sync.isWriting)
        {
            sync.Write(data == null ? null : (Ideo)ideoLeadershipDataIdeoField.GetValue(data));
        }
        else
        {
            var ideo = sync.Read<Ideo>();
            var manager = ideo == null ? null : managerInstanceGetter.Invoke(null, null);
            data = manager == null ? null : dataForMethod.Invoke(manager, new object[] { ideo });
        }
    }

    // __args rather than named parameters: the first and last arguments are ILE_DecisionDef and
    // DecisionUtility.CostKind, neither of which exists at compile time here.
    private static bool TryPayCostPrefix(object[] __args, ref bool __result)
    {
        // Singleplayer, and the replay of SyncedPayCost below, both pay for real.
        if (!MP.IsInMultiplayer || !MP.InInterface)
            return true;

        // The button only wants to know whether it may call Commit(), and CanAfford answers exactly
        // that without touching anything. The payment is issued as its own command, which lands
        // just before the Enact command Commit() produces.
        __result = (bool)canAffordMethod.Invoke(null, __args);

        if (__result)
            SyncedPayCost((Def)__args[0], (Ideo)__args[1], (Pawn)__args[2], Convert.ToInt32(__args[3]));

        return false;
    }

    // Declared as Def rather than ILE_DecisionDef: multiplayer's def sync worker is implicit and
    // writes the concrete def type alongside the short hash, so the base type is enough.
    //
    // If the colony's silver ran out between the click and the command executing, TryPayCost simply
    // returns false on every client alike and the edict is enacted for free. That is a rare and
    // consistent outcome, which is all that matters here.
    private static void SyncedPayCost(Def decision, Ideo ideo, Pawn leader, int costKind)
    {
        tryPayCostMethod.Invoke(null, new object[]
        {
            decision, ideo, leader, Enum.ToObject(costKindType, costKind),
        });
    }

    // Arguments are (IdeoLeadershipData d, Ideo ideo, GovernanceType g, GovernanceType autoType);
    // the two enums are the mod's own, hence __args again.
    private static bool ApplyGovOverridePrefix(object[] __args)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface)
            return true;

        var chosen = Convert.ToInt32(__args[2]);
        var automatic = Convert.ToInt32(__args[3]);

        // Mismatched government: the mod opens a confirmation dialog and the write happens in its
        // callback, which is registered as a sync delegate above. Let it run.
        if (chosen != automatic)
            return true;

        SyncedSetGovernmentOverride((Ideo)__args[1], chosen);
        return false;
    }

    private static void SyncedSetGovernmentOverride(Ideo ideo, int governmentOverride)
    {
        var manager = managerInstanceGetter.Invoke(null, null);
        var data = manager == null ? null : dataForMethod.Invoke(manager, new object[] { ideo });

        if (data != null)
            governmentOverrideRawField.SetValue(data, governmentOverride);
    }

    private static void WatchWindowFieldsPrefix(object __instance, ref bool __state)
    {
        if (!MP.IsInMultiplayer)
            return;

        // The window's draw code always works on DataFor(selected), so watching that one blob
        // covers every inline write without creating entries for ideoligions nobody is looking at.
        var ideo = (Ideo)windowSelectedIdeoField.GetValue(__instance);
        if (ideo == null)
            return;

        var manager = managerInstanceGetter.Invoke(null, null);
        if (manager == null)
            return;

        var data = dataForMethod.Invoke(manager, new object[] { ideo });
        if (data == null)
            return;

        __state = true;
        MP.WatchBegin();
        ignoringPreceptsField.Watch(data);
        heirField.Watch(data);
        governmentOverrideField.Watch(data);
    }

    private static void WatchWindowFieldsPostfix(bool __state)
    {
        if (__state)
            MP.WatchEnd();
    }

    private static void EnsureSnapshotPrefix()
    {
        if (MP.IsInMultiplayer && !MP.InInterface)
            worldDominationCacheStampField.SetValue(null, float.MinValue);
    }
}
