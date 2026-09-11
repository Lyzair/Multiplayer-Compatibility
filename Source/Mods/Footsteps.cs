using Verse;

namespace Multiplayer.Compat;

/// <summary>Footsteps by ferny</summary>
/// <remarks>Keeps the cosmetic footstep sound roll out of the shared RNG stream</remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3728675951"/>
[MpCompatFor("ferny.Footsteps")]
public class Footsteps
{
    public Footsteps(ModContentPack mod)
    {
        // FootstepManager.PlayFootstepAt picks between the profile's creak sound and its normal
        // sound with Rand.Chance, so every footstep consumes the shared RNG. Whether a given
        // footstep happens at all is decided per client:
        //
        //  - TryPlayFootstep is gated on this player's own mod settings (enableSpeed1..3 against
        //    Find.TickManager.CurTimeSpeed, enableAnimals, limitToPlayerFaction, disableInFog) and
        //    on footstepRate, which decides how many steps one cell of movement is split into. Two
        //    players with different settings therefore roll a different number of times per tick.
        //  - ProcessWASD is driven entirely by the local player's WASD input through Perspective
        //    Shift, so those rolls exist only on the client doing the walking.
        //
        // Push/pop around the roll leaves the sound choice client-local, which is correct for a
        // sound, and stops it from advancing the RNG everyone else is simulating against.
        PatchingUtilities.PatchPushPopRand("Footsteps.FootstepManager:PlayFootstepAt");
    }
}
