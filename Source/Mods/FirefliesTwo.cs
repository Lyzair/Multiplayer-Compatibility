using HarmonyLib;
using Multiplayer.API;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat;

/// <summary>FirefliesTwo by Scurvyez</summary>
/// <remarks>
/// The mod picks the map cells its fireflies may be emitted from by walking one map column per
/// <c>MapComponentTick</c> and keeping roughly a third of the eligible cells, and the draw of that
/// third is the first term of <c>MapCellValidator.IsCellValidForParticleEmissionMesh</c> - so it
/// comes out of the shared <c>Rand</c> stream, once per cell, from inside a tick.
/// <para>
/// That is not merely cosmetic. The resulting cell list is what <c>JobDriver_ChaseFireflies</c>
/// draws a destination from, so it reaches <c>Pawn_PathFollower.StartPath</c>; and the whole
/// validation pass only begins once <c>LongEventHandler.ExecuteWhenFinished</c> has built the
/// particle system, which happens on each client's own frame schedule rather than on a tick. Two
/// clients therefore start consuming the stream at different ticks and consume it a different
/// number of times, which shifts every later draw in the game as well as disagreeing about where
/// the pawn walks.
/// </para>
/// <para>
/// Seeding the draw from the cell and the map rather than isolating the stream fixes both halves:
/// the shared stream is untouched, and the answer for a given cell no longer depends on when the
/// pass happened to run.
/// </para>
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3347026598"/>
[MpCompatFor("scurvyez.firefliestwo")]
public class FirefliesTwo
{
    private static AccessTools.FieldRef<object, Map> validatorMapField;

    public FirefliesTwo(ModContentPack mod) => LongEventHandler.ExecuteWhenFinished(LatePatch);

    private static void LatePatch()
    {
        var validatorType = AccessTools.TypeByName("FirefliesTwoO.MapCellValidator");
        var isCellValid = AccessTools.DeclaredMethod(validatorType, "IsCellValidForParticleEmissionMesh");

        if (isCellValid == null)
        {
            Log.Warning("MPCompat :: FirefliesTwo - could not find MapCellValidator:IsCellValidForParticleEmissionMesh, the emission cells will not be synced");
        }
        else
        {
            validatorMapField = AccessTools.FieldRefAccess<Map>(validatorType, "_map");

            MpCompat.harmony.Patch(isCellValid,
                prefix: new HarmonyMethod(typeof(FirefliesTwo), nameof(PreIsCellValid)),
                finalizer: new HarmonyMethod(typeof(FirefliesTwo), nameof(PostIsCellValid)));
        }

        // Builder.CreateFireflyParticleSystem takes a Rand.Value for the particle system's loop
        // duration. It runs from LongEventHandler.ExecuteWhenFinished, so it lands on the shared
        // stream at a point that is not a tick at all. The UnityEngine.Random.Range next to it is
        // left alone - Multiplayer does not sync Unity's generator, and a particle start speed
        // never reaches the simulation.
        PatchingUtilities.PatchPushPopRand("FirefliesTwoO.Builder:CreateFireflyParticleSystem");
    }

    private static void PreIsCellValid(object __instance, Vector3 position)
    {
        if (!MP.IsInMultiplayer)
            return;

        var map = validatorMapField(__instance);

        Rand.PushState(Gen.HashCombineInt(position.ToIntVec3().GetHashCode(), map?.uniqueID ?? 0));
    }

    private static void PostIsCellValid()
    {
        if (MP.IsInMultiplayer)
            Rand.PopState();
    }
}
