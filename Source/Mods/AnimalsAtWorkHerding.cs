using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Animals at Work - Herding Dogs by royaltea</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3766198296"/>
    [MpCompatFor("royaltea.animalsatwork.herding")]
    public class AnimalsAtWorkHerding
    {
        public AnimalsAtWorkHerding(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("AnimalsAtWork.Herding.CompChienDeGarde");
            if (type == null)
            {
                Log.Warning("MPCompat :: AnimalsAtWorkHerding - could not find type AnimalsAtWork.Herding.CompChienDeGarde, skipping");
                return;
            }

            // CompGetGizmosExtra lambdas (all on the comp itself, capturing only `this`):
            // 1 = pasture-mode toggle (flips isPasture),
            // 4 = the radius Dialog_Slider's Action<int> callback (writes radius).
            // 0 (isActive), 2 (opens the dialog) and 3 (slider label) change nothing.
            MpCompat.RegisterLambdaMethod(type, "CompGetGizmosExtra", MethodType.Normal, 1, 4);

            // The dog-assignment float menu (OpenMenu): its per-dog options call Add/Remove,
            // and ordinal 0 is the "remove all" option, which clears the dog list.
            MP.RegisterSyncMethod(type, "Add");
            MP.RegisterSyncMethod(type, "Remove");
            MpCompat.RegisterLambdaMethod(type, "OpenMenu", 0);

            // PurgeDogs drops unfit dogs from the saved list. MapComponent_Bergerie runs it every
            // 250 ticks, but the gizmos and the inspect string also call it, which would prune the
            // list on the viewing client only.
            PatchingUtilities.PatchCancelInInterface("AnimalsAtWork.Herding.CompChienDeGarde:PurgeDogs");
        }
    }
}
