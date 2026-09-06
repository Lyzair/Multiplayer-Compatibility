using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Cash Register (Orion.CashRegister)
    //
    // ITab_Register_Shifts.GetGizmos (Source/RimWorld_CashRegister/Shifts/
    // ITab_Register_Shifts.cs) yields one Command_Toggle ("Standby") whose toggleAction is
    // `() => Register.standby = !Register.standby` - a plain bool field flip, Scribe-saved
    // ("standby") on Building_CashRegister, with no MP.RegisterSyncMethod anywhere in the
    // mod. `standby` isn't cosmetic: Gastronomy's WorkGiver_StandBy and Toils_Waiting both
    // gate job availability on `register.standby`, so this diverging between clients
    // desyncs job assignment, not just the tab's own checkbox display.
    //
    // The lambda only reads/writes the `Register` instance property (this.Register), no
    // captured locals - compiles as a private instance method with no display class. The
    // object initializer also declares a non-mutating `isActive = () => Register.standby`
    // lambda first (ordinal 0); the toggleAction is ordinal 1.
    [MpCompatFor("Orion.CashRegister")]
    public class CashRegister
    {
        public CashRegister(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("CashRegister.Shifts.ITab_Register_Shifts");
            if (type == null)
            {
                Log.Warning("MPCompat :: CashRegister - could not find type CashRegister.Shifts.ITab_Register_Shifts, skipping");
                return;
            }

            MpCompat.RegisterLambdaMethod(type, "GetGizmos", 1);
        }
    }
}
