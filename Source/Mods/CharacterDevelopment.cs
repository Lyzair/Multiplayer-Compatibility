using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using Verse;
using Verse.Sound;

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

        // GenerateNodeForRarity (inside the synced GenerateGlobalRewardBubbles and the bestow command) takes
        // the map for reward items and pawns from `Find.AnyPlayerHomeMap ?? Find.CurrentMap`; the fallback is
        // this player's view (sync-lint sim-input). In MP it becomes null: no home map, no bubble, on every peer.
        var generateNode = AccessTools.DeclaredMethod(utilityType, "GenerateNodeForRarity");

        if (generateNode == null)
            Log.Warning("MPCompat :: Character Development - could not find WantsAndQuirksUtility:GenerateNodeForRarity, its CurrentMap fallback stays");
        else
            MpCompat.harmony.Patch(generateNode, transpiler: new HarmonyMethod(typeof(CharacterDevelopment), nameof(CurrentMapToNullInMp)));

        // The bestow replacement bubble runs inside the synced bestow command (see "Bestow reward");
        // the characters tab's PreOpen cleanup stays client-local (see the "Not patched" region), so
        // the values it produces cannot be made to agree. What must not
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
        SetUpQuirkRemoval();
        SetUpWantListEdits();
        SetUpBestowReward(utilityType, addQuirk, generateBubbles);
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

    #region Quirk removal

    // The X on a quirk in the pawn's Wants tab opens a confirmation whose delegate
    // (ITab_Pawn_WantsAndQuirks.<>c__DisplayClass19_1.<DrawQuirks>b__0) calls
    // quirk.def.Worker.OnRemoved(pawn, quirk) - removing the granted gene, hediff, trait or bond -
    // and data.quirks.RemoveAt(qIndex), on the clicking client only (sync-lint ui-sim-call
    // RemoveGene/RemoveHediff, ISSUES #261). The closure holds the Quirk and PawnWantsData, which have
    // no sync worker, so the prefix converts the click into (pawn, index, quirk loadID), sends that and
    // cancels the local run; every peer then removes the quirk it finds at that index, if its loadID
    // still matches.
    private static AccessTools.FieldRef<object, object> removeQuirkOuter;
    private static AccessTools.FieldRef<object, int> removeQuirkIndex;
    private static AccessTools.FieldRef<object, object> removeQuirkQuirk;
    private static AccessTools.FieldRef<object, Pawn> removeQuirkPawn;
    private static FieldInfo quirksField;
    private static FieldInfo quirkDefField;
    private static FieldInfo quirkLoadIdField;
    private static PropertyInfo rewardDefWorker;
    private static MethodInfo rewardWorkerOnRemoved;

    private static void SetUpQuirkRemoval()
    {
        var tabType = AccessTools.TypeByName("WantsAndQuirks.ITab_Pawn_WantsAndQuirks");
        var dataType = AccessTools.TypeByName("WantsAndQuirks.PawnWantsData");
        var quirkType = AccessTools.TypeByName("WantsAndQuirks.Quirk");
        var rewardDefType = AccessTools.TypeByName("WantsAndQuirks.RewardDef");
        var rewardWorkerType = AccessTools.TypeByName("WantsAndQuirks.RewardWorker");
        MethodInfo lambda = null;
        try
        {
            if (tabType != null)
                lambda = MpMethodUtil.GetLambda(tabType, "DrawQuirks", MethodType.Normal, null, 0);
        }
        catch (Exception e)
        {
            Log.Warning($"MPCompat :: Character Development - could not find the quirk removal delegate: {e.Message}");
        }

        if (lambda == null || dataType == null || quirkType == null || rewardDefType == null || rewardWorkerType == null || getWantsDataMethod == null)
        {
            Log.Warning("MPCompat :: Character Development - could not set up the quirk removal patch, removing a quirk will desync");
            return;
        }

        var closureType = lambda.DeclaringType;
        var outerField = AccessTools.GetDeclaredFields(closureType).FirstOrDefault(f => f.FieldType.Name.Contains("DisplayClass"));
        if (outerField == null)
        {
            Log.Warning("MPCompat :: Character Development - quirk removal closure has no outer closure field, removing a quirk will desync");
            return;
        }

        removeQuirkOuter = AccessTools.FieldRefAccess<object>(closureType, outerField.Name);
        removeQuirkIndex = AccessTools.FieldRefAccess<int>(closureType, "qIndex");
        removeQuirkQuirk = AccessTools.FieldRefAccess<object>(closureType, "quirk");
        removeQuirkPawn = AccessTools.FieldRefAccess<Pawn>(outerField.FieldType, "pawn");
        quirksField = AccessTools.DeclaredField(dataType, "quirks");
        quirkDefField = AccessTools.DeclaredField(quirkType, "def");
        quirkLoadIdField = AccessTools.DeclaredField(quirkType, "loadID");
        rewardDefWorker = AccessTools.DeclaredProperty(rewardDefType, "Worker");
        rewardWorkerOnRemoved = AccessTools.DeclaredMethod(rewardWorkerType, "OnRemoved");

        MP.RegisterSyncMethod(typeof(CharacterDevelopment), nameof(SyncedRemoveQuirk));
        MpCompat.harmony.Patch(lambda, prefix: new HarmonyMethod(typeof(CharacterDevelopment), nameof(PreRemoveQuirk)));
    }

    private static bool PreRemoveQuirk(object __instance)
    {
        if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
            return true;

        var pawn = removeQuirkPawn(removeQuirkOuter(__instance));
        var quirk = removeQuirkQuirk(__instance);
        if (pawn == null || quirk == null)
            return true;

        SyncedRemoveQuirk(pawn, removeQuirkIndex(__instance), (int)quirkLoadIdField.GetValue(quirk));
        return false;
    }

    private static void SyncedRemoveQuirk(Pawn pawn, int index, int loadId)
    {
        var data = getWantsDataMethod.Invoke(null, new object[] { pawn });
        if (data == null || quirksField.GetValue(data) is not IList quirks || index < 0 || index >= quirks.Count)
            return;

        var quirk = quirks[index];
        if (quirk == null || (int)quirkLoadIdField.GetValue(quirk) != loadId)
            return;

        var def = quirkDefField.GetValue(quirk);
        var worker = def == null ? null : rewardDefWorker.GetValue(def);
        if (worker != null)
            rewardWorkerOnRemoved.Invoke(worker, new[] { pawn, quirk });
        quirks.RemoveAt(index);
    }

    #endregion

    #region Want dismiss and reorder

    // ITab_Pawn_WantsAndQuirks.DrawWants edits the saved activeWants list inline on the clicking peer
    // (sync-lint ui-write, ISSUES #297): the X button calls activeWants.RemoveAt(i) in the method body, and the
    // drag-reorder callback (<>c__DisplayClass18_0.<DrawWants>b__0, handed to ReorderableWidget.NewGroup) does
    // Insert(to)/RemoveAt. The list order is simulation input - MentalBreakWorker_WantBreak picks
    // activeWants.RandomElement() - so a one-sided reorder desyncs the next want break. Neither the closure
    // (captures only PawnWantsData) nor the RemoveAt call knows the pawn, so a DrawWants prefix remembers the pawn
    // being drawn; both edits are then sent as (pawn, index, want defName + assignedTick) and replayed on every peer
    // only if the want at that index is still the same one.
    private static Pawn drawnWantsPawn;
    private static object drawnWantsData;
    private static FieldInfo wantDefField;
    private static FieldInfo wantAssignedTickField;
    private static AccessTools.FieldRef<object, object> reorderClosureData;

    private static void SetUpWantListEdits()
    {
        var tabType = AccessTools.TypeByName("WantsAndQuirks.ITab_Pawn_WantsAndQuirks");
        var wantType = AccessTools.TypeByName("WantsAndQuirks.ActiveWant");
        var drawWants = tabType == null ? null : AccessTools.DeclaredMethod(tabType, "DrawWants");
        wantDefField = wantType == null ? null : AccessTools.DeclaredField(wantType, "def");
        wantAssignedTickField = wantType == null ? null : AccessTools.DeclaredField(wantType, "assignedTick");

        if (drawWants == null || wantDefField == null || wantAssignedTickField == null || getWantsDataMethod == null || activeWantsField == null)
        {
            Log.Warning("MPCompat :: Character Development - could not set up the want dismiss/reorder patch, dismissing or reordering wants will desync");
            return;
        }

        MP.RegisterSyncMethod(typeof(CharacterDevelopment), nameof(SyncedDismissWant));
        MP.RegisterSyncMethod(typeof(CharacterDevelopment), nameof(SyncedReorderWant));
        MpCompat.harmony.Patch(drawWants,
            prefix: new HarmonyMethod(typeof(CharacterDevelopment), nameof(PreDrawWants)),
            transpiler: new HarmonyMethod(typeof(CharacterDevelopment), nameof(ReplaceWantDismiss)));

        MethodInfo reorder = null;
        try
        {
            reorder = MpMethodUtil.GetLambda(tabType, "DrawWants", MethodType.Normal, null, 0);
        }
        catch (Exception e)
        {
            Log.Warning($"MPCompat :: Character Development - could not find the want reorder delegate: {e.Message}");
        }

        var dataField = reorder == null ? null : AccessTools.DeclaredField(reorder.DeclaringType, "data");
        if (reorder == null || dataField == null || reorder.GetParameters().Length != 2)
        {
            Log.Warning("MPCompat :: Character Development - want reorder delegate has an unexpected shape, reordering wants will desync");
            return;
        }

        reorderClosureData = AccessTools.FieldRefAccess<object>(reorder.DeclaringType, dataField.Name);
        MpCompat.harmony.Patch(reorder, prefix: new HarmonyMethod(typeof(CharacterDevelopment), nameof(PreReorderWants)));
    }

    private static void PreDrawWants(Pawn pawn, object data)
    {
        drawnWantsPawn = pawn;
        drawnWantsData = data;
    }

    private static IEnumerable<CodeInstruction> ReplaceWantDismiss(IEnumerable<CodeInstruction> instr, MethodBase original)
    {
        var replacement = AccessTools.DeclaredMethod(typeof(CharacterDevelopment), nameof(DismissWant));
        var replaced = 0;

        foreach (var ci in instr)
        {
            if ((ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call) && ci.operand is MethodInfo { Name: "RemoveAt" } m &&
                m.DeclaringType is { IsGenericType: true } t && t.GetGenericTypeDefinition() == typeof(List<>) &&
                t.GetGenericArguments()[0].Name == "ActiveWant")
            {
                ci.opcode = OpCodes.Call;
                ci.operand = replacement;
                replaced++;
            }

            yield return ci;
        }

        if (replaced != 1)
            Log.Warning($"MPCompat :: Character Development - expected 1 activeWants.RemoveAt in {original.FullDescription()}, replaced {replaced}");
    }

    private static void DismissWant(IList wants, int index)
    {
        if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || drawnWantsPawn == null ||
            activeWantsField.GetValue(drawnWantsData) != wants || index < 0 || index >= wants.Count)
        {
            wants.RemoveAt(index);
            return;
        }

        var want = wants[index];
        SyncedDismissWant(drawnWantsPawn, index, WantDefName(want), (int)wantAssignedTickField.GetValue(want));
    }

    private static bool PreReorderWants(object __instance, int from, int to)
    {
        if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || drawnWantsPawn == null)
            return true;

        var data = reorderClosureData(__instance);
        if (data == null || data != drawnWantsData || activeWantsField.GetValue(data) is not IList wants || from < 0 || from >= wants.Count)
            return true;

        var want = wants[from];
        SyncedReorderWant(drawnWantsPawn, from, to, WantDefName(want), (int)wantAssignedTickField.GetValue(want));
        return false;
    }

    private static string WantDefName(object want) => (wantDefField.GetValue(want) as Def)?.defName;

    private static IList ResolveWants(Pawn pawn, int index, string defName, int assignedTick)
    {
        var data = getWantsDataMethod.Invoke(null, new object[] { pawn });
        if (data == null || activeWantsField.GetValue(data) is not IList wants || index < 0 || index >= wants.Count)
            return null;

        var want = wants[index];
        if (want == null || WantDefName(want) != defName || (int)wantAssignedTickField.GetValue(want) != assignedTick)
            return null;
        return wants;
    }

    private static void SyncedDismissWant(Pawn pawn, int index, string defName, int assignedTick)
        => ResolveWants(pawn, index, defName, assignedTick)?.RemoveAt(index);

    // Same edit as the mod's callback: insert at the drop slot, then remove the original entry.
    private static void SyncedReorderWant(Pawn pawn, int from, int to, string defName, int assignedTick)
    {
        var wants = ResolveWants(pawn, from, defName, assignedTick);
        if (wants == null || to < 0 || to > wants.Count)
            return;

        wants.Insert(to, wants[from]);
        wants.RemoveAt(from < to ? from : from + 1);
    }

    #endregion

    #region Bestow reward

    // Dialog_BestowReward.DoWindowContents handles the recipient row click inline (sync-lint ui-write, ISSUES #301):
    // it spends a reward point (PawnWantsData.rewardPoints with pawnSpecificRewardPoints, else State.rewardPoints),
    // calls AddQuirk, and then either rerolls the whole board (GenerateGlobalRewardBubbles) or removes the claimed
    // node and adds one GenerateSingleRewardBubble. Only AddQuirk and the full reroll were synced, so the points and
    // the offered board diverged on the clicking peer. A transpiler hooks the row's ButtonInvisible result: in MP the
    // click is sent as (recipient, node index, def/item defName, target pawn id) and the local run is skipped; every
    // peer then replays the whole transaction against the node it finds at that index, if it is still the same one.
    // The replacement bubble's rolls run inside the command (push/pop around GenerateSingleRewardBubble keeps the
    // world RNG untouched and starts from the same state on every peer), so the new board agrees.
    private static AccessTools.FieldRef<object, object> bestowDialogNode;
    private static FieldInfo stateRewardPointsField;
    private static FieldInfo stateRewardNodesField;
    private static FieldInfo modSettingsField;
    private static FieldInfo settingsPawnSpecificField;
    private static FieldInfo settingsRerollField;
    private static FieldInfo dataRewardPointsField;
    private static FieldInfo nodeDefField;
    private static FieldInfo nodeItemField;
    private static FieldInfo nodePawnTargetField;
    private static MethodInfo addQuirkMethod;
    private static MethodInfo generateGlobalBubblesMethod;
    private static MethodInfo generateSingleBubbleMethod;
    private static Type charactersTabType;
    private static MethodInfo initPhysicsMethod;

    private static void SetUpBestowReward(Type utilityType, MethodInfo addQuirk, MethodInfo generateBubbles)
    {
        var dialogType = AccessTools.TypeByName("WantsAndQuirks.Dialog_BestowReward");
        var stateType = AccessTools.TypeByName("WantsAndQuirks.State");
        var modType = AccessTools.TypeByName("WantsAndQuirks.WantsAndQuirksMod");
        var settingsType = AccessTools.TypeByName("WantsAndQuirks.WantsAndQuirksSettings");
        var dataType = AccessTools.TypeByName("WantsAndQuirks.PawnWantsData");
        var nodeType = AccessTools.TypeByName("WantsAndQuirks.RewardNode");
        charactersTabType = AccessTools.TypeByName("WantsAndQuirks.MainTabWindow_Characters");

        var doWindowContents = dialogType == null ? null : AccessTools.DeclaredMethod(dialogType, nameof(Window.DoWindowContents));
        stateRewardPointsField = stateType == null ? null : AccessTools.DeclaredField(stateType, "rewardPoints");
        stateRewardNodesField = stateType == null ? null : AccessTools.DeclaredField(stateType, "rewardNodes");
        modSettingsField = modType == null ? null : AccessTools.DeclaredField(modType, "settings");
        settingsPawnSpecificField = settingsType == null ? null : AccessTools.DeclaredField(settingsType, "pawnSpecificRewardPoints");
        settingsRerollField = settingsType == null ? null : AccessTools.DeclaredField(settingsType, "rerollBubblesOnSelection");
        dataRewardPointsField = dataType == null ? null : AccessTools.DeclaredField(dataType, "rewardPoints");
        nodeDefField = nodeType == null ? null : AccessTools.DeclaredField(nodeType, "def");
        nodeItemField = nodeType == null ? null : AccessTools.DeclaredField(nodeType, "item");
        nodePawnTargetField = nodeType == null ? null : AccessTools.DeclaredField(nodeType, "pawnTarget");
        generateSingleBubbleMethod = AccessTools.DeclaredMethod(utilityType, "GenerateSingleRewardBubble");
        initPhysicsMethod = charactersTabType == null ? null : AccessTools.DeclaredMethod(charactersTabType, "InitPhysics");
        addQuirkMethod = addQuirk;
        generateGlobalBubblesMethod = generateBubbles;

        if (doWindowContents == null || AccessTools.DeclaredField(dialogType, "node") == null || stateRewardPointsField == null ||
            stateRewardNodesField == null || modSettingsField == null || settingsPawnSpecificField == null || settingsRerollField == null ||
            dataRewardPointsField == null || nodeDefField == null || nodeItemField == null || nodePawnTargetField == null ||
            addQuirk == null || generateBubbles == null || generateSingleBubbleMethod == null || getWantsDataMethod == null)
        {
            Log.Warning("MPCompat :: Character Development - could not set up the bestow reward patch, bestowing a reward will desync reward points and the reward board");
            return;
        }

        bestowDialogNode = AccessTools.FieldRefAccess<object>(dialogType, "node");
        MP.RegisterSyncMethod(typeof(CharacterDevelopment), nameof(SyncedBestowReward));
        MpCompat.harmony.Patch(doWindowContents,
            transpiler: new HarmonyMethod(typeof(CharacterDevelopment), nameof(InterceptBestowRowClick)));
    }

    private static IEnumerable<CodeInstruction> InterceptBestowRowClick(IEnumerable<CodeInstruction> instr, MethodBase original)
    {
        var buttonInvisible = AccessTools.DeclaredMethod(typeof(Widgets), nameof(Widgets.ButtonInvisible));
        var replacement = AccessTools.DeclaredMethod(typeof(CharacterDevelopment), nameof(BestowRowClicked));
        object pawnLocal = null;
        var patched = 0;

        foreach (var ci in instr)
        {
            yield return ci;

            // The foreach variable: the first Pawn local stored in the method (List<Pawn>.Enumerator.Current).
            if (pawnLocal == null && (ci.opcode == OpCodes.Stloc || ci.opcode == OpCodes.Stloc_S) &&
                ci.operand is LocalBuilder { LocalType: var lt } && lt == typeof(Pawn))
                pawnLocal = ci.operand;

            if (pawnLocal != null && patched == 0 && ci.Calls(buttonInvisible))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldloc, pawnLocal);
                yield return new CodeInstruction(OpCodes.Call, replacement);
                patched++;
            }
        }

        if (patched != 1)
            Log.Warning($"MPCompat :: Character Development - could not hook the recipient row click in {original.FullDescription()}, bestowing a reward will desync");
    }

    private static bool BestowRowClicked(bool clicked, Window dialog, Pawn recipient)
    {
        if (!clicked || !MP.IsInMultiplayer || MP.IsExecutingSyncCommand || recipient == null)
            return clicked;

        var node = bestowDialogNode(dialog);
        if (node == null || stateRewardNodesField.GetValue(null) is not IList nodes)
            return clicked;

        var index = nodes.IndexOf(node);
        if (index < 0)
            return clicked;

        SyncedBestowReward(recipient, index, (nodeDefField.GetValue(node) as Def)?.defName,
            (nodeItemField.GetValue(node) as Def)?.defName, (nodePawnTargetField.GetValue(node) as Pawn)?.thingIDNumber ?? -1);
        RimWorld.SoundDefOf.Quest_Succeded.PlayOneShotOnCamera();
        dialog.Close();
        return false;
    }

    private static void SyncedBestowReward(Pawn recipient, int index, string defName, string itemDefName, int targetId)
    {
        if (recipient == null || stateRewardNodesField.GetValue(null) is not IList nodes || index < 0 || index >= nodes.Count)
            return;

        var node = nodes[index];
        var def = node == null ? null : nodeDefField.GetValue(node) as Def;
        var item = node == null ? null : nodeItemField.GetValue(node) as Def;
        var target = node == null ? null : nodePawnTargetField.GetValue(node) as Pawn;
        if (def == null || def.defName != defName || item?.defName != itemDefName || (target?.thingIDNumber ?? -1) != targetId)
            return;

        // Same transaction as the dialog's row click.
        var settings = modSettingsField.GetValue(null);
        if ((bool)settingsPawnSpecificField.GetValue(settings))
        {
            var data = getWantsDataMethod.Invoke(null, new object[] { recipient });
            if (data != null && (int)dataRewardPointsField.GetValue(data) is var points and > 0)
                dataRewardPointsField.SetValue(data, points - 1);
        }
        else
        {
            stateRewardPointsField.SetValue(null, Math.Max((int)stateRewardPointsField.GetValue(null) - 1, 0));
        }

        addQuirkMethod.Invoke(null, new object[] { recipient, def, item, target });

        if ((bool)settingsRerollField.GetValue(settings))
        {
            generateGlobalBubblesMethod.Invoke(null, null);
        }
        else if (stateRewardNodesField.GetValue(null) is IList current)
        {
            current.Remove(node);
            var replacement = generateSingleBubbleMethod.Invoke(null, new object[] { current });
            if (replacement != null)
                current.Add(replacement);
        }

        // The open characters tab caches bubble draw state; the dialog's own caller re-inits it after a claim.
        if (initPhysicsMethod != null)
        {
            foreach (var window in Find.WindowStack.Windows)
            {
                if (charactersTabType.IsInstanceOfType(window))
                    initPhysicsMethod.Invoke(window, null);
            }
        }
    }

    #endregion

    #region Not patched

    // Dialog_BestowReward's recipient row click (reward point spend, AddQuirk, bubble replacement) is synced
    // above as one bestow command.
    //
    // ITab_Pawn_WantsAndQuirks's inline edits (want dismiss, want reorder, quirk removal) are synced above.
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

    private static IEnumerable<CodeInstruction> CurrentMapToNullInMp(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        => instr.ReplaceMethod(AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap)),
            AccessTools.DeclaredMethod(typeof(CharacterDevelopment), nameof(CurrentMapOutsideMp)), baseMethod);

    private static Map CurrentMapOutsideMp() => MP.IsInMultiplayer ? null : Find.CurrentMap;
}
