using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Most Skilled Bill Restriction by Matheus</summary>
/// <remarks>
/// Patch_PawnAllowedToStartAnew.Prefix (on Bill.PawnAllowedToStartAnew) keeps the highest skill among eligible
/// colonists in globalSkillCache with an expiry of TicksGame + 30, not per tick. The float menu's work-giver probe
/// (and any bill UI asking PawnAllowedToStartAnew) filled or refreshed an entry on the clicking peer at that peer's
/// tick, so for up to 30 ticks its job search compared against a maximum from an earlier tick while the other peers
/// computed theirs later - a skill gain, a downed or departed colonist in between gave a different "most skilled"
/// answer (sync-lint proof ui-state). In the interface the cache is put back as it was after the check; the answer
/// itself is unchanged.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3757516418"/>
[MpCompatFor("Matheus.MostSkilledBill")]
public class MostSkilledBill
{
    private static IDictionary skillCache;
    private static readonly List<DictionaryEntry> savedEntries = new();

    public MostSkilledBill(ModContentPack mod)
    {
        var type = AccessTools.TypeByName("MostSkilledBill.Patch_PawnAllowedToStartAnew");
        var prefix = type == null ? null : AccessTools.DeclaredMethod(type, "Prefix");
        skillCache = type == null ? null : AccessTools.DeclaredField(type, "globalSkillCache")?.GetValue(null) as IDictionary;
        if (prefix == null || skillCache == null)
        {
            Log.Warning("MPCompat :: Most Skilled Bill Restriction - could not find Patch_PawnAllowedToStartAnew.Prefix/globalSkillCache, interface bill checks keep refreshing the skill cache");
            return;
        }

        MpCompat.harmony.Patch(prefix,
            prefix: new HarmonyMethod(typeof(MostSkilledBill), nameof(PreSkillCheck)),
            finalizer: new HarmonyMethod(typeof(MostSkilledBill), nameof(RestoreSkillCache)));
    }

    private static void PreSkillCheck(out bool __state)
    {
        __state = MP.IsInMultiplayer && MP.InInterface;
        if (!__state)
            return;

        savedEntries.Clear();
        foreach (DictionaryEntry entry in skillCache)
            savedEntries.Add(entry);
    }

    private static void RestoreSkillCache(bool __state)
    {
        if (!__state)
            return;

        skillCache.Clear();
        foreach (var entry in savedEntries)
            skillCache[entry.Key] = entry.Value;
        savedEntries.Clear();
    }
}
