using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using Verse;
using RimWorld;
using Multiplayer.API;


namespace Multiplayer.Compat
{
    /// <summary>TD Enhancement Pack - Continued</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3525414162/"/>
    /// <see href="https://github.com/MemeGoddess/RimWorld-EnhancementPack"/>
    [MpCompatFor("memegoddess.tdpack")]
    class TD_Enhancement_Pack
    {
        public TD_Enhancement_Pack(ModContentPack mod)
        {
            /// Attempt to sync "Allow Harvest" Gizmo
            /// really just copied from other patches until it works X.x
            Type allowHarvest = AccessTools.TypeByName("TD_Enhancement_Pack.Zone_Growing_Extensions");
            MP.RegisterSyncMethod(allowHarvest, "ToggleHarvest");
            /// Add Building Gizmo sync
            Type allowHarvestBuilding = AccessTools.TypeByName("TD_Enhancement_Pack.Building_PlantGrower_Extensions");
            MP.RegisterSyncMethod(allowHarvestBuilding, "ToggleHarvest");
            /// Pawn "Stop" gizmo, ordinal 0 = <Postfix>b__4_0 (stops every selected pawn).
            /// Must be a SyncDelegate, not a SyncMethod: the action lambda captures nothing,
            /// so Roslyn puts it on the shared <>c class as an instance method. RegisterSyncMethod
            /// then serializes the <>c singleton as the call target and no SyncWorker exists for
            /// it - every click throws "No writer for type TD_Enhancement_Pack.StopGizmo+<>c".
            /// A SyncDelegate serializes only the captured fields (it captures none); the
            /// selection is its input and travels via SyncContext.MapSelected.
            MpCompat.RegisterLambdaDelegate("TD_Enhancement_Pack.StopGizmo", "Postfix", 0).SetContext(SyncContext.MapSelected);
            /// Storage "Urgent refill" toggle
            MP.RegisterSyncMethod(AccessTools.TypeByName("TD_Enhancement_Pack.RefillZoneExtensions"), "MarkForRefill");
        }
    }
}
