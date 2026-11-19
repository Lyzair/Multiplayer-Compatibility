using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Schedule Everything! by Mazo</summary>
/// <remarks>
/// <c>GameComponent_MazoSchedule.GameComponentTick</c> reapplies work priorities whenever
/// <c>GenLocalDate.HourOfDay(Find.CurrentMap)</c> changes. The local hour depends on the viewed map's
/// longitude, so with maps at different longitudes each client changes work priorities at a different
/// tick; with no map open (world view) it NREs. The hour is read from the first player home map
/// instead, and the tick is skipped while there is none.
/// The component saves neither <c>originalPriorities</c> (the pre-schedule priority per pawn and work
/// type) nor <c>lastHour</c>: a joining client (and any reload) starts with them empty while the host
/// keeps them in memory, so at the next assignment change the host restores the true priority and the
/// client keeps the scheduled one. A postfix on <c>GameComponent.ExposeData</c> (the mod does not
/// override it) saves and loads both for this component.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3486341728"/>
[MpCompatFor("mazo.schedules")]
public class ScheduleEverything
{
    public ScheduleEverything(ModContentPack mod) => LongEventHandler.ExecuteWhenFinished(LatePatch);

    private static void LatePatch()
    {
        var method = AccessTools.DeclaredMethod("MazoScheduleMod.GameComponent_MazoSchedule:GameComponentTick");
        if (method == null)
        {
            Log.Warning("MPCompat :: ScheduleEverything - could not find GameComponent_MazoSchedule:GameComponentTick, work priority changes will desync");
            return;
        }

        MpCompat.harmony.Patch(method,
            prefix: new HarmonyMethod(typeof(ScheduleEverything), nameof(PreTick)),
            transpiler: new HarmonyMethod(typeof(ScheduleEverything), nameof(ReplaceCurrentMap)));

        PatchExposeData();
    }

    private static Type scheduleComponentType;
    private static AccessTools.FieldRef<object, Dictionary<(Pawn, WorkTypeDef), int>> originalPrioritiesField;
    private static AccessTools.FieldRef<object, int> lastHourField;
    private static List<Pawn> tmpPawns;
    private static List<WorkTypeDef> tmpWorkTypes;
    private static List<int> tmpPriorities;

    private static void PatchExposeData()
    {
        scheduleComponentType = AccessTools.TypeByName("MazoScheduleMod.GameComponent_MazoSchedule");
        if (scheduleComponentType == null ||
            AccessTools.DeclaredField(scheduleComponentType, "originalPriorities")?.FieldType != typeof(Dictionary<(Pawn, WorkTypeDef), int>) ||
            AccessTools.DeclaredField(scheduleComponentType, "lastHour")?.FieldType != typeof(int))
        {
            Log.Warning("MPCompat :: ScheduleEverything - GameComponent_MazoSchedule originalPriorities/lastHour not found, they stay unsaved (a joining client diverges at the next assignment change)");
            return;
        }

        if (AccessTools.DeclaredMethod(scheduleComponentType, nameof(GameComponent.ExposeData)) != null)
        {
            Log.Warning("MPCompat :: ScheduleEverything - GameComponent_MazoSchedule now overrides ExposeData, the save patch is skipped");
            return;
        }

        originalPrioritiesField = AccessTools.FieldRefAccess<Dictionary<(Pawn, WorkTypeDef), int>>(scheduleComponentType, "originalPriorities");
        lastHourField = AccessTools.FieldRefAccess<int>(scheduleComponentType, "lastHour");

        MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(GameComponent), nameof(GameComponent.ExposeData)),
            postfix: new HarmonyMethod(typeof(ScheduleEverything), nameof(PostGameComponentExposeData)));
    }

    private static void PostGameComponentExposeData(GameComponent __instance)
    {
        if (__instance == null || __instance.GetType() != scheduleComponentType)
            return;

        var dict = originalPrioritiesField(__instance);

        if (Scribe.mode == LoadSaveMode.Saving)
        {
            tmpPawns = new List<Pawn>(dict.Count);
            tmpWorkTypes = new List<WorkTypeDef>(dict.Count);
            tmpPriorities = new List<int>(dict.Count);
            foreach (var kv in dict)
            {
                var (pawn, workType) = kv.Key;
                // A pawn that is gone (destroyed, discarded) cannot be saved as a reference.
                if (pawn == null || pawn.Discarded || workType == null)
                    continue;
                tmpPawns.Add(pawn);
                tmpWorkTypes.Add(workType);
                tmpPriorities.Add(kv.Value);
            }
        }

        Scribe_Values.Look(ref lastHourField(__instance), "lastHour", -1);
        Scribe_Collections.Look(ref tmpPawns, "originalPrioritiesPawns", LookMode.Reference);
        Scribe_Collections.Look(ref tmpWorkTypes, "originalPrioritiesWorkTypes", LookMode.Def);
        Scribe_Collections.Look(ref tmpPriorities, "originalPrioritiesValues", LookMode.Value);

        if (Scribe.mode == LoadSaveMode.PostLoadInit)
        {
            dict.Clear();
            if (tmpPawns != null && tmpWorkTypes != null && tmpPriorities != null &&
                tmpPawns.Count == tmpWorkTypes.Count && tmpPawns.Count == tmpPriorities.Count)
            {
                for (var i = 0; i < tmpPawns.Count; i++)
                {
                    if (tmpPawns[i] != null && tmpWorkTypes[i] != null)
                        dict[(tmpPawns[i], tmpWorkTypes[i])] = tmpPriorities[i];
                }
            }
        }

        if (Scribe.mode is LoadSaveMode.Saving or LoadSaveMode.PostLoadInit)
        {
            tmpPawns = null;
            tmpWorkTypes = null;
            tmpPriorities = null;
        }
    }

    private static bool PreTick() => Find.AnyPlayerHomeMap != null;

    private static IEnumerable<CodeInstruction> ReplaceCurrentMap(IEnumerable<CodeInstruction> instr, MethodBase original)
    {
        var currentMap = AccessTools.DeclaredPropertyGetter(typeof(Find), nameof(Find.CurrentMap));
        var anyPlayerHomeMap = AccessTools.DeclaredPropertyGetter(typeof(Find), nameof(Find.AnyPlayerHomeMap));
        var replaced = 0;

        foreach (var ci in instr)
        {
            if (ci.Calls(currentMap))
            {
                ci.operand = anyPlayerHomeMap;
                replaced++;
            }

            yield return ci;
        }

        if (replaced != 1)
            Log.Warning($"MPCompat :: ScheduleEverything - expected 1 Find.CurrentMap call in {original.FullDescription()}, replaced {replaced}");
    }
}
