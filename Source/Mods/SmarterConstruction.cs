using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Smarter Construction by Hultis</summary>
    /// <see href="https://github.com/dhultgren/rimworld-smarter-construction"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2202185773"/>
    [MpCompatFor("dhultgren.smarterconstruction")]
    class SmarterConstruction
    {
        // Patch_WorkGiver_Scanner_GetPriority (unchanged: still a static field)
        private static AccessTools.FieldRef<IDictionary> workGiverScannerCacheField;
        // EncloseThingsCache and PawnPositionCache used to be static/global caches reachable
        // through a single field ref each; both are now per-Map MapComponents instead, so
        // their cache fields have to be cleared per map via reflection rather than one
        // static FieldRef.
        private static Type encloseThingsCacheType;
        private static FieldInfo encloseThingsCacheField;
        private static Type pawnPositionCacheType;
        private static FieldInfo positionsCacheField;
        private static FieldInfo lastPositionsCacheCleanupField;
        // WorkGiver_ConstructFinishFrames_JobOnThing (unchanged: still a static field)
        private static AccessTools.FieldRef<int> constructFinishFrameCurrentTickField;

        public SmarterConstruction(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("SmarterConstruction.Patches.Patch_WorkGiver_Scanner_GetPriority");

            // RNG
            {
                var field = AccessTools.Field(type, "random");

                field.SetValue(null, PatchingUtilities.RandRedirector.Instance);
            }

            // Cache
            {
                workGiverScannerCacheField = AccessTools.StaticFieldRefAccess<IDictionary>(AccessTools.DeclaredField(type, "cache"));

                encloseThingsCacheType = AccessTools.TypeByName("SmarterConstruction.Core.EncloseThingsCache");
                encloseThingsCacheField = AccessTools.DeclaredField(encloseThingsCacheType, "_cache");

                pawnPositionCacheType = AccessTools.TypeByName("SmarterConstruction.Core.PawnPositionCache");
                positionsCacheField = AccessTools.DeclaredField(pawnPositionCacheType, "_positionCache");
                lastPositionsCacheCleanupField = AccessTools.DeclaredField(pawnPositionCacheType, "_lastCacheCleanup");

                constructFinishFrameCurrentTickField = AccessTools.StaticFieldRefAccess<int>(
                    AccessTools.DeclaredField("SmarterConstruction.Patches.WorkGiver_ConstructFinishFrames_JobOnThing:currentTick"));

                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(GameComponentUtility), nameof(GameComponentUtility.FinalizeInit)),
                    postfix: new HarmonyMethod(typeof(SmarterConstruction), nameof(ClearCache)));
            }
        }

        private static void ClearCache()
        {
            workGiverScannerCacheField().Clear();

            foreach (var map in Find.Maps)
            {
                var encloseComp = map.GetComponent(encloseThingsCacheType);
                if (encloseComp != null)
                    ((IDictionary)encloseThingsCacheField.GetValue(encloseComp)).Clear();

                var positionComp = map.GetComponent(pawnPositionCacheType);
                if (positionComp != null)
                {
                    ((IDictionary)positionsCacheField.GetValue(positionComp)).Clear();
                    // Reset the last cleanup tick field, as if we load an older save - it'll have to wait until the previously assigned tick to cleanup.
                    lastPositionsCacheCleanupField.SetValue(positionComp, 0);
                }
            }

            // Small chance it could cause issues when the loaded game is on the same tick as the tick stored by this field
            constructFinishFrameCurrentTickField() = -1;
            // Since we set the current tick to -1 (as opposed to 0), there's no chance unless something
            // is very wrong for `thingsUpdatedThisTick` field to be valid and kept by the mod. No need to clean it.
        }
    }
}
