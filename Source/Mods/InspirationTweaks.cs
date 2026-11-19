using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Inspiration Tweaks by catachat</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2117570018"/>
    [MpCompatFor("catachat.inspirationtweaks")]
    public class InspirationTweaks
    {
        public InspirationTweaks(ModContentPack mod)
        {
            // The ThoughtWorker_IsCarryingIncendiaryWeapon.CurrentStateInternal postfix adds the InspiredArsonistWeaponBonus
            // hediff (GetOrAddHediff, Severity = 1) to an inspired arsonist carrying an incendiary weapon. Thought states
            // are also read from the interface (alerts, needs tab, mood tooltips), which added the hediff on that peer
            // only (sync-lint ISSUES #401). The simulation's own mood-thought recalculation still adds it.
            PatchingUtilities.PatchCancelInInterface("InspirationTweaks.InspiredArsonistWeaponBonus:Postfix");

            // EndInspired_Research (ResearchManager.FinishProject postfix) picks the map whose inspired researchers
            // get their inspiration def rewritten from `Find.AnyPlayerHomeMap ?? Find.CurrentMap` - the fallback is
            // this player's view (sync-lint sim-input). In MP it becomes null: no home map, no rewrite, on every peer.
            var endResearch = AccessTools.DeclaredMethod("InspirationTweaks.EndInspired_Research:Postfix");
            if (endResearch == null)
                Log.Warning("MPCompat :: Inspiration Tweaks - could not find EndInspired_Research:Postfix, its CurrentMap fallback stays");
            else
                MpCompat.harmony.Patch(endResearch, transpiler: new HarmonyMethod(typeof(InspirationTweaks), nameof(CurrentMapToNullInMp)));
        }

        private static IEnumerable<CodeInstruction> CurrentMapToNullInMp(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
            => instr.ReplaceMethod(AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap)),
                AccessTools.DeclaredMethod(typeof(InspirationTweaks), nameof(CurrentMapOutsideMp)), baseMethod);

        private static Map CurrentMapOutsideMp() => MP.IsInMultiplayer ? null : Find.CurrentMap;
    }
}
