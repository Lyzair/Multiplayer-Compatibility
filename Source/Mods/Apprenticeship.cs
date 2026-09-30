using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Apprenticeship by Xeneo</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3730403177"/>
    [MpCompatFor("Xeneo.Apprentices")]
    public class Apprenticeship
    {
        public Apprenticeship(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("Apprenticeship.WorldComponent_Apprenticeships");
            MP.RegisterSyncMethod(type, "SetMentor");
        }
    }
}
