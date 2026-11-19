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
        }
    }
}
