using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Triumphant Research by ferny</summary>
/// <remarks>
/// The ResearchManager.FinishProject prefix decides between the mod's completion window and the
/// vanilla completion letter from ResearchSnoozeTracker.IsSnoozed, a static tick saved with the
/// world. The snooze is set from the completion window's float menu (Snooze(int)) and cleared from
/// the mod settings (CancelSnooze), both on the clicking client only - so the next finished project
/// sent the vanilla letter (a letter id) on one client and not on the others. Both setters synced.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3647618250"/>
[MpCompatFor("ferny.TriumphantResearch")]
public class TriumphantResearch
{
    public TriumphantResearch(ModContentPack mod)
    {
        var type = AccessTools.TypeByName("TriumphantResearch.ResearchSnoozeTracker");
        if (type == null)
        {
            Log.Warning("MPCompat :: Triumphant Research - could not find type TriumphantResearch.ResearchSnoozeTracker, the research snooze stays unsynced");
            return;
        }

        MP.RegisterSyncMethod(type, "Snooze");
        MP.RegisterSyncMethod(type, "CancelSnooze");
    }
}
