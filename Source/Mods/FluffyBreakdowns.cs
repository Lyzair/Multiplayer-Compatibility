using System.Collections.Generic;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Fluffy Breakdowns (1.6 Update) by TheEyeOfBrows</summary>
    /// <see href="https://github.com/TheEyeOfBrows/FluffyBreakdowns"/>
    /// MapComponent_Durability.GetDurability(CompBreakdownable) adds a missing comp to _durabilities with 1.0 as it
    /// reads. The inspect string (CompInspectStringExtra prefix) reads it every frame a building is selected, so the
    /// viewing peer inserted entries the others only got later from simulation. potentialMaintenanceThings (the
    /// maintenance work giver's thing list) enumerates that dictionary in insertion order, so equal-distance targets
    /// broke ties differently per peer. In the interface both lookups only read; ForMap still creates the component if
    /// a map lacks it (the game constructs it with the map, so that branch does not run in practice).
    [MpCompatFor("theeyeofbrows.fluffybreakdowns")]
    public class FluffyBreakdowns
    {
        private static System.Type componentType;
        private static AccessTools.FieldRef<object, Dictionary<CompBreakdownable, float>> durabilitiesField;

        public FluffyBreakdowns(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("Fluffy_Breakdowns.MapComponent_Durability");
            componentType = type;
            durabilitiesField = AccessTools.FieldRefAccess<Dictionary<CompBreakdownable, float>>(type, "_durabilities");

            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, "GetDurability", new[] { typeof(CompBreakdownable) }),
                prefix: new HarmonyMethod(typeof(FluffyBreakdowns), nameof(ReadOnlyDurability)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod("Fluffy_Breakdowns.MapComponent_Durability:ForMap"),
                prefix: new HarmonyMethod(typeof(FluffyBreakdowns), nameof(ExistingComponentInInterface)));
        }

        private static bool ReadOnlyDurability(object __instance, CompBreakdownable comp, ref float __result)
        {
            if (!MP.InInterface)
                return true;

            __result = durabilitiesField(__instance).TryGetValue(comp, out var value) ? value : 1f;
            return false;
        }

        private static bool ExistingComponentInInterface(Map map, ref object __result)
        {
            if (!MP.InInterface || map == null)
                return true;

            var existing = map.GetComponent(componentType);
            if (existing == null)
                return true;

            __result = existing;
            return false;
        }
    }
}
