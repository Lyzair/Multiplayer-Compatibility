using HarmonyLib;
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
}
