using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Meals On Wheels - Continued by MemeGoddess</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3538082807"/>
    /// FoodGrabbing.Postfix (on FoodUtility.TryFindBestFoodSourceFor) drops a meal out of a player shuttle
    /// (ThingOwner.TryDrop) while it only looks for food. The interface asks the same question every frame
    /// (Alert_RoyalNoAcceptableFood, float menus), so the peer drawing it spawned the meal on the map alone.
    /// The postfix is skipped in the interface; simulation (job search) runs it on every peer.
    [MpCompatFor("memegoddess.mealsonwheels")]
    public class MealsOnWheels
    {
        public MealsOnWheels(ModContentPack mod)
            => PatchingUtilities.PatchCancelInInterface("Meals_On_Wheels.FoodGrabbing:Postfix");
    }
}
