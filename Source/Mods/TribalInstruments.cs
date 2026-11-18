using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Tribal Instruments by Hansenbansen</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1122870388"/>
    [MpCompatFor("hansenbansen243.tribalinstruments")]
    public class TribalInstruments
    {
        public TribalInstruments(ModContentPack mod)
        {
            // InstrumentEffect.Throw runs from the playing instrument's Tick (simulation) and draws its fleck's
            // offset, scale, rotation and velocity from Verse.Rand only when GenView.ShouldSpawnMotesAt passes,
            // which depends on the local camera - only the peer looking at the instrument consumes those rolls.
            // The method is cosmetic only (one fleck).
            PatchingUtilities.PatchPushPopRand("TribalInstruments.InstrumentEffect:Throw");
        }
    }
}
