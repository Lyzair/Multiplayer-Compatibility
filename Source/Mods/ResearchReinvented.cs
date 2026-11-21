using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Research Reinvented by PeteTimesSix</summary>
/// <see href="https://github.com/PeteTimesSix/ResearchReinvented"/>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2868392160"/>
/// <remarks>
/// ResearchOpportunityManager.CheckForRegeneration regenerates the opportunities when the research project changed
/// (PrototypeKeeper.CancelPrototypes destroys prototype blueprints/frames, GenerateOpportunities draws opportunity
/// ids and sets the saved current project). Besides GameComponentTick it runs from every read of
/// CurrentProjectOpportunities/CurrentProjectOpportunityCategories - also from GameComponentUpdate (opportunity
/// popups, every unpaused frame) and the research tab, i.e. on one peer between ticks. In multifaction games the
/// interface sees the local colony's project while the world tick sees the spectator's, so a peer regenerated (and
/// cancelled blueprints) for its own colony every frame. Skipped in the interface; the simulation catches up on the
/// next tick (sync-lint 2026-11-18, ISSUES #201).
/// </remarks>
[MpCompatFor("PeteTimesSix.ResearchReinvented")]
public class ResearchReinvented
{
	public ResearchReinvented(ModContentPack mod)
    {
        var method = AccessTools.PropertyGetter("PeteTimesSix.ResearchReinvented.Managers.ResearchOpportunityManager:CurrentProjectOpportunities");

        MpCompat.harmony.Patch(method, transpiler: new HarmonyMethod(AddSorting));

        var regeneration = AccessTools.DeclaredMethod("PeteTimesSix.ResearchReinvented.Managers.ResearchOpportunityManager:CheckForRegeneration");
        if (regeneration == null)
            Log.Warning("MPCompat :: Research Reinvented - could not find ResearchOpportunityManager:CheckForRegeneration, the interface keeps regenerating opportunities");
        else
            MpCompat.harmony.Patch(regeneration, prefix: new HarmonyMethod(typeof(ResearchReinvented), nameof(NoRegenerationInInterface)));

        // The surgery-chance preview (SurgeryOutcomeComp_MedicineQuality.XGetter, drawn by operation lists / health
        // tabs on one peer) runs RR's XGetter prefix, which calls TendUtility_Patches.DoForObserver: the first
        // available medicine opportunity gets ResearchChunkPerformed (saved currentProgress, research XP, motes) on
        // the viewing peer only. The real surgery/tend calls run in the simulation; the interface preview must not
        // award research (sync-lint ui-state DoForObserver, 27 witnesses, ISSUES #568).
        var doForObserver = AccessTools.DeclaredMethod("PeteTimesSix.ResearchReinvented.HarmonyPatches.Medicine.TendUtility_Patches:DoForObserver");
        if (doForObserver == null)
            Log.Warning("MPCompat :: Research Reinvented - could not find TendUtility_Patches:DoForObserver, the surgery chance preview awards research on one peer");
        else
            MpCompat.harmony.Patch(doForObserver, prefix: new HarmonyMethod(typeof(ResearchReinvented), nameof(NoGenerationInInterface)));

        // GenerateOpportunities is also reached from the interface without a project change: the book description
        // (Book.DescriptionDetailed -> ReadingOutcomeDoerGainResearch.GetBenefitsString, RR prefix) asks
        // GetOpportunitiesFilterForProjects for every project the book teaches, and that generates each project not in
        // _projectsGenerated - finished projects included (PostFinishProject drops them from the set). Showing a
        // book description (info card, book panels) on one peer so drew research opportunity ids (saved RR_UniqueIDsManager counter; CurrentProjectOpportunities
        // is sorted by those ids, see AddSorting) and set the saved _currentProject to the book's project, and on that peer's
        // next tick CheckForRegeneration saw a project change and ran PrototypeKeeper.CancelPrototypes - destroying
        // prototype blueprints, frames and unfinished things and deleting bills on one peer only (sync-lint proof
        // ui-state, ISSUES #457). The same call is reachable from the research tab, the architect menu
        // (DesignationCategoryDef.Visible postfix) and the opportunity popups through GetCurrentTotal. Skipped in the
        // interface in MP: the caller reads what the simulation generated (a book's not-yet-generated project shows
        // as without opportunity until a pawn reads it, which generates it in the tick).
        var generate = AccessTools.DeclaredMethod("PeteTimesSix.ResearchReinvented.Managers.ResearchOpportunityManager:GenerateOpportunities");
        if (generate == null)
            Log.Warning("MPCompat :: Research Reinvented - could not find ResearchOpportunityManager:GenerateOpportunities, the interface keeps generating opportunities");
        else
        {
            // Project-keyed caches (each analysis work giver's MatchingOpportunities, PrototypeUtilities.
            // PrototypeOpportunities, the Buildable/Recipe/ThingDef prototype maps) are rebuilt only when the research
            // project differs from the one they were built for. With the interface not regenerating, a float menu,
            // the architect menu or a bill list drawn between a project change and the next tick (typically while
            // paused) built them for the new project from the old project's opportunity list - on that peer only - and
            // they stayed stale there until the next project change: research / analysis job choice, prototype bills
            // (Bill.PawnAllowedToStartAnew) and prototype construction completion then differed between peers (ISSUES
            // #471). Every peer drops them whenever the simulation (re)generates opportunities, and on game
            // load (StartupChecks) - the prototype maps are statics that RR itself never clears, so a joining client
            // could keep maps of an earlier game for the same project.
            foreach (var name in new[] { "BuildableDefExtensions", "RecipeDefExtensions", "ThingDefExtensions" })
            {
                var field = AccessTools.DeclaredField($"PeteTimesSix.ResearchReinvented.Extensions.{name}:cacheBuiltForProject");
                if (field == null)
                    Log.Warning($"MPCompat :: Research Reinvented - could not find {name}.cacheBuiltForProject, its prototype map can stay stale on one peer after a project change");
                else
                    prototypeMapProjectFields.Add(field);
            }
            clearCachesForGeneration = AccessTools.DeclaredMethod("PeteTimesSix.ResearchReinvented.Utilities.CacheClearer:ClearCaches");
            if (clearCachesForGeneration == null)
                Log.Warning("MPCompat :: Research Reinvented - could not find CacheClearer:ClearCaches, work-giver opportunity caches can stay stale on one peer after a project change");
            MpCompat.harmony.Patch(generate,
                prefix: new HarmonyMethod(typeof(ResearchReinvented), nameof(NoGenerationInInterface)),
                postfix: new HarmonyMethod(typeof(ResearchReinvented), nameof(DropProjectCachesAfterGeneration)));
            var startupChecks = AccessTools.DeclaredMethod("PeteTimesSix.ResearchReinvented.Managers.ResearchOpportunityManager:StartupChecks");
            if (startupChecks == null)
                Log.Warning("MPCompat :: Research Reinvented - could not find ResearchOpportunityManager:StartupChecks, prototype maps are not dropped on load");
            else
                MpCompat.harmony.Patch(startupChecks, postfix: new HarmonyMethod(typeof(ResearchReinvented), nameof(DropProjectCachesAfterGeneration)));
        }

        // The research tab calls ResearchOpportunityManager.DelayedRegeneration when a shown category has no totals
        // store (for a moment after every project change, since the interface does not regenerate - see above). It
        // sets regenerateWhenPossible, and the next GameComponentTick force-regenerates the opportunities (opportunity
        // ids, progress, prototype cancels) - on the peer whose tab was open only (sync-lint proof ui-state). In MP
        // the interface sends the request as a synced call instead, at most once per tick, so every peer
        // force-regenerates at the same tick.
        var delayedRegeneration = AccessTools.DeclaredMethod("PeteTimesSix.ResearchReinvented.Managers.ResearchOpportunityManager:DelayedRegeneration");
        var instance = AccessTools.DeclaredPropertyGetter("PeteTimesSix.ResearchReinvented.Managers.ResearchOpportunityManager:Instance");
        if (delayedRegeneration == null || instance == null)
            Log.Warning("MPCompat :: Research Reinvented - could not find ResearchOpportunityManager:DelayedRegeneration, the research tab requests a regeneration on its own peer only");
        else
        {
            delayedRegenerationMethod = delayedRegeneration;
            instanceGetter = instance;
            MP.RegisterSyncMethod(typeof(ResearchReinvented), nameof(SyncedDelayedRegeneration));
            MpCompat.harmony.Patch(delayedRegeneration, prefix: new HarmonyMethod(typeof(ResearchReinvented), nameof(PreDelayedRegeneration)));
        }

        // The research tab shows a red "settings changed - fix up" button whenever the save's
        // ResearchOpportunityManager.changeTicker differs from the local mod settings' changeTicker - on every new game
        // (-1 vs the settings' value) and after any in-game settings change (WriteSettings also opens the dialog
        // itself). Confirming the dialog (ResearchReinventedMod.FixupDialog lambda) runs ResetAllProgress - every
        // generated opportunity and its progress, the category totals and the generated-project set wiped -, clears
        // the work-giver caches, requests a regeneration and stores the ticker, all on the clicking peer only (sync-lint
        // proof ui-state, ISSUES #459). In MP the confirmation is sent as one synced call carrying the clicker's
        // ticker; the other peers' own button state stays per player.
        var modType = AccessTools.TypeByName("PeteTimesSix.ResearchReinvented.ResearchReinventedMod");
        var settingsGetter = AccessTools.DeclaredPropertyGetter(modType, "Settings");
        var resetAllProgress = AccessTools.DeclaredMethod("PeteTimesSix.ResearchReinvented.Managers.ResearchOpportunityManager:ResetAllProgress");
        var clearCaches = AccessTools.DeclaredMethod("PeteTimesSix.ResearchReinvented.Utilities.CacheClearer:ClearCaches");
        var changeTicker = AccessTools.DeclaredField("PeteTimesSix.ResearchReinvented.Managers.ResearchOpportunityManager:changeTicker");
        var settingsTicker = AccessTools.DeclaredField("PeteTimesSix.ResearchReinvented.ResearchReinvented_Settings:changeTicker");
        MethodInfo fixupLambda = null;
        try
        {
            if (modType != null)
                fixupLambda = MpMethodUtil.GetLambda(modType, "FixupDialog");
        }
        catch (System.Exception e)
        {
            Log.Warning($"MPCompat :: Research Reinvented - FixupDialog confirm lambda not found: {e.Message}");
        }

        if (fixupLambda == null || settingsGetter == null || resetAllProgress == null || clearCaches == null || changeTicker == null ||
            settingsTicker == null || delayedRegeneration == null || instance == null)
            Log.Warning("MPCompat :: Research Reinvented - settings fixup members not found, confirming the fixup dialog resets research opportunities on the clicking peer only");
        else
        {
            settingsGetterMethod = settingsGetter;
            resetAllProgressMethod = resetAllProgress;
            clearCachesMethod = clearCaches;
            managerChangeTickerField = changeTicker;
            settingsChangeTickerField = settingsTicker;
            MP.RegisterSyncMethod(typeof(ResearchReinvented), nameof(SyncedSettingsFixup));
            MpCompat.harmony.Patch(fixupLambda, prefix: new HarmonyMethod(typeof(ResearchReinvented), nameof(PreSettingsFixup)));
        }
    }

    private static MethodInfo settingsGetterMethod;
    private static MethodInfo resetAllProgressMethod;
    private static MethodInfo clearCachesMethod;
    private static FieldInfo managerChangeTickerField;
    private static FieldInfo settingsChangeTickerField;

    private static bool PreSettingsFixup()
    {
        if (!MP.IsInMultiplayer || !MP.InInterface)
            return true;

        var settings = settingsGetterMethod.Invoke(null, null);
        SyncedSettingsFixup(settings == null ? -1 : (int)settingsChangeTickerField.GetValue(settings));
        return false;
    }

    // Body of ResearchReinventedMod.FixupDialog's confirm lambda, with the clicker's settings ticker
    private static void SyncedSettingsFixup(int ticker)
    {
        var manager = instanceGetter.Invoke(null, null);
        if (manager == null)
            return;
        resetAllProgressMethod.Invoke(manager, null);
        clearCachesMethod.Invoke(null, null);
        delayedRegenerationMethod.Invoke(manager, null);
        managerChangeTickerField.SetValue(manager, ticker);
    }

    private static MethodInfo delayedRegenerationMethod;
    private static MethodInfo instanceGetter;
    private static int lastRegenerationRequestTick = -1;

    private static bool PreDelayedRegeneration()
    {
        if (!MP.IsInMultiplayer || !MP.InInterface)
            return true;

        var tick = Find.TickManager.TicksGame;
        if (lastRegenerationRequestTick != tick)
        {
            lastRegenerationRequestTick = tick;
            SyncedDelayedRegeneration();
        }
        return false;
    }

    private static void SyncedDelayedRegeneration()
    {
        var manager = instanceGetter.Invoke(null, null);
        if (manager != null)
            delayedRegenerationMethod.Invoke(manager, null);
    }

    static IEnumerable<CodeInstruction> AddSorting(IEnumerable<CodeInstruction> insts)
    {
        var target = AccessTools.Method(typeof(Enumerable), nameof(Enumerable.ToList));
        var replace = AccessTools.Method(typeof(ResearchReinvented), nameof(SortByUniqueLoadID));

        foreach(var inst in insts)
        {
            if (inst.operand is MethodInfo method && method == target)
            {
                inst.operand = replace;
            }
            yield return inst;
        }
    }

    private static List<ILoadReferenceable> SortByUniqueLoadID(IEnumerable<ILoadReferenceable> list) => list.OrderBy(a => a.GetUniqueLoadID()).ToList();

    private static bool NoGenerationInInterface() => !MP.IsInMultiplayer || !MP.InInterface;

    private static readonly List<FieldInfo> prototypeMapProjectFields = new();
    private static MethodInfo clearCachesForGeneration;

    private static void DropProjectCachesAfterGeneration(bool __runOriginal)
    {
        if (!__runOriginal || !MP.IsInMultiplayer)
            return;

        clearCachesForGeneration?.Invoke(null, null);
        foreach (var field in prototypeMapProjectFields)
            field.SetValue(null, null);
    }

    private static bool NoRegenerationInInterface(ref bool __result)
    {
        if (!MP.IsInMultiplayer || !MP.InInterface)
            return true;

        __result = false;
        return false;
    }
}
