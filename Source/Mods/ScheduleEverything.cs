using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Schedule Everything! by Mazo</summary>
/// <remarks>
/// <c>GameComponent_MazoSchedule.GameComponentTick</c> reapplies work priorities whenever
/// <c>GenLocalDate.HourOfDay(Find.CurrentMap)</c> changes. The local hour depends on the viewed map's
/// longitude, so with maps at different longitudes each client changes work priorities at a different
/// tick; with no map open (world view) it NREs. The hour is read from the first player home map
/// instead, and the tick is skipped while there is none.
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
