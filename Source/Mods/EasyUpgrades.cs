using System;
using System.Runtime.Serialization;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Easy Upgrades by ToyWalrus</summary>
    /// <see href="https://github.com/emipa606/EasyUpgrades"/>
    [MpCompatFor("mlie.easyupgrades")]
    public class EasyUpgrades
    {
        private static Type commandType;
        private static AccessTools.FieldRef<object, Thing> currentThingField;
        private static AccessTools.FieldRef<object, DesignationDef> defField;

        public EasyUpgrades(ModContentPack mod)
        {
            commandType = AccessTools.TypeByName("EasyUpgrades.Command_ModifyThing");
            currentThingField = AccessTools.FieldRefAccess<Thing>(commandType, "CurrentThing");
            defField = AccessTools.FieldRefAccess<DesignationDef>(commandType, "Def");

            // ProcessInput directly adds a Designation - it's not a Designator, so it isn't
            // covered by MP's generic designator sync. Used by both CompUpgrade and CompDowngrade.
            MP.RegisterSyncMethod(AccessTools.Method(commandType, "ProcessInput")).SetContext(SyncContext.MapSelected);
            MP.RegisterSyncWorker<Command>(SyncWorker, commandType);

            // CompIncreaseQuality's Command_Action.action also directly adds a Designation
            var compIncreaseQualityType = AccessTools.TypeByName("EasyUpgrades.CompIncreaseQuality");
            MpCompat.RegisterLambdaDelegate(compIncreaseQualityType, "createCommandForDesignation", 0)
                .SetContext(SyncContext.MapSelected);

            // notifyQualityChanged rolls the up/downgrade outcome with UnityEngine.Random,
            // reached from a job's tickAction/initAction
            PatchingUtilities.PatchUnityRand("EasyUpgrades.JobDriver_IncreaseQuality:notifyQualityChanged");
        }

        private static void SyncWorker(SyncWorker sync, ref Command obj)
        {
            if (sync.isWriting)
            {
                sync.Write(currentThingField(obj));
                sync.Write(defField(obj));
            }
            else
            {
                obj = (Command)FormatterServices.GetUninitializedObject(commandType);
                currentThingField(obj) = sync.Read<Thing>();
                defField(obj) = sync.Read<DesignationDef>();
            }
        }
    }
}
