using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Semi Random Research (Unofficial) (CaptainMuscles.SemiRandomResearch.unofficial)
    // <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2879094186"/>
    //
    // Root cause: MainTabWindow_NextResearch.DoWindowContents draws the "auto research"
    // checkbox straight onto ResearchTracker.autoResearch (a WorldComponent field), and the
    // reroll button calls ResearchTracker.Reroll(int) directly - both bypass MP entirely, so
    // one client's click never reaches the others and the shared ResearchTracker state (which
    // itself draws from Rand via RandomElement/InRandomOrder) drifts apart.
    [MpCompatFor("CaptainMuscles.SemiRandomResearch.unofficial")]
    public class SemiRandomResearchUnofficial
    {
        private static ISyncField autoResearchField;
        private static System.Type researchTrackerType;

        public SemiRandomResearchUnofficial(ModContentPack mod)
        {
            researchTrackerType = AccessTools.TypeByName("CM_Semi_Random_Research.ResearchTracker");
            autoResearchField = MP.RegisterSyncField(AccessTools.Field(researchTrackerType, "autoResearch"));

            MP.RegisterSyncMethod(researchTrackerType, "Reroll");

            var mainTabWindowType = AccessTools.TypeByName("CM_Semi_Random_Research.MainTabWindow_NextResearch");
            MpCompat.harmony.Patch(AccessTools.Method(mainTabWindowType, "DoWindowContents"),
                prefix: new HarmonyMethod(typeof(SemiRandomResearchUnofficial), nameof(PreDoWindowContents)),
                postfix: new HarmonyMethod(typeof(SemiRandomResearchUnofficial), nameof(PostDoWindowContents)));
        }

        private static void PreDoWindowContents()
        {
            if (!MP.IsInMultiplayer)
                return;

            var researchTracker = Current.Game.World.GetComponent(researchTrackerType);
            if (researchTracker == null)
                return;

            MP.WatchBegin();
            autoResearchField.Watch(researchTracker);
        }

        private static void PostDoWindowContents()
        {
            if (MP.IsInMultiplayer)
                MP.WatchEnd();
        }
    }
}
