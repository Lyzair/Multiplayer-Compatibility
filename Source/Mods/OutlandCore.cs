using System.Collections.Generic;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Outland - Core by Neronix17</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2755501685"/>
    [MpCompatFor("neronix17.outland.core")]
    public class OutlandCore
    {
        public OutlandCore(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(LatePatch);
        }

        private static void LatePatch()
        {
            // Building_TrapRoofCollapse.GetGizmos: two Command_Toggle pairs (isActive, toggleAction); the toggleAction
            // lambdas flip the saved allowedToSpring / collapseAdjacent on the clicking peer only, and the trap's
            // spring logic reads them. b__15_0 and _2 are the isActive getters.
            var type = AccessTools.TypeByName("Outland.Building_TrapRoofCollapse");
            MpCompat.RegisterLambdaMethod(type, nameof(Thing.GetGizmos), MethodType.Enumerator, 1, 3);
        }
    }
}
