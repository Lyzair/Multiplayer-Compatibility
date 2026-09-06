using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Vanilla Melee Modes (Aliza.VanillaMeleeModes)
    //
    // VMM_PawnCompMeleeMode.CompGetGizmosExtra (Source/VanillaMeleeModes/Comps/
    // VMM_PawnCompMeleeMode.cs) yields:
    //   - an "Auto mode" Command_Toggle whose toggleAction flips `isAutoMode` and resets
    //     `curMode` to Default
    //   - (when auto mode is off) a Command_Action whose action cycles `curMode` through its
    //     4 values
    // Both `isAutoMode` and `curMode` are Scribe-saved ("VMM_isAutoMode"/"VMM_meleeMode")
    // and read directly by AutoModeEvaluator.Evaluate to pick the pawn's actual melee attack
    // type during combat - diverging here desyncs combat resolution, not just a UI toggle.
    // No MP.RegisterSyncMethod anywhere in the mod.
    //
    // Both mutating lambdas reference only instance fields (isAutoMode/curMode) and a static
    // SoundDef - no captured locals - so each compiles as a private instance method with no
    // display class. In CompGetGizmosExtra's declaration order: the toggle's non-mutating
    // `isActive` lambda is ordinal 0, its toggleAction is ordinal 1, and the cycle
    // Command_Action's action is ordinal 2.
    [MpCompatFor("Aliza.VanillaMeleeModes")]
    public class VanillaMeleeModes
    {
        public VanillaMeleeModes(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("VMM_VanillaMeleeModes.Comps.VMM_PawnCompMeleeMode");
            if (type == null)
            {
                Log.Warning("MPCompat :: VanillaMeleeModes - could not find type VMM_VanillaMeleeModes.Comps.VMM_PawnCompMeleeMode, skipping");
                return;
            }

            MpCompat.RegisterLambdaMethod(type, "CompGetGizmosExtra", 1, 2);
        }
    }
}
