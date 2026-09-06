using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Discoveries by ferny</summary>
/// <remarks>Fix for an unsynced mod-settings button</remarks>
/// <see href="https://github.com/ferny-b/Discoveries"/>
[MpCompatFor("ferny.Discoveries")]
public class DiscoveriesCompat
{
    public DiscoveriesCompat(ModContentPack mod)
    {
        // "Reset Save File" button in mod settings (DiscoveriesMod.DoSettingsWindowContents), only
        // enabled/relevant when settings.saveToClient == false - the mode where DiscoveryTracker's
        // HashSets are part of the shared World save (see World_ExposeData_Patch). Clears 5 static
        // HashSets with no sync, so one client's click silently diverges from the rest until the
        // next save/load forces a resolution.
        //
        // The sibling "Reset Client" button (saveToClient == true) calls the same Reset() method,
        // but in that mode the state is client-local (saved to Mod Settings, not the World), so it's
        // legitimately per-client and intentionally left as-is. Registering the sync here can't be
        // conditioned on saveToClient (that's a runtime UI branch, not something RegisterSyncMethod
        // gates on) - the client-only path routing through the same synced method too is a minor,
        // pre-existing imprecision (also true of the unpatched mod) and out of scope.
        MP.RegisterSyncMethod(AccessTools.Method("Discoveries.DiscoveryTracker:Reset"));
    }
}
