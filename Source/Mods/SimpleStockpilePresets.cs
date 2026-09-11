using System;
using System.Linq;
using System.Runtime.Serialization;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Simple Stockpile Presets (Continued) by Mlie</summary>
    /// <see href="https://github.com/emipa606/SimpleStockpilePresets"/>
    [MpCompatFor("mlie.simplestockpilepresets")]
    public class SimpleStockpilePresets
    {
        private static Type commandType;
        private static AccessTools.FieldRef<object, ThingFilter> filterField;

        public SimpleStockpilePresets(ModContentPack mod)
        {
            commandType = AccessTools.TypeByName("SimpleStockpilePresets.Command_StorageSettingsPresets");
            filterField = AccessTools.FieldRefAccess<ThingFilter>(commandType, "filter");

            // ProcessInput's first 2 lambdas (0, 1) are the "EggsFertilized"/"MedicineHerbal" LINQ
            // lookups, not gizmo actions. The 15 preset picks start at lambda 2: GeneralFreezer(2),
            // FreezerNoMeals(3), Meals(4), GeneralStorage(5), GeneralMedical(6), Drugs(7),
            // MaterialsOutside(8), Materials(9), VariousOthers(10), Shells(11), Weapons(12),
            // CleanApparel(13), TaintedApparel(14), Chunks(15), Rotting(16)
            MpCompat.RegisterLambdaMethod(commandType, "ProcessInput", 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16)
                .SetContext(SyncContext.MapSelected);
            MP.RegisterSyncWorker<Command>(SyncWorker, commandType);
        }

        private static void SyncWorker(SyncWorker sync, ref Command obj)
        {
            if (sync.isWriting)
            {
                var filter = filterField(obj);
                var zone = Find.Maps.SelectMany(m => m.zoneManager.AllZones).OfType<Zone_Stockpile>()
                    .FirstOrDefault(z => z.settings.filter == filter);
                sync.Write(zone);
            }
            else
            {
                var zone = sync.Read<Zone_Stockpile>();
                obj = (Command)FormatterServices.GetUninitializedObject(commandType);
                filterField(obj) = zone.settings.filter;
            }
        }
    }
}
