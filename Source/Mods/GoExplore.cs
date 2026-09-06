using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Let's Go Explore (Albion.GoExplore)
    //
    // Building_AncientStorageUnitLGE (Source/DoingTynansWork/BuildingClass.cs) subclasses
    // Building_Casket and overrides EjectContents() with its own body (drops the inner
    // container's contents, plays a sound), bound directly via
    // `eject.action = new Action(this.EjectContents)`.
    //
    // Multiplayer core already registers `SyncMethod.Register(typeof(Building_Casket),
    // nameof(Building_Casket.EjectContents))` - but that Harmony patch targets the
    // MethodInfo declared on Building_Casket specifically. Building_AncientStorageUnitLGE's
    // `override void EjectContents()` is a distinct MethodInfo (a new vtable slot
    // implementation), so calls bound to it - like this gizmo's delegate - bypass MP's
    // existing patch entirely and never reach the synced path. A desync-shaped gap despite
    // the base method already having "official" coverage.
    [MpCompatFor("Albion.GoExplore")]
    public class GoExplore
    {
        public GoExplore(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("LetsGoExplore.Building_AncientStorageUnitLGE");
            if (type == null)
            {
                Log.Warning("MPCompat :: GoExplore - could not find type LetsGoExplore.Building_AncientStorageUnitLGE, skipping");
                return;
            }

            MP.RegisterSyncMethod(type, "EjectContents");
        }
    }
}
