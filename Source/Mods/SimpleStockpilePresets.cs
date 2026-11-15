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

            // Each preset in ProcessInput's float menu is a lambda closing over `this` only, so the
            // compiler emits it as a parameterless void instance method on the command itself
            // (<ProcessInput>b__N_M). Their ordinals are build-specific: the 1.6 build put two LINQ
            // predicates (static, on <>c) first and the presets at 2..16, the 1.7 build has no LINQ
            // there and numbers the 15 presets 0..14. Select them by shape instead of by ordinal.
            var presets = AccessTools.GetDeclaredMethods(commandType)
                .Where(m => !m.IsStatic && m.ReturnType == typeof(void) && m.GetParameters().Length == 0 &&
                            m.Name.StartsWith("<ProcessInput>b__"))
                .OrderBy(m => int.Parse(m.Name.Substring(m.Name.LastIndexOf('_') + 1)))
                .ToArray();
            if (presets.Length == 0)
            {
                Log.Error("MPCompat :: Simple Stockpile Presets - found no preset lambdas in Command_StorageSettingsPresets.ProcessInput, presets will not be synced");
                return;
            }

            foreach (var preset in presets)
                MP.RegisterSyncMethod(preset).SetContext(SyncContext.MapSelected);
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
