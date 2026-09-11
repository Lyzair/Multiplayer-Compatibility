using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Auto Self-Tend by Funstab</summary>
/// <remarks>Fix for the mod-settings window writing pawn self-tend flags outside the tick</remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3300580124"/>
[MpCompatFor("funstab.autoselftend")]
public class AutoSelfTend
{
    public AutoSelfTend(ModContentPack mod)
    {
        var method = AccessTools.DeclaredMethod("AutoSelfTend.AutoSelfTendGameComp:ApplyAllNow");
        if (method == null)
        {
            Log.Warning("MPCompat :: Auto Self-Tend - could not find method AutoSelfTend.AutoSelfTendGameComp:ApplyAllNow, skipping");
            return;
        }

        MpCompat.harmony.Patch(method,
            prefix: new HarmonyMethod(typeof(AutoSelfTend), nameof(CancelApplyFromSettingsWindow)));
    }

    // The mod flips Pawn_PlayerSettings.selfTend for every colonist whose Medicine skill crosses the
    // configured threshold, and it does that from two places: its game component's tick, every 600
    // ticks, which runs on every client in step; and ApplyAllNow, which Mod.WriteSettings calls when
    // the settings window closes. The second one writes selfTend - and the component's saved
    // "already applied" dictionary - on the closing player's client only, outside the command
    // stream, which then changes which pawns take a doctor job.
    //
    // Cancelling it under MP costs nothing but latency: the periodic pass re-applies the same
    // decision on every client within 600 ticks, and FinalizeInit does it again on load.
    private static bool CancelApplyFromSettingsWindow() => !MP.IsInMultiplayer;

    // Knowingly left alone: the threshold itself. AutoSelfTendGameComp.Apply reads
    // Settings.MinimumSkillLevel and Settings.DisableBelowThreshold inside GameComponentTick, so two
    // players running different values write different selfTend flags on the same tick even with the
    // settings window never opened. The settings are per client and not part of the save, and there
    // is no single entry point that could carry them, so they have to match on every client.
}
