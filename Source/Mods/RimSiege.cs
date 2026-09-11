using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // RimSiege (forti.rimsiege)
    // <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3760658038"/>
    //
    // Root cause: the "pick an executioner" float menu built by GameComponent_SiegeDemands
    // calls StartExecution(int, Pawn, bool) directly from its option delegates, mutating the
    // shared siege-demand state (and the captive's fate) with no sync.
    [MpCompatFor("forti.rimsiege")]
    public class RimSiege
    {
        public RimSiege(ModContentPack mod)
        {
            var gameCompType = AccessTools.TypeByName("RimSiege.GameComponent_SiegeDemands");
            MP.RegisterSyncMethod(AccessTools.Method(gameCompType, "StartExecution"));
        }
    }
}
