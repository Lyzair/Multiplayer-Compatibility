using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Asimov (Neronix17.Asimov)
    //
    // Root cause: Building_ChargepackCharger.GetGizmos() (in
    // 1.6/Source/Asimov/Buildings/Building_ChargepackCharger.cs, around line
    // 223-230) yields a "Begin Processing Early" Command_Action whose action is an inline
    // `delegate { processManualStart = true; }`. `processManualStart` is a Scribe_Values-saved
    // field (line 129) read every tick by State_AwaitingInput() (line 177-183) to decide whether
    // to transition processState (also Scribe-saved) from AwaitingInput to Working - i.e. clicking
    // this button starts item processing. Only the clicking client's charger transitions state;
    // every other client's processState/processTick diverges from then on.
    //
    // The lambda captures nothing but `this` (processManualStart is an instance field) so it
    // compiles to a plain private instance method with no closure class - same shape as
    // Drawbridges.cs/OutlandGenetics.cs.
    [MpCompatFor("Neronix17.Asimov")]
    public class Asimov
    {
        public Asimov(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("Asimov.Building_ChargepackCharger");
            if (type == null)
            {
                Log.Warning("MPCompat :: Asimov - could not find type Asimov.Building_ChargepackCharger, skipping");
                return;
            }

            // Sole action lambda in GetGizmos - not confirmed against the built DLL via monodis
            // (not attempted here, following the same reasoning-from-capture-rules fallback used
            // for Worldbuilder.cs), but there is only one lambda declared in this method so ordinal
            // 0 is unambiguous regardless of compiled shape.
            MpCompat.RegisterLambdaMethod(type, "GetGizmos", 0);
        }
    }
}
