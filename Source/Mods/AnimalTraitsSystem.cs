using System;
using System.Collections.Generic;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Animal Traits System by luved</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3652630316"/>
    // - Spare/cull lists: the animals tab column (PawnColumnWorker_SpareTraits) opens
    //   Dialog_SelectSpareTraits, whose SaveSelection (every toggle, select/clear all, PreClose)
    //   calls AnimalTraitsGameComponent.SetSpareTraits / SetCullTraits. Those lists are read by the
    //   auto-slaughter patches (Patch_AutoSlaughter, Patch_AutoSlaughter_Cull) and the setters call
    //   AutoSlaughterManager.Notify_ConfigChanged, so the chosen traits changed which animals were
    //   slaughtered on the clicking peer only. Both setters are synced (List<string> argument). The
    //   dialog keeps its own selection, so a deferred apply does not disturb it; the repeat call on
    //   PreClose only re-sends the same list.
    // - Mod settings page, in-game buttons: "Remove All Animal Traits" (private instance method
    //   AnimalTraitsSettings.RemoveAllAnimalTraits) and "Reload All Animal Traits" (static
    //   AnimalTraitsGameComponent.ReloadAllAnimalTraits, which rerolls traits with Rand) mutated every
    //   animal's hediffs on the clicking peer only. Reload is synced directly; Remove is redirected
    //   from the interface to a synced static that invokes it on the settings singleton.
    // Not synced: the other settings windows (trait editor, exclusions, notifications) only edit
    // mod settings / def values, which are per-player config like any mod setting.
    [MpCompatFor("luved.animaltraits")]
    public class AnimalTraitsSystem
    {
        private static FastInvokeHandler removeAllTraits;
        private static Func<object> settingsGetter;

        public AnimalTraitsSystem(ModContentPack mod)
        {
            // Patch_BodySize (a Pawn.BodySize postfix) keeps the trait body-size factor per animal in a static
            // dictionary stamped with TicksGame and trusted for 300 ticks, filled by whichever caller asks first -
            // targeting validators, inspect panes and pawn drawing on the looking peer included - so that peer's
            // simulation read an older factor (hunger, carry capacity, corpse nutrition) than the others (ISSUES #81
            // shape, sync-lint proof ui-state). Interface calls keep their answer but leave the cache as it was.
            InterfaceCacheGuard.Guard("Animal Traits System", "AnimalTraitExtension.Patch_BodySize", "GetCachedBodySizeFactor", "bodySizeCache");

            var componentType = AccessTools.TypeByName("AnimalTraitExtension.AnimalTraitsGameComponent");
            var settingsType = AccessTools.TypeByName("AnimalTraitExtension.AnimalTraitsSettings");
            var initializerType = AccessTools.TypeByName("AnimalTraitExtension.AnimalTraitsModInitializer");
            if (componentType == null || settingsType == null || initializerType == null)
            {
                Log.Error("MPCompat :: Animal Traits System - could not find type, spare/cull traits will not be synced.");
                return;
            }

            MP.RegisterSyncMethod(componentType, "SetSpareTraits", [typeof(List<string>)]);
            MP.RegisterSyncMethod(componentType, "SetCullTraits", [typeof(List<string>)]);
            MP.RegisterSyncMethod(componentType, "ReloadAllAnimalTraits");

            var removeAllMethod = AccessTools.DeclaredMethod(settingsType, "RemoveAllAnimalTraits");
            var settingsProperty = AccessTools.DeclaredPropertyGetter(initializerType, "Settings");
            if (removeAllMethod == null || settingsProperty == null)
            {
                Log.Error("MPCompat :: Animal Traits System - could not find RemoveAllAnimalTraits, removing all traits will not be synced.");
                return;
            }

            removeAllTraits = MethodInvoker.GetHandler(removeAllMethod);
            var settingsInvoker = MethodInvoker.GetHandler(settingsProperty);
            settingsGetter = () => settingsInvoker(null);
            MP.RegisterSyncMethod(typeof(AnimalTraitsSystem), nameof(SyncedRemoveAllTraits));
            MpCompat.harmony.Patch(removeAllMethod,
                prefix: new HarmonyMethod(typeof(AnimalTraitsSystem), nameof(PreRemoveAllTraits)));
        }

        private static bool PreRemoveAllTraits()
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            SyncedRemoveAllTraits();
            return false;
        }

        private static void SyncedRemoveAllTraits()
        {
            var settings = settingsGetter();
            if (settings != null)
                removeAllTraits(settings);
        }
    }
}
