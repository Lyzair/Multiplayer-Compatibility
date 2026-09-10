using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Do The Rituals Yourselves by Woolyung</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3511385838"/>
    /// <see href="https://github.com/Woolyung/DoTheRitualsYourselves"/>
    [MpCompatFor("Woolyung.DoTheRitualsYourselves")]
    public class DoTheRitualsYourselves
    {
        public DoTheRitualsYourselves(ModContentPack mod)
        {
            var methods = new[]
            {
                "DoTheRitualsYourselves.WorldComponents.WorldComponent_AutoRituals:WorldComponentTick",
                "DoTheRitualsYourselves.Extra.RitualExtraData:ExposeData",
            };
            PatchingUtilities.PatchUnityRand(methods);
        }
    }
}
