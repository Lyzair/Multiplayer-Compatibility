using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Misc. Training by HaploX1</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=717575199"/>
    [MpCompatFor("Haplo.Miscellaneous.Training")]
    class MiscTraining
    {
        public MiscTraining(ModContentPack mod)
        {
            PatchingUtilities.PatchPushPopRand("TrainingFacility.JobDriver_Archery:ShootArrow");

            // Gizmos write saved building state directly (and the home area under the building).
            // Martial arts target: repair toggle (0)
            MpCompat.RegisterLambdaMethod("TrainingFacility.Building_MartialArtsTarget", "GetGizmos", 0);
            // Shooting range: repair toggle (0), auto-rearm toggle (2)
            MpCompat.RegisterLambdaMethod("TrainingFacility.Building_ShootingRange", "GetGizmos", 0, 2);
        }
    }
}