using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Character Development by ferny</summary>
/// <remarks>
/// Wants, quirks and the reward bubble board. Everything the player can press lives in the mod's
/// own windows, so the mutations and the Rand rolls behind them all start on a single client.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3770112044"/>
[MpCompatFor("ferny.characterdevelopment")]
public class CharacterDevelopment
{
    #region Fields

    private static MethodInfo getWantsDataMethod;
    private static MethodInfo rerollWantMethod;
    private static FieldInfo activeWantsField;

    private static bool replayingReroll;

    #endregion

    #region Main patch

    public CharacterDevelopment(ModContentPack mod)
    {
        var utilityType = AccessTools.TypeByName("WantsAndQuirks.WantsAndQuirksUtility");

        if (utilityType == null)
        {
            Log.Warning("MPCompat :: Character Development - could not find type WantsAndQuirks.WantsAndQuirksUtility, skipping");
            return;
        }

        // AddQuirk is the whole gameplay effect of bestowing a reward: it appends to the pawn's
        // quirk list and runs RewardWorker.OnAcquired, which is what actually hands out the gene,
        // trait, bond or item. It is only ever called from the mod's own windows (the bestow dialog
        // and the debug action), so registering it replicates the grant without ever intercepting a
        // simulation call.
        var addQuirk = AccessTools.DeclaredMethod(utilityType, "AddQuirk");

        if (addQuirk == null)
            Log.Warning("MPCompat :: Character Development - could not find WantsAndQuirksUtility:AddQuirk, quirk grants will not be synced");
        else
            MP.RegisterSyncMethod(addQuirk);

        // GenerateGlobalRewardBubbles rebuilds State.rewardNodes, which is saved with the World
        // (State.ExposeData is called from a World.ExposeData postfix). It is called when the
        // characters tab is opened on an empty board and again after a reward is claimed with
        // rerollBubblesOnSelection enabled - both client-local moments - and it rolls Rand for every
        // bubble it creates. Syncing it makes one client's reroll everyone's reroll.
        var generateBubbles = AccessTools.DeclaredMethod(utilityType, "GenerateGlobalRewardBubbles");

        if (generateBubbles == null)
            Log.Warning("MPCompat :: Character Development - could not find WantsAndQuirksUtility:GenerateGlobalRewardBubbles, reward bubble rerolls will not be synced");
        else
            MP.RegisterSyncMethod(generateBubbles);

        // The remaining bubble generation runs from window code that stays client-local (see the
        // "Not patched" region), so the values it produces cannot be made to agree. What must not
        // happen is those rolls advancing the RNG the rest of the simulation is using, which is what
        // push/pop prevents. GenerateNodeForRarity is the one that actually rolls (TryRandomElement,
        // RandomElement and two Rand.Range calls for the bubble position); GenerateSingleRewardBubble
        // adds a Rand.Value on top to pick the rarity.
        //
        // GenerateGlobalRewardBubbles is deliberately left out: it is synced above, and wrapping a
        // synced method would only hide its rolls from a stream every client is walking in step.
        PatchingUtilities.PatchPushPopRand(new[]
        {
            "WantsAndQuirks.WantsAndQuirksUtility:GenerateSingleRewardBubble",
            "WantsAndQuirks.WantsAndQuirksUtility:GenerateNodeForRarity",
        });

        SetUpWantReroll(utilityType);
    }

    #endregion

    #region Want reroll

    // The reroll arrow on a want in the pawn's Wants tab calls RerollWant, which rolls a
    // replacement want (Rand, through GenerateRandomWant) and writes it into the pawn's saved
    // activeWants list. Registering RerollWant itself is not possible: its second and third
    // parameters are PawnWantsData and ActiveWant, neither of which is ILoadReferenceable and
    // neither of which knows the pawn it belongs to, so there is nothing for a sync worker to write.
    //
    // The pawn plus the index into activeWants identifies the same want on every client, so the
    // prefix converts the call into that form, sends it, and cancels the local execution.
    private static void SetUpWantReroll(Type utilityType)
    {
        rerollWantMethod = AccessTools.DeclaredMethod(utilityType, "RerollWant");
        getWantsDataMethod = AccessTools.DeclaredMethod(utilityType, "GetWantsData");

        var dataType = AccessTools.TypeByName("WantsAndQuirks.PawnWantsData");
        activeWantsField = dataType == null ? null : AccessTools.DeclaredField(dataType, "activeWants");

        if (rerollWantMethod == null || getWantsDataMethod == null || activeWantsField == null)
        {
            Log.Warning("MPCompat :: Character Development - could not set up the want reroll patch, rerolling a want will desync");
            return;
        }

        MP.RegisterSyncMethod(typeof(CharacterDevelopment), nameof(SyncedRerollWant));
        MpCompat.harmony.Patch(rerollWantMethod,
            prefix: new HarmonyMethod(typeof(CharacterDevelopment), nameof(PreRerollWant)));
    }

    private static bool PreRerollWant(Pawn pawn, object data, object want)
    {
        if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || replayingReroll || pawn == null)
            return true;

        if (activeWantsField.GetValue(data) is not IList wants)
            return true;

        var index = wants.IndexOf(want);
        if (index < 0)
            return true;

        SyncedRerollWant(pawn, index);
        return false;
    }

    private static void SyncedRerollWant(Pawn pawn, int index)
    {
        var data = getWantsDataMethod.Invoke(null, new object[] { pawn });
        if (data == null || activeWantsField.GetValue(data) is not IList wants)
            return;

        if (index < 0 || index >= wants.Count)
            return;

        replayingReroll = true;
        try
        {
            rerollWantMethod.Invoke(null, new[] { pawn, data, wants[index] });
        }
        finally
        {
            replayingReroll = false;
        }
    }

    #endregion

    #region Not patched

    // Dialog_BestowReward: the recipient row's transaction is written inline in DoWindowContents
    // rather than in a method of its own, so only the AddQuirk call inside it can be intercepted.
    // The reward point spend around it (State.rewardPoints, or PawnWantsData.rewardPoints with
    // pawnSpecificRewardPoints enabled) and the single-bubble replacement that follows it
    // (State.rewardNodes.Remove plus GenerateSingleRewardBubble, the default path when
    // rerollBubblesOnSelection is off) therefore stay on the clicking client. The quirk itself -
    // the part that changes a pawn - is replicated; the counters and the board on offer can drift
    // apart until a reload. Making those agree needs an entry point in the mod, not a patch here.
    //
    // ITab_Pawn_WantsAndQuirks has the same problem for three smaller edits, all written inline:
    // dismissing a want with the X button (activeWants.RemoveAt), dragging wants into a new order
    // (the ReorderableWidget.NewGroup callback) and the quirk removal confirmation, whose delegate
    // captures the Quirk and PawnWantsData that cannot be serialized.
    //
    // MainTabWindow_Characters.PreOpen prunes wants whose target pawn has gone
    // (RemoveWantsWithNullPawns) and drops reward nodes whose target pawn has gone
    // (ValidateRewardNodes) on whichever client opens the tab. Both are convergent cleanups of
    // already-invalid entries rather than fresh decisions, and the Rand that ValidateRewardNodes
    // spends replacing a dropped node is covered by the push/pop above.
    //
    // The mod's settings are read throughout simulation, not just in its settings window:
    // enableWantsSystem and enableCharactersMenu gate CanHaveWants, maxActiveWants and the want
    // interval drive TickWants from Pawn.TickRare, pointsNeededForReward and
    // pointsNeededIncreasePerCompletion decide when AddCharacterPoints hands out a reward point,
    // and pawnSpecificRewardPoints decides whether that point lands on the pawn or on the world.
    // Those are per-client values with no shared source to sync, so every player in a session has
    // to be on identical Character Development settings.

    #endregion
}
