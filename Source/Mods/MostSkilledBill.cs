using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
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
/// <para>The bill flags themselves (BillExtensions: mostSkilledOnly / includeAway / ignoreDowned in a
/// ConditionalWeakTable, saved in Bill.ExposeData, read by the PawnAllowedToStartAnew prefix) were written from the
/// bill config dialog on the clicking peer only: the "Most skilled" float menu option (Patch_WindowStack_Add lambda,
/// which also clears pawnRestriction/slavesOnly/mechsOnly/nonMechsOnly), the two checkboxes drawn in place of the
/// skill range (Patch_Widgets_IntRange_Oculter), and the Set*Restriction postfixes that clear the flag when another
/// worker option is picked (Multiplayer syncs those options as field changes, so the postfix ran on the clicking peer
/// alone). The lambda is a sync delegate, the checkbox setters and the clearing postfixes send a synced setter in the
/// interface. The Better Workbench Management paste postfix (Patch_BWM_Clipboard.Postfix_DoPasteInto) applied the
/// flags remembered by each peer's own DoCopy; MP-Compat syncs that paste with the issuer's copied bill, so the flags
/// are taken from that bill, and not at all on the issuer's cancelled interface call.</para>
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

        PatchBillFlags();
    }

    private const int FlagMostSkilled = 0, FlagIncludeAway = 1, FlagIgnoreDowned = 2;
    private static MethodInfo setMostSkilledOnly, setIncludeAway, setIgnoreIfDowned, isMostSkilledOnly, includeAway, ignoreIfDowned;

    private static void PatchBillFlags()
    {
        var ext = AccessTools.TypeByName("MostSkilledBill.BillExtensions");
        setMostSkilledOnly = ext == null ? null : AccessTools.DeclaredMethod(ext, "SetMostSkilledOnly");
        setIncludeAway = ext == null ? null : AccessTools.DeclaredMethod(ext, "SetIncludeAway");
        setIgnoreIfDowned = ext == null ? null : AccessTools.DeclaredMethod(ext, "SetIgnoreIfDowned");
        isMostSkilledOnly = ext == null ? null : AccessTools.DeclaredMethod(ext, "IsMostSkilledOnly");
        includeAway = ext == null ? null : AccessTools.DeclaredMethod(ext, "IncludeAway");
        ignoreIfDowned = ext == null ? null : AccessTools.DeclaredMethod(ext, "IgnoreIfDowned");
        if (new[] { setMostSkilledOnly, setIncludeAway, setIgnoreIfDowned, isMostSkilledOnly, includeAway, ignoreIfDowned }.Any(m => m == null))
        {
            Log.Warning("MPCompat :: Most Skilled Bill Restriction - could not find the BillExtensions flag accessors, the bill flags stay unsynced");
            return;
        }

        MP.RegisterSyncMethod(typeof(MostSkilledBill), nameof(SyncedSetFlag)).CancelIfAnyArgNull();

        // "Most skilled" float menu option: one lambda capturing the dialog's bill.
        MpCompat.RegisterLambdaDelegate("MostSkilledBill.Patch_WindowStack_Add", "Prefix", 0);

        // Include away / ignore downed checkboxes.
        var checkboxPrefix = AccessTools.DeclaredMethod("MostSkilledBill.Patch_Widgets_IntRange_Oculter:Prefix");
        if (checkboxPrefix == null)
            Log.Warning("MPCompat :: Most Skilled Bill Restriction - could not find Patch_Widgets_IntRange_Oculter.Prefix, the include away / ignore downed checkboxes stay unsynced");
        else
            MpCompat.harmony.Patch(checkboxPrefix, transpiler: new HarmonyMethod(typeof(MostSkilledBill), nameof(ReplaceCheckboxSetters)));

        // Set*Restriction postfixes clearing the flag.
        foreach (var name in new[] { "Patch_SetPawnRestriction", "Patch_SetAnyPawnRestriction", "Patch_SetAnySlaveRestriction", "Patch_SetAnyMechRestriction", "Patch_SetAnyNonMechRestriction" })
        {
            var method = AccessTools.DeclaredMethod($"MostSkilledBill.{name}:Postfix");
            if (method == null)
                Log.Warning($"MPCompat :: Most Skilled Bill Restriction - could not find {name}.Postfix, choosing another worker there clears the flag on the clicking peer only");
            else
                MpCompat.harmony.Patch(method, prefix: new HarmonyMethod(typeof(MostSkilledBill), nameof(PreClearMostSkilled)));
        }

        // Better Workbench Management paste.
        var pastePostfix = AccessTools.DeclaredMethod("MostSkilledBill.Patch_BWM_Clipboard:Postfix_DoPasteInto");
        if (pastePostfix != null)
            MpCompat.harmony.Patch(pastePostfix, prefix: new HarmonyMethod(typeof(MostSkilledBill), nameof(PrePasteFlags)));
    }

    private static bool GetFlag(MethodInfo getter, Bill bill) => (bool)getter.Invoke(null, new object[] { bill });

    private static void SyncedSetFlag(Bill bill, int flag, bool value)
    {
        var setter = flag switch
        {
            FlagMostSkilled => setMostSkilledOnly,
            FlagIncludeAway => setIncludeAway,
            FlagIgnoreDowned => setIgnoreIfDowned,
            _ => null,
        };
        setter?.Invoke(null, new object[] { bill, value });
    }

    private static IEnumerable<CodeInstruction> ReplaceCheckboxSetters(IEnumerable<CodeInstruction> instr, MethodBase original)
    {
        var awayReplacement = AccessTools.DeclaredMethod(typeof(MostSkilledBill), nameof(SetIncludeAwayFromUi));
        var downedReplacement = AccessTools.DeclaredMethod(typeof(MostSkilledBill), nameof(SetIgnoreDownedFromUi));
        int replaced = 0;

        foreach (var ci in instr)
        {
            if (ci.Calls(setIncludeAway))
            {
                ci.operand = awayReplacement;
                replaced++;
            }
            else if (ci.Calls(setIgnoreIfDowned))
            {
                ci.operand = downedReplacement;
                replaced++;
            }

            yield return ci;
        }

        if (replaced != 2)
            Log.Warning($"MPCompat :: Most Skilled Bill Restriction - expected 2 checkbox setters in {original.FullDescription()}, replaced {replaced}");
    }

    private static void SetIncludeAwayFromUi(Bill bill, bool value)
    {
        if (MP.IsInMultiplayer)
            SyncedSetFlag(bill, FlagIncludeAway, value);
        else
            setIncludeAway.Invoke(null, new object[] { bill, value });
    }

    private static void SetIgnoreDownedFromUi(Bill bill, bool value)
    {
        if (MP.IsInMultiplayer)
            SyncedSetFlag(bill, FlagIgnoreDowned, value);
        else
            setIgnoreIfDowned.Invoke(null, new object[] { bill, value });
    }

    // __0: the patched postfix's own (static) Bill __instance parameter.
    private static bool PreClearMostSkilled(Bill __0)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface)
            return true;

        if (__0 != null && GetFlag(isMostSkilledOnly, __0))
            SyncedSetFlag(__0, FlagMostSkilled, false);
        return false;
    }

    private static AccessTools.FieldRef<object, List<Bill_Production>> bwmCopiedBills;
    private static object bwmPasteHandler;

    private static bool PrePasteFlags(Bill_Production targetBill)
    {
        if (!MP.IsInMultiplayer)
            return true;
        // The issuer's interface call is cancelled and re-sent by MP-Compat's ImprovedWorkbenches; nothing to apply.
        if (!MP.IsExecutingSyncCommand || targetBill == null)
            return false;

        if (bwmCopiedBills == null)
        {
            var mainType = AccessTools.TypeByName("ImprovedWorkbenches.Main");
            var main = mainType == null ? null : AccessTools.PropertyGetter(mainType, "Instance")?.Invoke(null, null);
            bwmPasteHandler = main == null ? null : AccessTools.Field(mainType, "BillCopyPasteHandler")?.GetValue(main);
            if (bwmPasteHandler == null)
                return false;
            bwmCopiedBills = AccessTools.FieldRefAccess<List<Bill_Production>>(bwmPasteHandler.GetType(), "_copiedBills");
        }

        var source = bwmCopiedBills(bwmPasteHandler)?.FirstOrDefault();
        if (source == null)
            return false;
        setMostSkilledOnly.Invoke(null, new object[] { targetBill, GetFlag(isMostSkilledOnly, source) });
        setIncludeAway.Invoke(null, new object[] { targetBill, GetFlag(includeAway, source) });
        setIgnoreIfDowned.Invoke(null, new object[] { targetBill, GetFlag(ignoreIfDowned, source) });
        return false;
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
