using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Gradient Hair by automatic</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1687053679"/>
    [MpCompatFor("automatic.gradienthair")]
    public class GradientHair
    {
        public GradientHair(ModContentPack mod)
        {
            // CompGradientHair.Settings creates a pawn's gradient settings lazily on first read and rolls them with
            // GradientHairSettings.Randomize(pawn): gradient on/off, mask, second colour and - when the gradient is on -
            // pawn.story.HairColor. The first read is usually the hair render node (PawnRenderNode_Hair.GraphicFor
            // postfix), i.e. the interface of whichever peer draws the pawn first, so every peer rolled its own values
            // from its own interface Rand: hair colour and gradient (saved state) differed per peer, and a peer whose
            // first read came from simulation (the styling job's SetupNextLookChangeData/hair-colour postfixes) drew
            // from the synced Rand that the others did not (sync-lint proof ui-state). In MP the roll is seeded by the
            // pawn's id inside its own Rand state: the same settings on every peer, whichever side reads first, and no
            // draw from the game's Rand.
            var randomize = AccessTools.DeclaredMethod("GradientHair.GradientHairSettings:Randomize", [typeof(Pawn)]);
            if (randomize == null)
            {
                Log.Warning("MPCompat :: Gradient Hair - could not find GradientHairSettings.Randomize, new pawns' gradient settings are rolled per peer");
                return;
            }

            MpCompat.harmony.Patch(randomize,
                prefix: new HarmonyMethod(typeof(GradientHair), nameof(PreRandomize)),
                finalizer: new HarmonyMethod(typeof(GradientHair), nameof(FinalizeRandomize)));
        }

        private static void PreRandomize(Pawn pawn, ref bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || pawn == null)
                return;
            Rand.PushState(Gen.HashCombineInt(pawn.thingIDNumber, 0x47524844));
            __state = true;
        }

        private static void FinalizeRandomize(bool __state)
        {
            if (__state)
                Rand.PopState();
        }
    }
}
