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
            /// Pawn "Stop" gizmo, <Postfix>b__4_0 in the 1.7 build (stops every selected pawn).
            /// Must be a SyncDelegate, not a SyncMethod: the action lambda captures nothing,
            /// so Roslyn puts it on the shared <>c class as an instance method. RegisterSyncMethod
            /// then serializes the <>c singleton as the call target and no SyncWorker exists for
            /// it - every click throws "No writer for type TD_Enhancement_Pack.StopGizmo+<>c".
            /// A SyncDelegate serializes only the captured fields (it captures none); the
            /// selection is its input and travels via SyncContext.MapSelected.
            /// Found by shape (the Postfix lambda calling Pawn_JobTracker.StopAll), not by ordinal: the
            /// generic RegisterLambdaDelegate warns on every <>c lambda, and this one is non-capturing on purpose.
            var stopGizmo = AccessTools.TypeByName("TD_Enhancement_Pack.StopGizmo");
            var stopAll = AccessTools.DeclaredMethod(typeof(Verse.AI.Pawn_JobTracker), nameof(Verse.AI.Pawn_JobTracker.StopAll));
            var stopAction = stopGizmo?.GetNestedTypes(AccessTools.all)
                .SelectMany(t => t.GetMethods(AccessTools.allDeclared))
                .FirstOrDefault(m => m.Name.StartsWith("<Postfix>") && m.GetMethodBody() != null &&
                                     PatchProcessor.ReadMethodBody(m).Any(op => op.Value is MethodInfo called && called == stopAll));
            if (stopAction == null)
                Log.Warning("MPCompat :: TD Enhancement Pack - could not find the Stop gizmo action (StopGizmo.Postfix lambda calling StopAll), the Stop gizmo stays unsynced");
            else
                MP.RegisterSyncDelegate(stopGizmo, stopAction.DeclaringType.Name, stopAction.Name).SetContext(SyncContext.MapSelected);
            /// Storage "Urgent refill" toggle
            MP.RegisterSyncMethod(AccessTools.TypeByName("TD_Enhancement_Pack.RefillZoneExtensions"), "MarkForRefill");
        }
    }
}
