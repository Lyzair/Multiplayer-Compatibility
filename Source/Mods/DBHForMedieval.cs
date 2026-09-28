using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>DBH For Medieval by EldersignOfficial</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2926675339"/>
    [MpCompatFor("eldersign.dbhformedieval")]
    public class DBHForMedieval
    {
        public DBHForMedieval(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("DBHforMedieval.Designator_AreaPlaceIrrigation");
            var addingMode = AccessTools.FieldRefAccess<bool>(type, "AddingMode");

            MP.RegisterSyncWorker<Designator>((SyncWorker sync, ref Designator designator) =>
            {
                if (sync.isWriting)
                    sync.Write(addingMode(designator));
                else
                    addingMode(designator) = sync.Read<bool>();
            }, type, shouldConstruct: true);
        }
    }
}
