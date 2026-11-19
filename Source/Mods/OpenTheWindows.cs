using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Windows by jptrrs</summary>
    /// <see href="https://github.com/jptrrs/OpenTheWindows"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1971860929"/>
    [MpCompatFor("JPT.OpenTheWindows")]
    internal class Windows
    {
        private static FastInvokeHandler setScanLinesMethod;
        private static AccessTools.FieldRef<object, bool> isFacingSetField;
        private static AccessTools.FieldRef<object, bool> needsUpdateField;

        public Windows(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("OpenTheWindows.Building_Window");
            MpCompat.RegisterLambdaMethod(type, "GetGizmos", 1, 3, 5);

            // Single-cell windows take their rotation from vanilla Building_Door.DoorPreDraw, which sets Rotation from
            // the adjacent walls while drawing; Building_Window.DrawAt then rebuilds its scan lines and clears its
            // facing when that changed. Drawing only happens on a peer looking at the window (on that map, inside
            // the camera view), and Tick/CastLight read Rotation, scan lines and facing to light cells (GlowGrid:
            // plant growth, light mood). In MP the rotation is updated from Tick instead, and the draw path may not
            // change it.
            setScanLinesMethod = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(type, "SetScanLines"));
            isFacingSetField = AccessTools.FieldRefAccess<bool>(type, "isFacingSet");
            needsUpdateField = AccessTools.FieldRefAccess<bool>(type, "needsUpdate");
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, "Tick"),
                prefix: new HarmonyMethod(typeof(Windows), nameof(PreTick)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, "DrawAt"),
                prefix: new HarmonyMethod(typeof(Windows), nameof(PreDrawAt)),
                finalizer: new HarmonyMethod(typeof(Windows), nameof(FinalizeDrawAt)));

            type = AccessTools.TypeByName("OpenTheWindows.CompWindow");
            MpCompat.RegisterLambdaMethod(type, "CompGetGizmosExtra", 1);
        }

        private static void PreTick(Building_Door __instance)
        {
            if (!MP.IsInMultiplayer || !__instance.Spawned || __instance.def.size != IntVec2.One)
                return;

            var rotation = DoorUtility.DoorRotationAt(__instance.Position, __instance.Map, __instance.def.building.preferConnectingToFences);
            if (rotation == __instance.Rotation)
                return;

            __instance.Rotation = rotation;
            setScanLinesMethod(__instance);
            isFacingSetField(__instance) = false;
            needsUpdateField(__instance) = true;
        }

        private static void PreDrawAt(Building_Door __instance, out bool __state)
        {
            __state = MP.IsInMultiplayer && !__instance.debugRotLocked;
            if (__state)
                __instance.debugRotLocked = true;
        }

        private static void FinalizeDrawAt(Building_Door __instance, bool __state)
        {
            if (__state)
                __instance.debugRotLocked = false;
        }
    }
}
