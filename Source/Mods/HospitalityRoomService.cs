using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Hospitality: Room Service (ledronas.hospitalityroomservice)
    //
    // BuildingBedSolicitationGizmoPatch.Postfix (a static Harmony postfix on
    // Building_Bed.GetGizmos, in Source/HarmonyPatches/BuildingBedSolicitationGizmoPatch.cs)
    // adds a Command_Toggle whose toggleAction flips `comp.enabled` on CompSolicitationBed -
    // Scribe-saved ("roomService_enabled") and read by the mod's guest-solicitation
    // WorkGiver/job logic to decide whether the bed offers the service at all, so this is
    // gameplay-affecting, not cosmetic. No MP.RegisterSyncMethod anywhere in the mod.
    //
    // The object initializer declares a non-mutating `isActive = () => comp.enabled` lambda
    // first (ordinal 0); the toggleAction lambda (ordinal 1) closes over the postfix's
    // `comp`/`__instance` locals - RegisterLambdaDelegate.
    //
    // NOTE: ordinal reasoned from source declaration order only, NOT confirmed via
    // ilspycmd - this mod has no HintPath-buildable project locally and no shipped DLL was
    // found to decompile. Every other ordinal in this sweep that followed the same
    // "isActive lambda declared first" source shape was confirmed correct against a real
    // build, so confidence is reasonably high, but treat this one as unverified if it
    // doesn't register cleanly against a live game log.
    [MpCompatFor("ledronas.hospitalityroomservice")]
    public class HospitalityRoomService
    {
        public HospitalityRoomService(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("HospitalityRoomService.HarmonyPatches.BuildingBedSolicitationGizmoPatch");
            if (type == null)
            {
                Log.Warning("MPCompat :: HospitalityRoomService - could not find type HospitalityRoomService.HarmonyPatches.BuildingBedSolicitationGizmoPatch, skipping");
                return;
            }

            MpCompat.RegisterLambdaDelegate(type, "Postfix", 1);

            // Solicitation cooldown: WorkGiver_Solicit.JobOnThing calls RoomServiceUtility.MarkAttempted, which puts
            // the guest on a 300-tick cooldown on the colonist's bed (CompSolicitationBed.cooldownUntilTick, saved, read
            // by CanSolicit in work scanning). Vanilla's FloatMenuOptionProvider_WorkGivers calls JobOnThing while
            // building the right-click menu, so the right-clicking peer alone set the cooldown and its work scan skipped
            // that guest for 300 ticks. Not marked in the interface: a menu probe sets nothing, and an ordered job
            // (synced TryTakeOrderedJob) leaves no cooldown on any peer, as the job is made only on the clicking one.
            var markAttempted = AccessTools.DeclaredMethod("HospitalityRoomService.RoomServiceUtility:MarkAttempted");
            if (markAttempted == null)
                Log.Warning("MPCompat :: HospitalityRoomService - could not find RoomServiceUtility.MarkAttempted, the float menu keeps setting the solicitation cooldown on one peer");
            else
                MpCompat.harmony.Patch(markAttempted, prefix: new HarmonyMethod(typeof(HospitalityRoomService), nameof(SkipInInterface)));
        }

        private static bool SkipInInterface() => !MP.IsInMultiplayer || !MP.InInterface;
    }
}
