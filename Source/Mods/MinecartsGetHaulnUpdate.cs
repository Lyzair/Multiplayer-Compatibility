using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Minecarts - Get Haul'n Update by Compilatron, Ogliss, Parad0x</summary>
    /// <see href="https://github.com/emipa606/MinecartsGetHaulnUpdate"/>
    [MpCompatFor("mlie.minecartsgethaulnupdate")]
    public class MinecartsGetHaulnUpdate
    {
        public MinecartsGetHaulnUpdate(ModContentPack mod)
        {
            var minecartType = AccessTools.TypeByName("Minecart.Building_Minecart");
            var railDumpType = AccessTools.TypeByName("Minecart.Building_RailDump");
            var railSwitchType = AccessTools.TypeByName("Minecart.Building_RailSwitch");
            var flickableRailSwitchType = AccessTools.TypeByName("Minecart.CompFlickableRailSwitch");
            var minecartPropulsionType = AccessTools.TypeByName("Minecart.CompMinecartPropulsion");

            // Building_Minecart.GetGizmos: isActive getter (0), auto-launch toggle (1)
            MpCompat.RegisterLambdaMethod(minecartType, "GetGizmos", 1).SetContext(SyncContext.MapSelected);

            // GetFloatMenuOptions' single lambda directly calls Pawn_JobTracker.StartJob, which
            // bypasses the normal TryTakeOrderedJob sync boundary - hence the reported desync.
            MpCompat.RegisterLambdaDelegate(minecartType, "GetFloatMenuOptions", 0).SetContext(SyncContext.MapSelected);

            // Building_RailDump.GetGizmos: 4 toggles, each isActive/toggleAction pair -
            // dump mode (0/1), dump anywhere (2/3), dump on free spots (4/5), use storages (6/7)
            MpCompat.RegisterLambdaMethod(railDumpType, "GetGizmos", 1, 3, 5, 7).SetContext(SyncContext.MapSelected);

            // Building_RailSwitch.GetGizmos: isActive getter (0), auto-switch toggle (1)
            MpCompat.RegisterLambdaMethod(railSwitchType, "GetGizmos", 1).SetContext(SyncContext.MapSelected);

            // CompFlickableRailSwitch.CompGetGizmosExtra: isActive getter (0), toggle (1)
            MpCompat.RegisterLambdaMethod(flickableRailSwitchType, "CompGetGizmosExtra", 1).SetContext(SyncContext.MapSelected);

            // CompMinecartPropulsion.CompGetGizmosExtra: toggleAction is set before isActive in
            // the initializer, so it compiles as lambda 0, not 1
            MpCompat.RegisterLambdaMethod(minecartPropulsionType, "CompGetGizmosExtra", 0).SetContext(SyncContext.MapSelected);
        }
    }
}
