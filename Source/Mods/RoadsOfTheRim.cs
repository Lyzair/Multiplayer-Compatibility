using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Roads of the Rim (Continued) (Mlie.RoadsOfTheRim)
    // <see href="https://github.com/emipa606/RoadsOfTheRim"/>
    //
    // Root cause: Caravan_GetGizmos (a Harmony postfix on Caravan.GetGizmos, in
    // HarmonyPatches/Caravan_GetGizmos.cs) adds "Work on Site"/"Stop working on Site" gizmos via
    // RoadsOfTheRim.WorkOnSite/StopWorkingOnSite (RoadsOfTheRim.cs). Both gizmos' Command_Action
    // delegates call WorldObjectComp_Caravan.StartWorking()/StopWorking() directly - real,
    // parameterless bound instance methods with no MP.RegisterSyncMethod anywhere in the mod.
    // StartWorking() stops the caravan's pathing and flips currentlyWorkingOnSite (a Scribe-saved
    // bool read every tick by WorldObjectComp_ConstructionSite.CompTick to apply work progress),
    // so only the clicking client's caravan actually starts contributing work - every other
    // client's world state diverges as soon as construction progress differs. Matches the audit's
    // "Building a road segment causes a desync. Try building without another player present."
    //
    // Fix: register both methods directly (real bound methods, no lambda involved) so all clients
    // execute the same start/stop transition when any single client clicks the gizmo.
    [MpCompatFor("Mlie.RoadsOfTheRim")]
    public class RoadsOfTheRim
    {
        public RoadsOfTheRim(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("RoadsOfTheRim.WorldObjectComp_Caravan");
            if (type == null)
            {
                Log.Warning("MPCompat :: RoadsOfTheRim - could not find type RoadsOfTheRim.WorldObjectComp_Caravan, skipping");
                return;
            }

            MP.RegisterSyncMethod(type, "StartWorking");
            MP.RegisterSyncMethod(type, "StopWorking");
        }
    }
}
