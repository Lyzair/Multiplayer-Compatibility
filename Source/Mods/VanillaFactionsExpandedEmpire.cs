using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Vanilla Factions Expanded - Empire (OskarPotocki.VFE.Empire)
    //
    // Three ritual LordJobs (Rituals/LordJob/LordJob_Parade.cs, LordJob_ArtExhibit.cs,
    // LordJob_GrandBall.cs) share the exact same GetPawnGizmos(Pawn p) shape, each yielding
    // two Command_Actions for a participating player-faction pawn:
    //   - "Leave" - action calls `lord.Notify_PawnLost(p, PawnLostCondition.ForcedByPlayerAction)`
    //     directly, removing the pawn from the ritual Lord's pawn set (Scribe-saved LordJob
    //     state) - unsynced.
    //   - "Cancel [ritual]" - action opens a Dialog_MessageBox confirmation whose own confirm
    //     callback calls StopParade/StopExhibit/StopDance(signal) directly, ending the whole
    //     ritual for every participant - also unsynced. The dialog-open itself is safe/
    //     client-local; only the nested confirm callback mutates state.
    // No MP.RegisterSyncMethod anywhere in the mod for any of these.
    //
    // Ordinals confirmed via `ilspycmd -il` against 
    // 1.6/Assemblies/VFEEmpire.dll: all three GetPawnGizmos methods compile to a single
    // DisplayClass with three sibling lambdas (the compiler flattens the Dialog_MessageBox's
    // nested confirm callback into a sibling of the enclosing method, same shape as
    // AnimalsAtWorkHerding's nested Dialog_Slider callback) -
    //   b__0 = "Leave".action (Notify_PawnLost) - the real mutation, register directly
    //   b__1 = "Cancel".action (opens Dialog_MessageBox) - client-local, do NOT register
    //   b__2 = the dialog's confirm callback (StopParade/StopExhibit/StopDance) - the real
    //          mutation, register directly
    // All three close over the enclosing method's `p`/`lord` locals - RegisterLambdaDelegate.
    [MpCompatFor("OskarPotocki.VFE.Empire")]
    public class VanillaFactionsExpandedEmpire
    {
        public VanillaFactionsExpandedEmpire(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            PatchRitual("VFEEmpire.LordJob_Parade");
            PatchRitual("VFEEmpire.LordJob_ArtExhibit");
            PatchRitual("VFEEmpire.LordJob_GrandBall");
        }

        private static void PatchRitual(string typeName)
        {
            var type = AccessTools.TypeByName(typeName);
            if (type == null)
            {
                Log.Warning($"MPCompat :: VanillaFactionsExpandedEmpire - could not find type {typeName}, skipping");
                return;
            }

            MpCompat.RegisterLambdaDelegate(type, "GetPawnGizmos", 0, 2);
        }
    }
}
