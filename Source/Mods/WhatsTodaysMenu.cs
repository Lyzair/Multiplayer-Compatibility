using System;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>What's Today's Menu by kaitorisenkou</summary>
    /// <see href="https://github.com/kaitorisenkou/What-sToday-sMenu"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2814874440"/>
    /// <remarks>
    /// <c>CompTodaysMenu.AllowStackWith</c> only compares dish names once the comp's <c>compIngredients</c> field is set,
    /// and that field is filled lazily by <c>TransformLabel</c> - i.e. the first time the meal's label is drawn or read
    /// on that peer. Until then any two meals of a def stack. The dish name itself is cached in <c>menuName</c> at
    /// whatever moment it was first computed, so it goes stale once a stack absorbs other ingredients. Both caches
    /// therefore depend on what each peer happened to display, and <c>WorkGiver_Merge</c> / hauling decide
    /// differently on host and client (one peer merges two meals, the other wanders), which desyncs.
    /// Make the decision depend on game state only: fill <c>compIngredients</c> and drop the cached name on both
    /// comps before the original runs.
    /// </remarks>
    [MpCompatFor("kaitorisenkou.whatstodaysmenu")]
    public class WhatsTodaysMenu
    {
        private static Type compType;
        private static AccessTools.FieldRef<object, CompIngredients> compIngredientsField;
        private static AccessTools.FieldRef<object, string> menuNameField;

        public WhatsTodaysMenu(ModContentPack mod)
        {
            compType = AccessTools.TypeByName("WhatsTodaysMenu.CompTodaysMenu");
            if (compType == null)
            {
                Log.Warning("MPCompat :: What's Today's Menu - could not find type WhatsTodaysMenu.CompTodaysMenu, skipping");
                return;
            }

            compIngredientsField = AccessTools.FieldRefAccess<CompIngredients>(compType, "compIngredients");
            menuNameField = AccessTools.FieldRefAccess<string>(compType, "menuName");

            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(compType, "AllowStackWith"),
                prefix: new HarmonyMethod(typeof(WhatsTodaysMenu), nameof(PreAllowStackWith)));
        }

        private static void PreAllowStackWith(ThingComp __instance, Thing other)
        {
            if (!MP.IsInMultiplayer)
                return;

            Reset(__instance);
            if (other is ThingWithComps withComps)
            {
                foreach (var comp in withComps.AllComps)
                {
                    if (comp.GetType() == compType)
                    {
                        Reset(comp);
                        break;
                    }
                }
            }
        }

        private static void Reset(ThingComp comp)
        {
            compIngredientsField(comp) ??= comp.parent.TryGetComp<CompIngredients>();
            menuNameField(comp) = null;
        }
    }
}
