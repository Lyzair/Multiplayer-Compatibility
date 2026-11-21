using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Rimesis by Font</summary>
/// <remarks>Fixes two unsynced player inputs that mutate saved state directly</remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3767949538"/>
[MpCompatFor("font.rimesis")]
public class Rimesis
{
    private static Type worldComponentType;
    private static AccessTools.FieldRef<object, IList> recordsField;

    public Rimesis(ModContentPack mod)
    {
        // The mod's own types are resolved from a WorldComponent that only exists once a game is
        // running, so defer until the def/assembly load is complete.
        LongEventHandler.ExecuteWhenFinished(Init);
    }

    private static void Init()
    {
        // RimesisRecord is the mod's per-pawn persistent history object. It is IExposable and is
        // saved Deep inside RimesisWorldComponent.records - it is *not* ILoadReferenceable, so it
        // has no load ID and MP cannot serialise a reference to one without help. The sync worker
        // below identifies a record by its index in that list, which is replicated: the list is
        // read from the same save on every client and is only ever appended to / pruned from inside
        // simulation code.
        var recordType = AccessTools.TypeByName("Rimesis.RimesisRecord");
        worldComponentType = AccessTools.TypeByName("Rimesis.RimesisWorldComponent");

        if (recordType == null || worldComponentType == null)
        {
            Log.Warning("MPCompat :: Rimesis - could not find type Rimesis.RimesisRecord or Rimesis.RimesisWorldComponent, skipping");
            return;
        }

        if (AccessTools.Field(worldComponentType, "records") == null)
        {
            Log.Warning("MPCompat :: Rimesis - could not find field Rimesis.RimesisWorldComponent:records, skipping");
            return;
        }

        recordsField = AccessTools.FieldRefAccess<IList>(worldComponentType, "records");
        MP.RegisterSyncWorker<object>(SyncRimesisRecord, recordType);

        SyncScoutRecruitment();
        SyncProtectionBreak();
        SkipLoadTimeBrightLordQueue();
        KeepQuestNamesOnSettingsChange();
    }

    // RimesisWorldComponent.ExposeData's PostLoadInit queues a LongEventHandler.ExecuteWhenFinished
    // lambda that, when the Bright Lord quest is not issued and an active record is level 3+, calls
    // QueueBrightLordQuest - which pulls nextBrightLordQuestAttemptTick down to now and tries
    // BrightLordSpiritUtility.TryIssueQuest (QuestScriptDef.CanRun, quest generation, ids) at once.
    // A join loads the game on the client only, so the client tried (and could issue the quest)
    // while the host waited for its saved attempt tick (sync-lint load-counter). The pending flag
    // and attempt tick are saved, and every path that reaches level 3 queues the quest in
    // simulation, so in MP the load-time call is dropped and the world tick makes the attempt on
    // every peer.
    private static void SkipLoadTimeBrightLordQueue()
    {
        var queue = AccessTools.DeclaredMethod(worldComponentType, "QueueBrightLordQuest");
        var lambda = queue == null ? null : worldComponentType.GetMethods(AccessTools.allDeclared)
            .Concat(worldComponentType.GetNestedTypes(AccessTools.all).SelectMany(t => t.GetMethods(AccessTools.allDeclared)))
            .FirstOrDefault(m => m.Name.Contains("<ExposeData>") && m.GetMethodBody() != null &&
                                 PatchProcessor.ReadMethodBody(m).Any(op => op.Value is MethodInfo called && called == queue));
        if (lambda == null)
        {
            Log.Warning("MPCompat :: Rimesis - could not find the ExposeData load lambda calling RimesisWorldComponent:QueueBrightLordQuest, the load-time quest attempt stays");
            return;
        }

        queueBrightLordQuest = MethodInvoker.GetHandler(queue);
        MpCompat.harmony.Patch(lambda, transpiler: new HarmonyMethod(typeof(Rimesis), nameof(ReplaceLoadTimeQueue)));
    }

    private static IEnumerable<CodeInstruction> ReplaceLoadTimeQueue(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        => instr.ReplaceMethod(AccessTools.DeclaredMethod(worldComponentType, "QueueBrightLordQuest"),
            AccessTools.DeclaredMethod(typeof(Rimesis), nameof(QueueBrightLordQuestOutsideMp)),
            baseMethod, expectedReplacements: 1);

    private static FastInvokeHandler queueBrightLordQuest;

    private static void QueueBrightLordQuestOutsideMp(object component)
    {
        if (!MP.IsInMultiplayer)
            queueBrightLordQuest(component);
    }

    private static void SyncScoutRecruitment()
    {
        // The "hire a scout" button in the Chronicle main tab (MainTabWindow_RimesisChronicle) calls
        // RimesisScoutUtility:TryRecruit straight out of the window's Listing_Standard, with nothing
        // in between. TryRecruit deducts silver from the colony's stockpile, bumps
        // record.scoutSearchCount, rolls Rand.RangeInclusive for the operation's result tick and
        // appends a RimesisScoutOperation to the saved RimesisWorldComponent.scoutOperations - so a
        // click both spends shared resources and advances the world RNG on one client only.
        var method = AccessTools.Method("Rimesis.RimesisScoutUtility:TryRecruit");
        if (method == null)
        {
            Log.Warning("MPCompat :: Rimesis - could not find method Rimesis.RimesisScoutUtility:TryRecruit, skipping");
            return;
        }

        // SyncContext.CurrentMap is required rather than optional here. TryRecruit reads
        // Find.CurrentMap itself, twice: once to find the silver to spend and to compute the raid
        // threat points, and once more to stamp operation.paymentMapId. Registering it without the
        // context would route the command globally and leave Find.CurrentMap resolving to whatever
        // map each client happens to be looking at, which trades the unsynced click for a quieter
        // desync. With the context set, the command carries the clicking player's map and executes
        // in that map's queue, so Find.CurrentMap is the same map everywhere.
        //
        // TryRecruit returns bool, but the call site discards it, so nothing depends on the local
        // call returning a default value before the command comes back.
        MP.RegisterSyncMethod(method).SetContext(SyncContext.CurrentMap);
    }

    private static void SyncProtectionBreak()
    {
        // The "protection break" gizmo on HediffComp_BrightLordSpirit opens a targeter through
        // BrightLordSpiritUtility:BeginProtectionBreakTargeting, and the Action<LocalTargetInfo>
        // callback applies the effect directly - no job, no designator. TryBreakProtection adds the
        // Rimesis_DarkProtectionBroken hediff to the target and writes the caster's
        // nextProtectionBreakTick cooldown, which is a Scribe_Values field on the hediff comp.
        //
        // MP does patch this Targeter.BeginTargeting overload, but only to suppress the targeter
        // while another client's command is being replayed - it does not sync the callback, so the
        // hediff and the cooldown land on the clicking client alone.
        //
        // The method is private, so it has to come through AccessTools rather than a type/name
        // lookup. Both parameters are Pawns, which MP serialises natively and which also give the
        // command its map context, so no extra SetContext is needed. TryBreakProtection re-runs
        // CanBreakProtection at the top, so a target that stopped being valid between the click and
        // the command executing just produces a rejected-input message instead of diverging.
        var method = AccessTools.Method("Rimesis.BrightLordSpiritUtility:TryBreakProtection");
        if (method == null)
        {
            Log.Warning("MPCompat :: Rimesis - could not find method Rimesis.BrightLordSpiritUtility:TryBreakProtection, skipping");
            return;
        }

        MP.RegisterSyncMethod(method);
    }

    // The sibling "submit" gizmo on the same hediff comp, and the "remove Bright Lord spirit"
    // float menu option on a corpse, are deliberately left alone: both end in
    // Pawn_JobTracker.TryTakeOrderedJob, which MP syncs already, and the randomness that decides
    // the outcome (BrightLordSpiritUtility:ResolveSubmission) runs inside the resulting job driver
    // on Rand, so it is replicated.
    //
    // Also knowingly not addressed here: RimesisCombatAiRuntime keeps three static
    // Dictionary<int, int> throttles that gate the JobGiver_AIFightEnemy overrides in
    // RimesisCombatPositioningUtility, and they are cleared from the RimesisWorldComponent
    // constructor rather than saved. A client joining an in-progress game therefore starts with
    // empty throttles while the host's are populated, so for up to one throttle interval a Rimesis
    // sniper or commander can be given a repositioning job on one side and not the other. Making it
    // deterministic means replacing the throttle with a stateless one, and doing that through a
    // single prefix on the shared CanCheck helper would collapse the three independent throttles
    // onto one phase per pawn - a behaviour change to the mod's combat AI rather than a sync fix.
    // Left for the mod side to persist or derive from replicated state.

    private static IList Records
    {
        get
        {
            var comp = Find.World?.GetComponent(worldComponentType);
            return comp == null ? null : recordsField(comp);
        }
    }

    private static void SyncRimesisRecord(SyncWorker sync, ref object record)
    {
        var records = Records;

        if (sync.isWriting)
        {
            sync.Write(records?.IndexOf(record) ?? -1);
        }
        else
        {
            var index = sync.Read<int>();
            record = records != null && index >= 0 && index < records.Count ? records[index] : null;
        }
    }

    // The settings window's WriteSettings calls RimesisTerminology.Apply, which (besides relabelling the defs, a
    // per-peer cosmetic) renames every existing Bright Lord quest in the saved QuestManager on the peer that changed
    // the setting - Quest.name is saved state, so the save then differs per peer. The other peers' quests are not
    // renamed. In Multiplayer the saved names are left as they are.
    private static void KeepQuestNamesOnSettingsChange()
    {
        var apply = AccessTools.DeclaredMethod("Rimesis.RimesisTerminology:Apply", Type.EmptyTypes);
        if (apply == null)
        {
            Log.Warning("MPCompat :: Rimesis - could not find RimesisTerminology:Apply, a terminology setting change renames saved quests on one peer");
            return;
        }

        MpCompat.harmony.Patch(apply,
            prefix: new HarmonyMethod(typeof(Rimesis), nameof(PreApplyTerminology)),
            finalizer: new HarmonyMethod(typeof(Rimesis), nameof(PostApplyTerminology)));
    }

    private static void PreApplyTerminology(out List<(Quest quest, string name)> __state)
    {
        __state = null;
        if (!MP.IsInMultiplayer || Current.Game?.questManager == null)
            return;

        __state = Current.Game.questManager.QuestsListForReading
            .Where(q => q?.root?.defName == "Rimesis_BrightLordSpiritQuest")
            .Select(q => (q, q.name))
            .ToList();
    }

    private static void PostApplyTerminology(List<(Quest quest, string name)> __state)
    {
        if (__state == null)
            return;

        foreach (var (quest, name) in __state)
            quest.name = name;
    }
}
