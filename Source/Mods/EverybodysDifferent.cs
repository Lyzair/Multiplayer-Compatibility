using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Everybody's Different by astryl</summary>
/// <remarks>
/// Gives pawns varied height and build, driven by frame genes and a pile of stat parts. The bulk of
/// the mod is deterministic - its physique cache is keyed on the game tick, its render snap cache is
/// only ever read by pawn render sub-workers, and the editing UI it does have is behind
/// <c>Prefs.DevMode</c>.
/// <para>
/// What is not deterministic is when its gene enforcer runs; see
/// <see cref="PreGeneEnforcerTick"/>.
/// </para>
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3750132342"/>
[MpCompatFor("astryl.everybodysdifferent")]
public class EverybodysDifferent
{
    // The interval the mod's own counter counts to.
    private const int EnforcerInterval = 240;

    private static FieldInfo counterField;

    public EverybodysDifferent(ModContentPack mod)
    {
        var enforcerType = AccessTools.TypeByName("astryl.EverybodysDifferent.EverybodysDifferentGeneEnforcer");
        counterField = AccessTools.Field(enforcerType, "counter");
        var tickMethod = AccessTools.Method(enforcerType, "GameComponentTick");

        if (counterField == null || tickMethod == null)
        {
            Log.Warning("MPCompat :: Everybody's Different - could not find EverybodysDifferentGeneEnforcer:counter or its GameComponentTick, skipping the enforcer interval patch");
            return;
        }

        MpCompat.harmony.Patch(tickMethod,
            prefix: new HarmonyMethod(typeof(EverybodysDifferent), nameof(PreGeneEnforcerTick)));
    }

    /// <summary>
    /// <c>EverybodysDifferentGeneEnforcer</c> sweeps every spawned pawn once per 240 ticks and gives
    /// any pawn missing a frame gene one, picked by <c>EverybodysDifferentUtil.PickSizeGene</c> -
    /// which is a weighted roll off <c>Rand.Value</c>, and adding the gene is saved state.
    /// <para>
    /// The interval is counted with a plain <c>counter</c> field on the game component, and that
    /// field is not written by <c>ExposeData</c>. A client joining an in-progress game therefore
    /// starts counting from zero while the host carries on from wherever it was, so the sweep - and
    /// with it the <c>Rand.Value</c> call and the gene assignment - lands on a different tick on
    /// each client, which desyncs both the RNG stream and the pawn.
    /// </para>
    /// <para>
    /// Rather than suppress the sweep, the phase is pinned to the game tick in multiplayer: the
    /// original body is skipped except on a tick that is a multiple of the interval, where the
    /// counter is nudged to one below the threshold so the mod's own <c>++counter</c> fires it. Every
    /// client then rolls the same gene on the same tick, which is what the mod wants anyway.
    /// </para>
    /// </summary>
    private static bool PreGeneEnforcerTick(GameComponent __instance)
    {
        if (!MP.IsInMultiplayer)
            return true;

        if (Find.TickManager == null || Find.TickManager.TicksGame % EnforcerInterval != 0)
            return false;

        counterField.SetValue(__instance, EnforcerInterval - 1);
        return true;
    }
}
