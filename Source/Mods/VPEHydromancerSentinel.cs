using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // VPE - Hydromancer (VPE.Hydromancer.Sentinel)
    // <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3548321563"/>
    //
    // Two hediff gizmos change simulation state from a plain lambda with no sync:
    // - Hediff_SunkenProwl.GetGizmos: the Command_Toggle flips the saved `Active` flag, which
    //   UpdateHediff and the invisible-pawn bookkeeping (HydromancerUtility.invisiblePawns) read in the
    //   tick, so only the clicking peer would turn the prowl on or off.
    // - Hediff_NeuralSiphon.GetGizmos: "End Neural Siphon" calls pawn.health.RemoveHediff(this).
    //
    // Both lambdas capture only `this` (a Hediff, synced by MP), so they are registered as lambda
    // methods. Ordinals: SunkenProwl 0 = isActive, 1 = toggleAction; NeuralSiphon 0 = action.
    [MpCompatFor("VPE.Hydromancer.Sentinel")]
    public class VPEHydromancerSentinel
    {
        public VPEHydromancerSentinel(ModContentPack mod)
        {
            var prowl = AccessTools.TypeByName("VPE_Hydromancer.Hediff_SunkenProwl");
            if (prowl == null)
                Log.Warning("MPCompat :: VPE - Hydromancer - could not find type VPE_Hydromancer.Hediff_SunkenProwl");
            else
                MpCompat.RegisterLambdaMethod(prowl, nameof(Hediff.GetGizmos), 1);

            var siphon = AccessTools.TypeByName("VPE_Hydromancer.Hediff_NeuralSiphon");
            if (siphon == null)
                Log.Warning("MPCompat :: VPE - Hydromancer - could not find type VPE_Hydromancer.Hediff_NeuralSiphon");
            else
                MpCompat.RegisterLambdaMethod(siphon, nameof(Hediff.GetGizmos), 0);
        }
    }
}
