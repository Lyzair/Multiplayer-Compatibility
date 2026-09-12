using System;
using System.Linq;
using System.Runtime.Serialization;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Vanilla Fishing Expanded by Oskar Potocki, Sarg Bjornson</summary>
    /// <see href="https://github.com/Vanilla-Expanded/VanillaFishingExpanded"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1914064942"/>
    /// contribution to Multiplayer Compatibility by Cody Spring
    [MpCompatFor("VanillaExpanded.VCEF")]
    class VanillaFishingExpanded
    {
        private static Type commandType;
        private static AccessTools.FieldRef<object, Map> mapField;
        private static AccessTools.FieldRef<object, Zone> fishingZoneField;

        public VanillaFishingExpanded(ModContentPack mod)
        {
            // RNG fix. JobDriver_Fish only exists in the non-Odyssey build, for the same reason
            // the gizmo block below is guarded - so check for it rather than let PatchingUtilities
            // log "the type does not exist" and "the method does not exist" on every startup of
            // every game that has the DLC.
            if (AccessTools.TypeByName("VCE_Fishing.JobDriver_Fish") != null)
            {
                PatchingUtilities.PatchSystemRandCtor("VCE_Fishing.JobDriver_Fish", false);
                PatchingUtilities.PatchPushPopRand("VCE_Fishing.JobDriver_Fish:SelectFishToCatch");
            }

            // Gizmo (select fish size to catch) - only exists in the non-Odyssey build.
            // LoadFolders.xml swaps in a whole different 1.6Odyssey source tree when the
            // Odyssey DLC is active, where this zone/gizmo system was replaced by Odyssey's
            // own native fishing mechanics - Command_SetFishList/Zone_Fishing/JobDriver_Fish
            // don't exist there at all, so there's nothing to patch for that variant.
            {
                commandType = AccessTools.TypeByName("VCE_Fishing.Command_SetFishList");
                if (commandType != null)
                {
                    mapField = AccessTools.FieldRefAccess<Map>(commandType, "map");
                    fishingZoneField = AccessTools.FieldRefAccess<Zone>(commandType, "zone");

                    MpCompat.RegisterLambdaMethod(commandType, "ProcessInput", Enumerable.Range(0, 3).ToArray());
                    MP.RegisterSyncWorker<Command>(SyncFishingZoneChange, commandType, shouldConstruct: false);

                    MpCompat.RegisterLambdaMethod(AccessTools.TypeByName("VCE_Fishing.Zone_Fishing"), "GetGizmos", 1);
                }
            }
        }

        private static void SyncFishingZoneChange(SyncWorker sync, ref Command command)
        {
            if (sync.isWriting)
            {
                sync.Write(mapField(command));
                sync.Write(fishingZoneField(command));
            }
            else
            {
                command = (Command)FormatterServices.GetUninitializedObject(commandType);
                mapField(command) = sync.Read<Map>();
                fishingZoneField(command) = sync.Read<Zone>();
            }
        }
    }
}
