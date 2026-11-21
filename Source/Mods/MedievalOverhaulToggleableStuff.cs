using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Medieval Overhaul: Toggleable Stuff by Accurex</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2898440531"/>
    [MpCompatFor("accurex.medievaloverhaul.stuff")]
    public class MedievalOverhaulToggleableStuff
    {
        public MedievalOverhaulToggleableStuff(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(LatePatch);
        }

        private static void LatePatch()
        {
            // CompThermostat: the target temperature (saved, drives heat output and fuel use) is written from the
            // raise/lower buttons (Button's display-class lambda, captures this + offset) and the reset gizmo
            // (CompGetGizmosExtra b__23_0), both in the clicking peer's interface only.
            var type = AccessTools.TypeByName("MedievalOverhaulToggleableStuff.CompThermostat");
            MpCompat.RegisterLambdaDelegate(type, "Button", 0);
            MpCompat.RegisterLambdaMethod(type, nameof(ThingComp.CompGetGizmosExtra), MethodType.Enumerator, 0);
        }
    }
}
