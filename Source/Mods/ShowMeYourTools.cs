using HarmonyLib;
using Verse;

namespace Multiplayer.Compat
{
    // Show Me Your Tools (Forked) (meathax.showmeyourtools)
    // <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3774821567"/>
    //
    // Root cause: EffectsUtil.Throw (backing QualityBurst, PlantBurst, ResearchBurst and
    // EffortPuff) calls Rand.Range twice per fleck for rotation/rotationRate off the shared
    // Rand stream, unguarded. EffortPuff in particular is only reached from
    // Pawn_CarryTracker.TryStartCarry on maps whose simulation the local process actually
    // executes - a gravship's pocket map is not ticked the same way on every client - so one
    // side calls Throw and consumes rand and the other does not, drifting the shared stream.
    //
    // Fix: wrap all four fleck-throwing entry points in Rand.PushState/PopState so an
    // asymmetric call never perturbs the shared stream, regardless of which maps a given
    // client is actually simulating.
    [MpCompatFor("meathax.showmeyourtools")]
    public class ShowMeYourTools
    {
        public ShowMeYourTools(ModContentPack mod)
        {
            PatchingUtilities.PatchPushPopRand("JobEffects.EffectsUtil:QualityBurst");
            PatchingUtilities.PatchPushPopRand("JobEffects.EffectsUtil:PlantBurst");
            PatchingUtilities.PatchPushPopRand("JobEffects.EffectsUtil:ResearchBurst");
            PatchingUtilities.PatchPushPopRand("JobEffects.EffectsUtil:EffortPuff");
            // CompletionBurst.Spawn runs from a Frame.CompleteConstruction postfix (simulation) but
            // returns early unless ShouldSpawnMotesAt (camera-dependent), then draws rect.RandomCell
            // and four Rand.Range per dust puff - only the client seeing the site consumes them.
            PatchingUtilities.PatchPushPopRand("JobEffects.CompletionBurst:Spawn");
            // Tree-chop leaf fall: Patch_Plant_PlantCollected.Postfix (runs inside Plant.PlantCollected, i.e.
            // simulation) -> ToolAnimator.SpawnTreeFallLeaves -> SpawnLeafFall (Rand.Range per leaf). The
            // ShouldSpawnMotesAt/camera gate inside means only the peer viewing the map rolls (desync-09-0816-1518).
            PatchingUtilities.PatchPushPopRand("JobEffects.ToolAnimator:SpawnTreeFallLeaves");
            // Every remaining visual Rand user (SpawnImpact/Bits/Spray/Sweat/Salt/Quench/Pin/Threads/Head/Pour/
            // DrawActive jitter) hangs off OnPawnRendered (draw-time, camera-dependent); one push/pop covers them all.
            PatchingUtilities.PatchPushPopRand("JobEffects.ToolAnimator:OnPawnRendered");
            // Seasonal leaf tint rolls Rand for fall colours; called from both simulation bursts and draw code.
            PatchingUtilities.PatchPushPopRand("JobEffects.SeasonalTint:Leaf");
        }
    }
}
