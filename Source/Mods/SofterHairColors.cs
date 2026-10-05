using Verse;

namespace Multiplayer.Compat;

/// <summary>Sin's Softer Hair Colors by Sinner</summary>
/// <remarks>
/// The postfix on <c>PawnGenerator.GenerateGenes</c> picks which endogene of each gene group a new pawn
/// gets with an unseeded <see cref="System.Random"/>. Pawn generation runs on every client, so each one
/// gives the pawn different genes. The <c>new Random()</c> is redirected to <see cref="Rand"/>.
/// <para>
/// The patched type is <c>[StaticConstructorOnStartup]</c> and its static constructor applies the mod's own
/// Harmony patch, so the patch is applied once loading has finished instead of from the loading thread.
/// </para>
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3790361865"/>
[MpCompatFor("sinner.softerhaircolors")]
public class SofterHairColors
{
    public SofterHairColors(ModContentPack mod)
        => LongEventHandler.ExecuteWhenFinished(() => PatchingUtilities.PatchSystemRand("softerhaircolors.HarmonyPatch:PostfixGenerator"));
}
