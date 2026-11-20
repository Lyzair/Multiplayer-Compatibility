using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // NANAME Walls (OELS.NanameWalls)
    // <see href="https://github.com/emipa606/NANAMEWalls"/>
    //
    // Root cause: Designator_ConvertToNaname/Designator_ConvertToOriginal add designations
    // (which MP syncs), but when the job driver executes, JobDriver_ReconstructBase.FinishedRemoving()
    // calls ThingConvertUtility.ConvertThingWithDef - which destroys the original wall and spawns
    // a replacement building directly. Only the host's map sees this conversion; clients keep the
    // old wall, causing an immediate desync. The audit notes "Any attempt to use diagonal walls
    // immediately throws errors and desyncs."
    //
    // Fix: Register ThingConvertUtility.ConvertThingWithDef as a synced method so the wall
    // conversion happens on all clients simultaneously when triggered by any single client.
    // MP auto-handles the Thing argument serialization (Thing is a known syncable type).
    [MpCompatFor("OELS.NanameWalls")]
    public class NANAMEWalls
    {
        public NANAMEWalls(ModContentPack mod)
        {
            var convertMethod = AccessTools.Method("NanameWalls.ThingConvertUtility:ConvertThingWithDef",
                new[] { typeof(Thing), typeof(ThingDef) });
            if (convertMethod == null)
            {
                Log.Warning("MPCompat :: NANAMEWalls - could not find ThingConvertUtility.ConvertThingWithDef, skipping");
                return;
            }

            // Register the conversion method as synced. MP auto-handles the Thing argument
            // serialization since Thing is a known syncable type (it has an Id and Scribe support).
            MP.RegisterSyncMethod(convertMethod);

            // CompNanameWall's "force dent roofed" gizmo flips the saved dentRoofed flag on the clicking peer only;
            // the wall mesh (Graphic_LinkedDiagonal) reads it, so the other peers kept drawing the old wall shape
            // and saved the old value (sync-lint ISSUES #523). Lambda 1 is the toggleAction (0 = isActive; 2 = god-mode
            // settings dialog and 4 = mesh refresh stay local).
            var compType = AccessTools.TypeByName("NanameWalls.CompNanameWall");
            if (compType == null)
                Log.Warning("MPCompat :: NANAMEWalls - could not find CompNanameWall, force-dent toggle not synced");
            else
                MpCompat.RegisterLambdaMethod(compType, "CompGetGizmosExtra", 1);
        }
    }
}
