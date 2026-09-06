using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // One with Death (6224y.onewithdeath)
    //
    // Root cause: Building_ObeliskEntrance.GetGizmos() (in
    // OneWithDeath/Building_ObeliskEntrance.cs - the mod ships no
    // source, this is a decompile) adds a "Collapse Link" Command_Action whose action opens a
    // vanilla Dialog_MessageBox.CreateConfirmation with its confirm callback bound directly to the
    // real instance method BeginCollapsing (not a lambda). BeginCollapsing sets `isCollapsing =
    // true` and starts a real-time countdown (reads Find.TickManager.TicksGame, schedules the
    // actual pocket-dimension collapse) - Scribe-relevant simulation state - with no
    // MP.RegisterSyncMethod* anywhere, so clicking through the confirmation only starts the
    // countdown on the clicking client.
    //
    // This is one confirmed instance out of a much larger surface (Building_ControlServitor,
    // Command_BookOfTheDead's Dialog_BookOfTheDead and its many sub-dialogs, Hediff_PawnSoul,
    // Hediff_NecroticLink, Comp_Undead, PawnComp_Necromancer, etc. all add gizmos/dialog buttons
    // too) - this mod is a strong candidate for a deeper follow-up pass, not fully audited here.
    [MpCompatFor("6224y.onewithdeath")]
    public class OneWithDeath
    {
        public OneWithDeath(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("OneWithDeath.Building_ObeliskEntrance");
            if (type == null)
            {
                Log.Warning("MPCompat :: OneWithDeath - could not find type OneWithDeath.Building_ObeliskEntrance, skipping");
                return;
            }

            MP.RegisterSyncMethod(AccessTools.Method(type, "BeginCollapsing"));
        }
    }
}
