using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Popup Framework by ferny</summary>
/// <remarks>
/// Syncs the three mutators of the world-saved popup state, all of which are reached from
/// per-client UI.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3654537815"/>
[MpCompatFor("ferny.PopupFramework")]
public class PopupFramework
{
    public PopupFramework(ModContentPack mod)
    {
        // WorldComponent_PopupManager holds the half of the popup state that a PopupDef marks as
        // shared (saveToClient == false): the viewedPopups set and the queuedPopups list, both
        // saved in the World. The other half lives in the mod's settings and is legitimately
        // per-client, so nothing here touches PopupFrameworkSettings.
        var type = AccessTools.TypeByName("PopupFramework.WorldComponent_PopupManager");

        if (type == null)
        {
            Log.Warning("MPCompat :: Popup Framework - could not find type PopupFramework.WorldComponent_PopupManager, skipping");
            return;
        }

        // QueuePopup is the one with a simulation consequence. PopupUtility.ShowPopup parks a
        // delayed popup in queuedPopups, and WorldComponentTick counts every entry down and shows
        // the dialog when it expires - so a list that only one client ever appended to is being
        // ticked by all of them. The triggers that reach it are pure interface events (the
        // Selector.Select postfix, MainButtonWorker.InterfaceTryActivate, the Dialog_Options and
        // Page_ModsConfig hooks), which is exactly when a client would add an entry nobody else
        // has. The simulation-side triggers (Frame.CompleteConstruction, IncidentWorker.TryExecute,
        // Zone.PostRegister) already run on every client and pass straight through.
        //
        // MarkViewed and ResetViewed both mutate the viewedPopups set that ShouldShowPopup reads.
        // MarkViewed comes from Dialog_Popup.PostClose when the player ticks "don't show again" on
        // a world-scoped popup, ResetViewed from the "Reset world popups" button in the mod
        // settings window - the same shape as the reset button in Discoveries. Syncing them means
        // one player dismissing a world popup dismisses it for the colony, which is what
        // saveToClient == false asks for.
        foreach (var name in new[] { "QueuePopup", "MarkViewed", "ResetViewed" })
        {
            var method = AccessTools.DeclaredMethod(type, name);

            if (method == null)
                Log.Warning($"MPCompat :: Popup Framework - could not find PopupFramework.WorldComponent_PopupManager:{name}, skipping it");
            else
                MP.RegisterSyncMethod(method);
        }
    }
}
