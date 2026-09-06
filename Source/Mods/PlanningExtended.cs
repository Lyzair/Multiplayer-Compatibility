using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Planning Extended (Scherub.PlanningExtended)
    //
    // Source/Settings/SettingsGuiUtilities.cs's DisplayRightPane (the mod's settings window,
    // reachable mid-game via Escape > Options > Mod Settings) has 3 buttons directly calling
    // static, parameterless methods that mutate the current map's plans/designations:
    // PlanningExtended.Updates.PlanUpdateManager.ApplyUpdates(),
    // PlanningExtended.Plans.Converters.VanillaPlanConverter.Convert(), and
    // PlanningExtended.Plans.Converters.MorePlanningConverter.Convert(). Each resolves
    // `Map map = Find.CurrentMap;` itself and then deletes/creates Plan/Designation objects on
    // it directly - no MP.RegisterSyncMethod anywhere in the mod, so clicking one of these
    // buttons only mutates the clicking client's own local map.
    //
    // All 3 are static with no parameters, so they're registered directly - no lambda/display
    // class resolution needed.
    [MpCompatFor("Scherub.PlanningExtended")]
    public class PlanningExtended
    {
        public PlanningExtended(ModContentPack mod)
        {
            MP.RegisterSyncMethod(AccessTools.Method("PlanningExtended.Updates.PlanUpdateManager:ApplyUpdates"));
            MP.RegisterSyncMethod(AccessTools.Method("PlanningExtended.Plans.Converters.VanillaPlanConverter:Convert"));
            MP.RegisterSyncMethod(AccessTools.Method("PlanningExtended.Plans.Converters.MorePlanningConverter:Convert"));
        }
    }
}
