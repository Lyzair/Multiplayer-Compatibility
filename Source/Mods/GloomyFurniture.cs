using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    // Gloomylynx's Furniture (Solaris.FurnitureBase)
    //
    // Building_GloomyWardrobe.GetGizmos (1.6/Source/GloomyWardrobe.cs) yields an
    // "Auto-wear from wardrobe" Command_Toggle whose toggleAction flips
    // `allowAutoWearFromWardrobe` directly (Scribe-saved) and calls
    // `MapHeld.listerHaulables.RecalculateAllInHaulSource(this)`. The field backs
    // `IApparelSource.ApparelSourceEnabled`, which the mod's auto-wear job logic reads to
    // decide whether pawns can pull apparel from this wardrobe - gameplay-affecting, not
    // cosmetic. No MP.RegisterSyncMethod anywhere in the mod.
    //
    // The toggleAction lambda references only instance state (this.allowAutoWearFromWardrobe,
    // this.MapHeld) - no captured locals - compiles as a private instance method with no
    // display class. The object initializer's non-mutating `isActive` lambda is ordinal 0;
    // toggleAction is ordinal 1.
    //
    // ITab_ContentsGloomyWardrobe.DoRow's eject button (round 2026-11-18 b06, sync-lint ui-sim-call) picks a random
    // walkable cell next to the wardrobe and TryDrops the apparel, then forbids it - inline in the GUI code, on the
    // clicking peer only. A transpiler routes the button through EjectButton: in Multiplayer a click sends
    // SyncedEject(wardrobe, apparel), which does the same on every peer, and reports "not clicked" to the tab.
    //
    // Building_GloomyWardrobe.BeautyOffset caches the contents' beauty in `cachedBeauty` (-1 = unset, reset only when an
    // item is added or removed), and the value depends on whether the room is outdoors when it is first computed. The
    // stat/overlay UI reads the getter on the viewing peer, so a first read from the interface fixes the cache at a
    // different moment than on the other peers (realfix tail-a, ISSUES #566). In the interface an unset cache is
    // computed without storing it.
    [MpCompatFor("Solaris.FurnitureBase")]
    public class GloomyFurniture
    {
        public GloomyFurniture(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("Gloomylynx.Building_GloomyWardrobe");
            if (type == null)
            {
                Log.Warning("MPCompat :: GloomyFurniture - could not find type Gloomylynx.Building_GloomyWardrobe, skipping");
                return;
            }

            MpCompat.RegisterLambdaMethod(type, "GetGizmos", 1);

            var beautyGetter = AccessTools.DeclaredPropertyGetter(type, "BeautyOffset");
            var cachedBeauty = AccessTools.DeclaredField(type, "cachedBeauty");
            heldApparelGetter = AccessTools.DeclaredPropertyGetter(type, "HeldApparel");
            if (beautyGetter != null && cachedBeauty != null && heldApparelGetter != null)
            {
                cachedBeautyField = cachedBeauty;
                MpCompat.harmony.Patch(beautyGetter, prefix: new HarmonyMethod(typeof(GloomyFurniture), nameof(PreBeautyOffset)));
            }
            else
                Log.Warning("MPCompat :: GloomyFurniture - could not find BeautyOffset/cachedBeauty/HeldApparel, the beauty cache stays per-peer");

            var tab = AccessTools.TypeByName("Gloomylynx.ITab_ContentsGloomyWardrobe");
            var doRow = tab == null ? null : AccessTools.DeclaredMethod(tab, "DoRow");
            wardrobeGetter = tab == null ? null : AccessTools.DeclaredPropertyGetter(tab, "Wardrobe");
            if (doRow == null || wardrobeGetter == null)
            {
                Log.Warning("MPCompat :: GloomyFurniture - could not find ITab_ContentsGloomyWardrobe.DoRow/Wardrobe, wardrobe ejects will not be synced");
                return;
            }

            MP.RegisterSyncMethod(typeof(GloomyFurniture), nameof(SyncedEject)).CancelIfAnyArgNull();
            MpCompat.harmony.Patch(doRow, transpiler: new HarmonyMethod(typeof(GloomyFurniture), nameof(TranspileDoRow)));
        }

        private static MethodInfo wardrobeGetter;
        private static MethodInfo heldApparelGetter;
        private static FieldInfo cachedBeautyField;

        private static bool PreBeautyOffset(Thing __instance, ref float __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || (float)cachedBeautyField.GetValue(__instance) >= 0f)
                return true;

            var held = heldApparelGetter.Invoke(__instance, []) as IReadOnlyList<Apparel>;
            var outdoors = __instance.GetRoom(RegionType.Set_All)?.PsychologicallyOutdoors ?? false;
            var beauty = 0f;
            if (held != null)
                foreach (var apparel in held)
                    beauty += apparel.GetBeauty(outdoors);
            __result = beauty - 0.001f;
            return false;
        }

        private static IEnumerable<CodeInstruction> TranspileDoRow(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var target = AccessTools.DeclaredMethod(typeof(Widgets), nameof(Widgets.ButtonImage),
                [typeof(Rect), typeof(Texture2D), typeof(bool), typeof(string)]);
            var replacement = AccessTools.DeclaredMethod(typeof(GloomyFurniture), nameof(EjectButton));
            var replaced = 0;

            foreach (var ci in instr)
            {
                if (ci.opcode == OpCodes.Call && ci.operand is MethodInfo method && method == target)
                {
                    // Stack: rect, texture, doMouseoverSound, tooltip -> + the tab and the row's apparel.
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Ldarg_1);
                    ci.operand = replacement;
                    replaced++;
                }

                yield return ci;
            }

            if (replaced != 1)
                Log.Warning($"MPCompat :: GloomyFurniture - expected one Widgets.ButtonImage call in {baseMethod.DeclaringType?.FullName}:{baseMethod.Name}, replaced {replaced}");
        }

        private static bool EjectButton(Rect rect, Texture2D texture, bool doMouseoverSound, string tooltip, object tab, Apparel apparel)
        {
            var clicked = Widgets.ButtonImage(rect, texture, doMouseoverSound, tooltip);
            if (!clicked || !MP.IsInMultiplayer)
                return clicked;

            if (wardrobeGetter.Invoke(tab, []) is Thing wardrobe)
                SyncedEject(wardrobe, apparel);
            return false;
        }

        // Same as the mod's button: a random walkable cell next to the wardrobe (else its position), drop one, forbid it.
        private static void SyncedEject(Thing wardrobe, Apparel apparel)
        {
            if (wardrobe is not IThingHolder holder || wardrobe.Map is not { } map)
                return;

            var owner = holder.GetDirectlyHeldThings();
            if (owner == null || !owner.Contains(apparel))
                return;

            if (!wardrobe.OccupiedRect().AdjacentCells.Where(c => c.Walkable(map)).TryRandomElement(out var position))
                position = wardrobe.Position;

            owner.TryDrop(apparel, position, map, ThingPlaceMode.Near, 1, out var dropped);
            var forbiddable = dropped?.TryGetComp<CompForbiddable>();
            if (forbiddable != null)
                forbiddable.Forbidden = true;
        }
    }
}
