using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Tabula Rasa aka "Toolbox" (neronix17.toolbox)
    // <see href="https://github.com/Outpost-21/Tabula-Rasa"/>
    //
    // Several unrelated gizmo actions across this mod's Buildings/Comps/Hediffs mutate real,
    // Scribe-saved world/pawn state directly from a Command_Action's action delegate with no
    // MP.RegisterSyncMethod anywhere - the same unsynced-gizmo-action shape as SDBridges/
    // Drawbridges. See Docs/mods/mp-desync-unsynced-gizmo-action.md and
    // Docs/mods/Tabula-Rasa.md for the full per-finding writeup; summary per fix below.
    [MpCompatFor("neronix17.toolbox")]
    public class TabulaRasa
    {
        public TabulaRasa(ModContentPack mod)
        {
            // Same ordering-bug precaution as SDBridges/Drawbridges/AdaptiveStorageFramework in
            // this batch: defer type resolution until after defs/mods finish loading.
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            PatchBuildingSwitcher();
            PatchCompTransformThing();
            PatchCompShield();
            PatchHediffBasicConversion();
        }

        // Building_Switcher.GetGizmos() (Buildings/Building_Switcher.cs) binds its Command_Action
        // directly to SwitchBuilding() - a real parameterless instance method that spawns the
        // swapped-to Building via ThingMaker.MakeThing, destroys this one, and GenSpawn.Spawns the
        // replacement. Real bound method, no lambda - direct registration.
        private static void PatchBuildingSwitcher()
        {
            var type = AccessTools.TypeByName("TabulaRasa.Building_Switcher");
            if (type == null)
            {
                Log.Warning("MPCompat :: TabulaRasa - could not find type TabulaRasa.Building_Switcher, skipping");
                return;
            }

            MP.RegisterSyncMethod(type, "SwitchBuilding");
        }

        // Comp_TransformThing.CompGetGizmosExtra() (Comps/Comp_TransformThing.cs) has an inline
        // `action = delegate { ... }` that (optionally spawns a client-local cosmetic Fleck, then)
        // calls Transform(Building, ThingDef) - a real 2-arg instance method that destroys the
        // parent Building and spawns+refactions the replacement. Transform itself is a real bound
        // method, so it's registered directly rather than the lambda that wraps it; the cosmetic
        // Fleck spawn stays client-local (Fleck is pure visual flair, not Scribe-saved / not part
        // of deterministic sim state).
        private static void PatchCompTransformThing()
        {
            var type = AccessTools.TypeByName("TabulaRasa.Comp_TransformThing");
            if (type == null)
            {
                Log.Warning("MPCompat :: TabulaRasa - could not find type TabulaRasa.Comp_TransformThing, skipping");
                return;
            }

            MP.RegisterSyncMethod(type, "Transform");
        }

        // Comp_Shield.CompGetGizmosExtra() (Comps/Comp_Shield.cs) has three popup-driven setters
        // for Scribe-saved shield geometry fields (curShieldRadius/shieldOffsetX/shieldOffsetY,
        // all part of PostExposeData) - the popups (Popup_IntSlider) invoke their callback lambda
        // directly on every slider drag, which in turn assigns the SetShieldRadius/
        // SetShieldOffsetX/SetShieldOffsetY properties. Those properties are real C#
        // auto-implemented-style properties (SetShieldRadius clamps, the offsets just assign), so
        // RegisterSyncMethod against the property name resolves to the compiler-generated setter
        // method directly - no need to chase the popup's lambda at all, since MP patches the
        // setter itself and intercepts every call path into it.
        //
        // Known gap: the color picker (Popup_ColourPicker) sets Comp_Shield.currentColor - a plain
        // public field, not a property - directly from its own DoWindowContents "OK" button
        // handler. There's no bound setter method to hook (a field can't be RegisterSyncMethod'd),
        // and DoWindowContents itself runs every GUI frame so it can't be registered wholesale.
        // Left unsynced: currentColor is cosmetic only (shield tint), lower priority than the
        // radius/offset fields which affect actual shield geometry/collision. Also left unsynced:
        // showShieldToggle (Command_Toggle, Scribe-saved but purely a client-side "draw the shield
        // bubble or not" display preference, no gameplay effect) and the two Prefs.DevMode-gated
        // gizmos (`ticksToReset = 0` reset-cooldown Command_Action, `debugInterceptNonHostileProjectiles`
        // Command_Toggle) - dev-only tooling, off by default, consistent with the SDBridges/
        // Drawbridges precedent of leaving off-by-default/dev-only paths uncovered in this batch.
        private static void PatchCompShield()
        {
            var type = AccessTools.TypeByName("TabulaRasa.Comp_Shield");
            if (type == null)
            {
                Log.Warning("MPCompat :: TabulaRasa - could not find type TabulaRasa.Comp_Shield, skipping");
                return;
            }

            MP.RegisterSyncMethod(type, "SetShieldRadius");
            MP.RegisterSyncMethod(type, "SetShieldOffsetX");
            MP.RegisterSyncMethod(type, "SetShieldOffsetY");
        }

        // Hediff_BasicConversion.GetGizmos() (Hediffs/Hediff_BasicConversion.cs) has a
        // DebugSettings.godMode-only "DEV: Convert Now" Command_Action whose action calls
        // TryConvert() directly - a real parameterless instance method that (depending on the
        // hediff's mod extension) sets the pawn's faction, kills/destroys the pawn, or spawns a
        // converted replacement pawn. The same TryConvert() is also called from Tick() once
        // Severity reaches 1.0, but that path is already fine (deterministic per-client
        // simulation, not a UI action). Only the dev gizmo's direct call needed registering - real
        // bound method, no lambda, so a direct MP.RegisterSyncMethod covers both call sites (the
        // Tick() call goes through the same synced method as a no-op re-registration from MP's
        // point of view, since Tick already runs identically on every client).
        private static void PatchHediffBasicConversion()
        {
            var type = AccessTools.TypeByName("TabulaRasa.Hediff_BasicConversion");
            if (type == null)
            {
                Log.Warning("MPCompat :: TabulaRasa - could not find type TabulaRasa.Hediff_BasicConversion, skipping");
                return;
            }

            MP.RegisterSyncMethod(type, "TryConvert");
        }

        // Comp_ClusterGrower.CompGetGizmosExtra() (Comps/Comp_ClusterGrower.cs) was investigated
        // (lead 5) and is a false positive: its only Command_Action toggles showDebugRendering, a
        // field that is NOT present in PostExposeData (not Scribe-saved) and only controls
        // GenDraw.DrawFieldEdges debug overlays in PostDraw - purely client-local rendering, no
        // simulation-relevant state at all. All the real Destroy()/GenSpawn.Spawn growth logic
        // (AttemptGrowth/AttemptUndergrowth/GenerateUndergrowth) is reached only from
        // CompTick/CompTickRare/CompTickLong/PostSpawnSetup, never from the gizmo. No fix needed.
    }
}
