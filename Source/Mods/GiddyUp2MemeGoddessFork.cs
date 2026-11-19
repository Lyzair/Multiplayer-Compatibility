using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    // Giddy-Up 2 - the installed build ships packageId
    // "MemeGoddess.GiddyUp" in About.xml, NOT "Owlchemist.GiddyUp" - the packageId the
    // existing GiddyUp2.cs (above) targets. MpCompat's mod-lookup joins by exact packageId
    // (after stripping _steam/_copy suffixes only, no synonym mapping), so that patch never
    // activates against this install; it's a coverage mismatch, not a duplicate patch. This
    // class targets the packageId actually installed and covers two more unsynced
    // gizmo-action entry points that GiddyUp2.cs doesn't address.
    //
    // GiddyUpCore.RideAndRoll.Harmony.Pawn_GetGizmos.Postfix (Source/RideAndRoll/Harmony/
    // PawnGizmos.cs) adds a "Leave Rider" Command_Action whose action is
    // `() => PawnEndCurrentJob(__instance)` - PawnEndCurrentJob calls
    // pawn.jobs.EndCurrentJob(JobCondition.InterruptForced) directly. Unlike
    // Pawn_JobTracker.TryTakeOrderedJob (globally synced by MP core), EndCurrentJob is not
    // covered generically. The lambda closes over the postfix's `__instance` local -
    // RegisterLambdaDelegate, ordinal 0 (only lambda in the method).
    //
    // GiddyUp.Harmony.Patch_PawnGetGizmos.Postfix (Source/Core/Harmony/GetGizmos.cs)
    // rebinds the vanilla "Release Animals" Command_Toggle's toggleAction to
    // `() => UpdateAnimalRelease(__instance.pawn, ref __instance.animalsReleased)`.
    // UpdateAnimalRelease flips `animalsReleased` and, when releasing, calls
    // `current.jobs.EndCurrentJob(...)` on every mastered animal - also unsynced. The mod
    // even carries a commented-out `//[SyncMethod]` attribute on UpdateAnimalRelease,
    // suggesting the author intended native MP support here that was never wired up. The
    // lambda closes over `__instance` - RegisterLambdaDelegate, ordinal 0.
    //
    // Saddle Up's "Mount" gizmo (SaddleUp.Pawn_GetGizmos_SU2) calls Coordinator.MountPawn, which
    // queues the pawn on a MapComponent; Coordinator.MapComponentTick then pairs riders with mounts
    // and orders the mount jobs. MountPawn is synced, and in MP it skips its unpause-for-a-tick
    // trick. The pairing reads Find.CurrentMap and Pawn.DrawPos (the interpolated render position),
    // both client-local - the map is replaced with the component's own, DrawPos with the cell.
    [MpCompatFor("MemeGoddess.GiddyUp")]
    public class GiddyUp2MemeGoddessFork
    {
        public GiddyUp2MemeGoddessFork(ModContentPack mod)
        {
            var rideAndRollType = AccessTools.TypeByName("GiddyUpCore.RideAndRoll.Harmony.Pawn_GetGizmos");
            if (rideAndRollType == null)
                Log.Warning("MPCompat :: GiddyUp2MemeGoddessFork - could not find type GiddyUpCore.RideAndRoll.Harmony.Pawn_GetGizmos, skipping");
            else
                MpCompat.RegisterLambdaDelegate(rideAndRollType, "Postfix", 0);

            var releaseAnimalsType = AccessTools.TypeByName("GiddyUp.Harmony.Patch_PawnGetGizmos");
            if (releaseAnimalsType == null)
                Log.Warning("MPCompat :: GiddyUp2MemeGoddessFork - could not find type GiddyUp.Harmony.Patch_PawnGetGizmos, skipping");
            else
                MpCompat.RegisterLambdaDelegate(releaseAnimalsType, "Postfix", 0);

            var coordinatorType = AccessTools.TypeByName("GiddyUpCore.SaddleUp.Coordinator");
            if (coordinatorType == null)
            {
                Log.Warning("MPCompat :: GiddyUp2MemeGoddessFork - could not find type GiddyUpCore.SaddleUp.Coordinator, skipping");
                return;
            }

            monitoredPawnsField = AccessTools.FieldRefAccess<List<Pawn>>(coordinatorType, "MonitoredPawns");
            wakeUpField = AccessTools.FieldRefAccess<bool>(coordinatorType, "WakeUp");

            var mountPawn = AccessTools.DeclaredMethod(coordinatorType, "MountPawn");
            MP.RegisterSyncMethod(mountPawn);
            MpCompat.harmony.Patch(mountPawn,
                prefix: new HarmonyMethod(typeof(GiddyUp2MemeGoddessFork), nameof(PreMountPawn)));

            var tick = AccessTools.DeclaredMethod(coordinatorType, "MapComponentTick");
            PatchingUtilities.ReplaceCurrentMapUsage(tick);

            var transpiler = new HarmonyMethod(typeof(GiddyUp2MemeGoddessFork), nameof(ReplaceDrawPos));
            var tickLambdas = coordinatorType.GetNestedTypes(AccessTools.all)
                .Prepend(coordinatorType)
                .SelectMany(AccessTools.GetDeclaredMethods)
                .Where(m => m.Name.Contains("<MapComponentTick>"));
            // The DrawPos reads sit in the MapComponentTick closures (MinBy / pairing distance), not in its body, so
            // the check is over the method and its lambdas together.
            drawPosReplaced = 0;
            foreach (var method in tickLambdas.Prepend(tick))
                MpCompat.harmony.Patch(method, transpiler: transpiler);
            if (drawPosReplaced == 0)
                Log.Warning("MPCompat :: GiddyUp2MemeGoddessFork - no DrawPos read found in Coordinator.MapComponentTick or its lambdas, mount pairing may read the render position");
        }

        private static AccessTools.FieldRef<object, List<Pawn>> monitoredPawnsField;
        private static AccessTools.FieldRef<object, bool> wakeUpField;

        private static bool PreMountPawn(object __instance, Pawn pawn)
        {
            if (!MP.IsInMultiplayer || MP.InInterface)
                return true;

            monitoredPawnsField(__instance).Add(pawn);
            wakeUpField(__instance) = true;
            return false;
        }

        private static int drawPosReplaced;

        private static Vector3 CellPos(Thing thing) => thing.Position.ToVector3Shifted();

        private static IEnumerable<CodeInstruction> ReplaceDrawPos(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            var cellPos = AccessTools.DeclaredMethod(typeof(GiddyUp2MemeGoddessFork), nameof(CellPos));

            foreach (var ci in instr)
            {
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) &&
                    ci.operand is MethodInfo { Name: "get_DrawPos" } method &&
                    typeof(Thing).IsAssignableFrom(method.DeclaringType))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = cellPos;
                    drawPosReplaced++;
                }

                yield return ci;
            }
        }
    }
}
