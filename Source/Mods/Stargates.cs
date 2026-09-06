using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Stargates (ccyt.stargatesmod)
    // <see href="https://steamcommunity.com/workshop/filedetails/"/>
    //
    // Root cause: CompStargate.CompGetGizmosExtra() (in
    // Source/Stargates/CompStargate.cs) binds two gizmos directly to
    // private instance methods that mutate Scribe-saved comp state with zero sync:
    //
    //  - "Open/Close Iris" (Props.canHaveIris && HasIris) -> ChangeIrisState() flips
    //    IrisIsActivated (Scribe_Values, line ~860) and plays a sound.
    //  - "Wake Hibernation" (IsHibernating) -> InitGate() flips IsHibernating (Scribe_Values,
    //    line ~864) and, on success, re-registers the gate's GateAddress/GateDesignation in the
    //    address book (AddressComp.AddAddress/AddPocketMapAddress) - map-wide/network state, not
    //    just this comp's own fields.
    //
    // Both are real bound methods (action = ChangeIrisState / action = InitGate, not lambdas), so
    // this is the SDBridges bound-method shape, not the Drawbridges lambda shape - no ordinal
    // resolution needed.
    [MpCompatFor("ccyt.stargatesmod")]
    public class Stargates
    {
        public Stargates(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("Stargates.CompStargate");
            if (type == null)
            {
                Log.Warning("MPCompat :: Stargates - could not find type Stargates.CompStargate, skipping");
                return;
            }

            MP.RegisterSyncMethod(type, "ChangeIrisState");
            MP.RegisterSyncMethod(type, "InitGate");
        }
    }
}
