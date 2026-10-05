using HarmonyLib;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Smart Meditation by PureMJ</summary>
/// <remarks>
/// The prefix on <c>JobGiver_GetJoy.TryGiveJobFromJoyGiverDefDirect</c> decides whether a meditative
/// joy job is swapped for plain meditation by rolling a static, unseeded <see cref="System.Random"/>.
/// Joy job selection runs on every client, so each one may hand the pawn a different job.
/// The field is replaced with <see cref="PatchingUtilities.RandRedirector"/>, which draws from
/// <see cref="Rand"/> instead.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2800676538"/>
[MpCompatFor("puremj.mjrimmods.smartmeditation")]
public class SmartMeditation
{
    public SmartMeditation(ModContentPack mod)
    {
        var field = AccessTools.DeclaredField("MjRimMods.SmartMeditation.TryGiveJobFromJoyGiverDefDirectPatch:rand");

        if (field == null)
            Log.Error("MPCompat :: SmartMeditation - could not find TryGiveJobFromJoyGiverDefDirectPatch:rand, joy job selection will desync");
        else
            field.SetValue(null, PatchingUtilities.RandRedirector.Instance);
    }
}
