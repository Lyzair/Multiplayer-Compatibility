using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Perspective: Paths (unlisted) by Owlchemist</summary>
    [MpCompatFor("owlchemist.perspectivepaths")]
    public class PerspectivePaths
    {
        private static AccessTools.FieldRef<Designator, string> areaLabelField;
        private static ConstructorInfo areaInvertEdgesConstructor;

        public PerspectivePaths(ModContentPack mod)
        {
            var designatorPpType = AccessTools.TypeByName("PerspectivePaths.Designator_PP");
            areaLabelField = AccessTools.FieldRefAccess<Designator, string>(AccessTools.Field(designatorPpType, "areaLabel"));

            var areaInvertEdgesType = AccessTools.TypeByName("PerspectivePaths.Area_InvertEdges");
            areaInvertEdgesConstructor = AccessTools.Constructor(areaInvertEdgesType, new[] { typeof(AreaManager), typeof(string) });

            MP.RegisterSyncMethod(typeof(PerspectivePaths), nameof(SyncedCreateArea));

            MpCompat.harmony.Patch(AccessTools.Method(designatorPpType, "ProcessInput"),
                prefix: new HarmonyMethod(typeof(PerspectivePaths), nameof(ProcessInputPrefix)));
        }

        // Designator_PP.ProcessInput creates its backing Area directly on first use instead of
        // going through the designator's own (synced) DesignateSingleCell, so other clients never
        // get the Area and later fail to resolve it when the synced designation replays.
        private static bool ProcessInputPrefix(Designator __instance)
        {
            var map = __instance.Map;
            var areaLabel = areaLabelField(__instance);

            if (map.areaManager.GetLabeled(areaLabel) != null)
                return true;

            SyncedCreateArea(map, areaLabel);
            return false;
        }

        private static void SyncedCreateArea(Map map, string areaLabel)
        {
            if (map.areaManager.GetLabeled(areaLabel) != null)
                return;

            var area = (Area)areaInvertEdgesConstructor.Invoke(new object[] { map.areaManager, areaLabel });
            map.areaManager.areas.Add(area);
        }
    }
}
