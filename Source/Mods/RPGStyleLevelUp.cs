using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>RPG Style Level Up Mod by flashpoint55</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1995668415"/>
    /// <remarks>
    /// The level tab's columns edit the pawn's PawnLvComp straight from PawnColumnWorker.DoCell: the stat columns'
    /// distribute buttons move stat points into STR/DEX/AGL/CON/INT/CHA (1, 10 or 100 with shift/ctrl, back with
    /// alt), their checkboxes pick the auto-distribute stat (*auto flags, the others cleared), and in god mode the
    /// level column rerolls the stats and the stat-point column adds points. All of it is saved and feeds the
    /// mod's StatParts and capacity workers (work speed, aiming, carrying, ...), and it ran on the clicking peer only
    /// (MP_Modlist: "client changing stats causes instant desync"; sync-lint proof ui-state). Every column's DoCell
    /// is now watched with sync fields on the drawn pawn's comp, so a click is reverted locally and its result sent
    /// as synced field values.
    /// Static carry: PawnLvComp.PostSpawnSetup (first spawn, level == -1) walks the static piindex cursor through the
    /// pi digit table for the stat roll and reuses the static FP_RSLUM_LvAv average-level cache. Both live outside the
    /// save, so after a join (the reload) the host has advanced/cached values and the client starts at 0 / -1: the next
    /// pawn or animal spawned got different stats per peer. Under MP the cursor is derived from the pawn's thingIDNumber
    /// and LvAv is recomputed from the (synced) colonist levels, before each first-spawn roll.
    /// </remarks>
    [MpCompatFor("FLASHPOINT55.RPGStyleLevelUpMod")]
    public class RPGStyleLevelUp
    {
        private static ISyncField[] lvFields;
        private static System.Type lvCompType;
        private static FieldInfo levelField;
        private static FieldInfo piindexField;
        private static FieldInfo lvAvField;

        public RPGStyleLevelUp(ModContentPack mod)
        {
            lvCompType = AccessTools.TypeByName("FP_RSLUM.PawnLvComp");
            if (lvCompType == null)
            {
                Log.Warning("MPCompat :: RPG Style Level Up - could not find type FP_RSLUM.PawnLvComp, the level tab is not synced");
                return;
            }

            lvFields = new[]
            {
                MP.RegisterSyncField(lvCompType, "StatPoint"),
                MP.RegisterSyncField(lvCompType, "STR"),
                MP.RegisterSyncField(lvCompType, "DEX"),
                MP.RegisterSyncField(lvCompType, "AGL"),
                MP.RegisterSyncField(lvCompType, "CON"),
                MP.RegisterSyncField(lvCompType, "INT"),
                MP.RegisterSyncField(lvCompType, "CHA"),
                MP.RegisterSyncField(lvCompType, "STRauto"),
                MP.RegisterSyncField(lvCompType, "DEXauto"),
                MP.RegisterSyncField(lvCompType, "AGLauto"),
                MP.RegisterSyncField(lvCompType, "CONauto"),
                MP.RegisterSyncField(lvCompType, "INTauto"),
                MP.RegisterSyncField(lvCompType, "CHAauto"),
            };

            levelField = AccessTools.Field(lvCompType, "level");
            var settingType = AccessTools.TypeByName("FP_RSLUM.FP_RSLUM_setting");
            piindexField = settingType == null ? null : AccessTools.Field(settingType, "piindex");
            lvAvField = settingType == null ? null : AccessTools.Field(settingType, "FP_RSLUM_LvAv");
            var spawnSetup = AccessTools.DeclaredMethod(lvCompType, "PostSpawnSetup");
            if (spawnSetup == null || levelField == null || piindexField == null || lvAvField == null)
                Log.Warning("MPCompat :: RPG Style Level Up - could not find PostSpawnSetup/level/piindex/FP_RSLUM_LvAv, first-spawn stat rolls can differ between peers");
            else
                MpCompat.harmony.Patch(spawnSetup, prefix: new HarmonyMethod(typeof(RPGStyleLevelUp), nameof(PreSpawnSetup)));

            var prefix = new HarmonyMethod(typeof(RPGStyleLevelUp), nameof(PreDoCell));
            var finalizer = new HarmonyMethod(typeof(RPGStyleLevelUp), nameof(FinalizeDoCell));
            foreach (var method in new[]
                     {
                         AccessTools.DeclaredMethod("FP_RSLUM.PawnColumnWorker_STR:DoCell"),
                         AccessTools.DeclaredMethod("FP_RSLUM.PawnColumnWorker_DEX:DoCell"),
                         AccessTools.DeclaredMethod("FP_RSLUM.PawnColumnWorker_AGL:DoCell"),
                         AccessTools.DeclaredMethod("FP_RSLUM.PawnColumnWorker_CON:DoCell"),
                         AccessTools.DeclaredMethod("FP_RSLUM.PawnColumnWorker_INT:DoCell"),
                         AccessTools.DeclaredMethod("FP_RSLUM.PawnColumnWorker_CHA:DoCell"),
                         AccessTools.DeclaredMethod("FP_RSLUM.PawnColumnWorker_Level:DoCell"),
                         AccessTools.DeclaredMethod("FP_RSLUM.PawnColumnWorker_StatPoint:DoCell"),
                     })
            {
                if (method == null)
                {
                    Log.Warning("MPCompat :: RPG Style Level Up - could not find a level tab column's DoCell, its buttons are not synced");
                    continue;
                }

                MpCompat.harmony.Patch(method, prefix: prefix, finalizer: finalizer);
            }
        }

        private static void PreSpawnSetup(ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || __instance.parent == null || (int)levelField.GetValue(__instance) != -1)
                return;

            // pawn ids are deterministic across peers; the digit table is 1000 long
            piindexField.SetValue(null, (__instance.parent.thingIDNumber * 7 & int.MaxValue) % 1000);
            lvAvField.SetValue(null, -1);
        }

        private static void PreDoCell(Pawn pawn, ref bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || pawn == null)
                return;

            var comp = pawn.AllComps?.FirstOrDefault(c => lvCompType.IsInstanceOfType(c));
            if (comp == null)
                return;

            MP.WatchBegin();
            foreach (var field in lvFields)
                field.Watch(comp);
            __state = true;
        }

        private static void FinalizeDoCell(bool __state)
        {
            if (__state)
                MP.WatchEnd();
        }
    }
}
