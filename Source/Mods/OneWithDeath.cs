using System;
using System.Collections.Generic;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    // One with Death (6224y.onewithdeath)
    //
    // Root cause: Building_ObeliskEntrance.GetGizmos() (in
    // OneWithDeath/Building_ObeliskEntrance.cs - the mod ships no
    // source, this is a decompile) adds a "Collapse Link" Command_Action whose action opens a
    // vanilla Dialog_MessageBox.CreateConfirmation with its confirm callback bound directly to the
    // real instance method BeginCollapsing (not a lambda). BeginCollapsing sets `isCollapsing =
    // true` and starts a real-time countdown (reads Find.TickManager.TicksGame, schedules the
    // actual pocket-dimension collapse) - Scribe-relevant simulation state - with no
    // MP.RegisterSyncMethod* anywhere, so clicking through the confirmation only starts the
    // countdown on the clicking client.
    //
    // This is one confirmed instance out of a much larger surface (Building_ControlServitor,
    // Command_BookOfTheDead's Dialog_BookOfTheDead and its many sub-dialogs, Hediff_PawnSoul,
    // Hediff_NecroticLink, Comp_Undead, PawnComp_Necromancer, etc. all add gizmos/dialog buttons
    // too) - this mod is a strong candidate for a deeper follow-up pass, not fully audited here.
    //
    // Ownerless Building_DimensionalCore: the core is meant to be created only by the summon
    // ability, which sets ownerSoulID. One spawned any other way (dev spawn, a generated map, a
    // save with such a core) keeps ownerSoulID null, and TryAutoLink (called from SpawnSetup,
    // also on load), EnsureDimensionOpen (called from GetOtherMap, which other mods call on every
    // MapPortal) and GetGizmos all key WorldComponent_CustomDimensions' dictionaries by it -
    // ArgumentNullException on spawn, on load and on every selection. An ownerless core has no
    // dimension to link, open or manage, so those three are skipped for it.
    [MpCompatFor("6224y.onewithdeath")]
    public class OneWithDeath
    {
        private static AccessTools.FieldRef<object, string> ownerSoulIdField;
        private static Func<MapPortal, IEnumerable<Gizmo>> mapPortalGetGizmos;

        public OneWithDeath(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("OneWithDeath.Building_ObeliskEntrance");
            if (type == null)
            {
                Log.Warning("MPCompat :: OneWithDeath - could not find type OneWithDeath.Building_ObeliskEntrance, skipping");
            }
            else
            {
                MP.RegisterSyncMethod(AccessTools.Method(type, "BeginCollapsing"));
            }

            PatchOwnerlessDimensionalCore();
        }

        private static void PatchOwnerlessDimensionalCore()
        {
            var type = AccessTools.TypeByName("OneWithDeath.Building_DimensionalCore");
            if (type == null)
            {
                Log.Warning("MPCompat :: OneWithDeath - could not find type OneWithDeath.Building_DimensionalCore, skipping");
                return;
            }

            ownerSoulIdField = AccessTools.FieldRefAccess<string>(type, "ownerSoulID");
            mapPortalGetGizmos = AccessTools.MethodDelegate<Func<MapPortal, IEnumerable<Gizmo>>>(
                AccessTools.Method(typeof(MapPortal), nameof(MapPortal.GetGizmos)), virtualCall: false);

            var skipIfOwnerless = new HarmonyMethod(typeof(OneWithDeath), nameof(SkipIfOwnerless));
            MpCompat.harmony.Patch(AccessTools.Method(type, "TryAutoLink"), prefix: skipIfOwnerless);
            MpCompat.harmony.Patch(AccessTools.Method(type, "EnsureDimensionOpen"), prefix: skipIfOwnerless);
            MpCompat.harmony.Patch(AccessTools.Method(type, nameof(Thing.GetGizmos)),
                prefix: new HarmonyMethod(typeof(OneWithDeath), nameof(BaseGizmosIfOwnerless)));
        }

        private static bool SkipIfOwnerless(object __instance)
            => ownerSoulIdField(__instance) != null;

        private static bool BaseGizmosIfOwnerless(MapPortal __instance, ref IEnumerable<Gizmo> __result)
        {
            if (ownerSoulIdField(__instance) != null)
                return true;

            __result = mapPortalGetGizmos(__instance);
            return false;
        }
    }
}
