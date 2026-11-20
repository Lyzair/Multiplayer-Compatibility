using System;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Custom Quest Framework by HaiLuan</summary>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2978572782"/>
/// <see href="https://github.com/ying636/Custom-Quest-Framework"/>
[MpCompatFor("HaiLuan.CustomQuestFramework")]
public class CustomQuestFramework
{
    public CustomQuestFramework(ModContentPack mod)
    {
        LongEventHandler.ExecuteWhenFinished(Init);
    }

    private static void Init()
    {
        InitSaveCleanup();

        var type = AccessTools.TypeByName("QuestEditor_Library.Patch_AddCaravanAction");
        if (type == null)
        {
            Log.Warning("MPCompat :: Custom Quest Framework - could not find type QuestEditor_Library.Patch_AddCaravanAction, skipping");
            return;
        }

        // Caravan.GetGizmos postfix: one Command_Action per CaravanActionDef whose action puts the def
        // on cooldown in GameComponent_Editor.CACDS and runs its WorldActions on the caravan.
        // Ordinals 0 and 1 are the FindAll/Exists predicates, 2 the action (<>c__DisplayClass0_1,
        // fields item and CS$<>8__locals1 holding __instance and comp).
        MpCompat.RegisterLambdaDelegate(type, "PostFix",
            ["item", "CS$<>8__locals1/__instance", "CS$<>8__locals1/comp"], 2);
    }

    // CQF's ExposeData prunes runtime collections (dialogs of despawned things, ended quests' data, ...) while saving.
    // In MP only the host saves outside a join point (Multiplayer.reloading), so only the saved copy is pruned then.
    private static void InitSaveCleanup()
    {
        var hook = AccessTools.DeclaredField(AccessTools.TypeByName("QuestEditor_Library.CQFSaveCleanup"), "PruneLiveState");
        var reloadingField = AccessTools.DeclaredField(AccessTools.TypeByName("Multiplayer.Client.Multiplayer"), "reloading");
        if (hook == null || reloadingField == null)
        {
            Log.Warning("MPCompat :: Custom Quest Framework - CQFSaveCleanup.PruneLiveState (older CQF) or Multiplayer.reloading not found, host saves prune dialogs, quest data, duty runtimes and level schedules on the host alone");
            return;
        }

        var reloading = AccessTools.StaticFieldRefAccess<bool>(reloadingField);
        hook.SetValue(null, new Func<bool>(() => !MP.IsInMultiplayer || reloading()));
    }
}
