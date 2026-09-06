using HarmonyLib;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Custom Prisoner Interactions by Mlie</summary>
    /// <see href="https://github.com/emipa606/CustomPrisonerInteractions"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2841231775"/>
    [MpCompatFor("Mlie.CustomPrisonerInteractions")]
    public class CustomPrisonerInteractions
    {
        public CustomPrisonerInteractions(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("CustomPrisonerInteractions.ITab_Pawn_Visitor_FillTab");
            // Prefix used to build 11 individually-inlined FloatMenuOption delegates, one
            // per ExtraMode - each ordinal implicitly *was* the chosen mode, baked in as a
            // compile-time constant. It's since been refactored into 2 foreach loops (one
            // per switch case) sharing a single delegate literal each, so there are only 2
            // lambdas (ordinals 0 and 1) rather than 11, and the mode is now the captured
            // loop variable `extraMode` instead of a constant - RegisterLambdaDelegate
            // already syncs captured closure fields (see QualityBuilder.cs's ToggleCommand
            // fix for the same pattern), so registering the 2 real ordinals is sufficient.
            MpCompat.RegisterLambdaDelegate(type, "Prefix", 0, 1);
            MpCompat.RegisterLambdaDelegate(type, "Postfix", 0);
        }
    }
}