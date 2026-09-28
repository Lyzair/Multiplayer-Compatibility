using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>[777] Favourites! by XeoNovaDan</summary>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2883755766"/>
[MpCompatFor("XeoNovaDan.RimworldFavourites")]
public class RimworldFavourites
{
    public RimworldFavourites(ModContentPack mod)
    {
        var type = AccessTools.TypeByName("RimworldFavourites.CompFavouritable");
        if (type == null)
        {
            Log.Warning("MPCompat :: [777] Favourites! - could not find type RimworldFavourites.CompFavouritable, skipping");
            return;
        }

        // The Favourite/Junk gizmos and the right-click colour menu all end in these four
        // setters. Favourited/Junk feed the Favourited/Junk special thing filters (stockpiles,
        // bills), so they are simulation state, not cosmetics.
        foreach (var property in new[] { "Favourited", "Junk", "StarColour", "BinColour" })
        {
            var setter = AccessTools.DeclaredPropertySetter(type, property);
            if (setter == null)
                Log.Warning($"MPCompat :: [777] Favourites! - could not find setter for CompFavouritable.{property}");
            else
                MP.RegisterSyncMethod(setter);
        }
    }
}
