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
        InitSubmapComps();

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
    // Submap building gizmos (ui-audit q8), lambdas on the comp itself (b__N_<ordinal>) in the loaded 1.7 DLL:
    // - CompLandFillable.CompGetGizmosExtra 0: start/cancel landfill flips startLandfill, which gates the landfill job.
    // - CompTransmit.CompGetGizmosExtra 2/3: receiver pick / "Null" from the Dialog_Select the set-receiver gizmo opens.
    // - CompPower_Level.CompGetGizmosExtra 2/3: link / unlink the paired power comp, 6: target output (slider
    //   confirm), 8: output-mode toggle. All of them feed DesiredPowerOutput, which the power net reads in the tick.
    private static void InitSubmapComps()
    {
        foreach (var (typeName, ordinals) in new (string, int[])[]
                 {
                     ("QuestEditor_Library.CompLandFillable", [0]),
                     ("QuestEditor_Library.CompTransmit", [2, 3]),
                     ("QuestEditor_Library.CompPower_Level", [2, 3, 6, 8]),
                 })
        {
            var type = AccessTools.TypeByName(typeName);
            if (type == null)
            {
                Log.Warning($"MPCompat :: Custom Quest Framework - could not find {typeName}, its gizmos stay unsynced");
                continue;
            }

            try
            {
                MpCompat.RegisterLambdaMethod(type, nameof(ThingComp.CompGetGizmosExtra), ordinals);
            }
            catch (Exception e)
            {
                Log.Error($"MPCompat :: Custom Quest Framework - {typeName} gizmo lambdas: {e}");
            }
        }
    }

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
