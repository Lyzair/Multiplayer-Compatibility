using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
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
            PatchCompRecall();
            PatchCompTeleporter();
            PatchCompRenameable();
            PatchGeneHediffActivator();
            PatchCompExtraGraphics();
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

        // Comp_Recall.DestinationFloatMenuOptions() (Comps/Comp_Recall.cs): each "Set Destination"
        // option's lambda assigns the Scribe-saved `target` directly; the recall gizmo then orders
        // the synced TryTakeOrderedJob, whose job reads `target` - unsynced, the host recalls to
        // its own stale destination. Lambda captures `receiver` + `<>4__this` (worn apparel comp,
        // synced through the wearer).
        private static void PatchCompRecall()
        {
            var type = AccessTools.TypeByName("TabulaRasa.Comp_Recall");
            if (type == null)
            {
                Log.Warning("MPCompat :: TabulaRasa - could not find type TabulaRasa.Comp_Recall, skipping");
                return;
            }

            MpCompat.RegisterLambdaDelegate(type, "DestinationFloatMenuOptions", 0);
        }

        // Comp_Teleporter (Comps/Comp_Teleporter.cs): the "Send" gizmo's float menu calls
        // TeleportToDestination(Thing) - moves every thing on the pad to the receiver. The pawn
        // float menu (CompFloatMenuOptions) sets `target = receiver` before ordering the synced
        // TryTakeOrderedJob, same stale-target shape as Comp_Recall, so the whole lambda is synced.
        private static void PatchCompTeleporter()
        {
            var type = AccessTools.TypeByName("TabulaRasa.Comp_Teleporter");
            if (type == null)
            {
                Log.Warning("MPCompat :: TabulaRasa - could not find type TabulaRasa.Comp_Teleporter, skipping");
                return;
            }

            MP.RegisterSyncMethod(type, "TeleportToDestination");
            MpCompat.RegisterLambdaDelegate(type, "CompFloatMenuOptions", 0);
        }

        // Comp_Renameable's gizmo (and PostSpawnSetup) opens TabulaRasa.Dialog_NameThing, whose
        // DoWindowContents "OK" writes the Scribe-saved Comp_Renameable.customLabel directly.
        // Synced as a field watched around the dialog's frame.
        private static ISyncField renameableLabelField;
        private static Type renameableType;
        private static AccessTools.FieldRef<object, Thing> nameDialogThing;

        private static void PatchCompRenameable()
        {
            renameableType = AccessTools.TypeByName("TabulaRasa.Comp_Renameable");
            var dialogType = AccessTools.TypeByName("TabulaRasa.Dialog_NameThing");
            if (renameableType == null || dialogType == null)
            {
                Log.Warning("MPCompat :: TabulaRasa - could not find type TabulaRasa.Comp_Renameable or TabulaRasa.Dialog_NameThing, skipping");
                return;
            }

            renameableLabelField = MP.RegisterSyncField(renameableType, "customLabel");
            nameDialogThing = AccessTools.FieldRefAccess<Thing>(dialogType, "thing");
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(dialogType, "DoWindowContents"),
                prefix: new HarmonyMethod(typeof(TabulaRasa), nameof(PreNameDialog)),
                postfix: new HarmonyMethod(typeof(TabulaRasa), nameof(PostNameDialog)));
        }

        private static void PreNameDialog(Window __instance, ref bool __state)
        {
            if (!MP.IsInMultiplayer || nameDialogThing(__instance) is not ThingWithComps thing)
                return;

            var comp = thing.AllComps.FirstOrDefault(c => renameableType.IsInstanceOfType(c));
            if (comp == null)
                return;

            MP.WatchBegin();
            renameableLabelField.Watch(comp);
            __state = true;
        }

        private static void PostNameDialog(bool __state)
        {
            if (__state)
                MP.WatchEnd();
        }

        // Gene_HediffActivator.GetGizmos() (Genes/Gene_HediffActivator.cs): the gizmo lambda
        // calls ApplyHediff(modExt.hediff) and sets the Scribe-saved cooldownTicks. The display
        // class also captures the def's DefModExtension, which has no sync worker, so the lambda
        // is replaced in MP by a synced helper that re-reads the extension from gene.def.
        private static Type geneHediffActivatorType;
        private static Type geneHediffActivatorExtType;
        private static AccessTools.FieldRef<object, object> geneLambdaThis;
        private static AccessTools.FieldRef<object, int> geneCooldownTicks;
        private static AccessTools.FieldRef<object, HediffDef> geneExtHediff;
        private static AccessTools.FieldRef<object, int> geneExtCooldown;
        private static MethodInfo geneApplyHediff;

        private static void PatchGeneHediffActivator()
        {
            geneHediffActivatorType = AccessTools.TypeByName("TabulaRasa.Gene_HediffActivator");
            geneHediffActivatorExtType = AccessTools.TypeByName("TabulaRasa.DefModExt_GeneHediffActivator");
            if (geneHediffActivatorType == null || geneHediffActivatorExtType == null)
            {
                Log.Warning("MPCompat :: TabulaRasa - could not find type TabulaRasa.Gene_HediffActivator or its DefModExtension, skipping");
                return;
            }

            var lambda = MpMethodUtil.GetLambda(geneHediffActivatorType, "GetGizmos", lambdaOrdinal: 0);
            geneLambdaThis = AccessTools.FieldRefAccess<object>(lambda.DeclaringType, "<>4__this");
            geneCooldownTicks = AccessTools.FieldRefAccess<int>(geneHediffActivatorType, "cooldownTicks");
            geneExtHediff = AccessTools.FieldRefAccess<HediffDef>(geneHediffActivatorExtType, "hediff");
            geneExtCooldown = AccessTools.FieldRefAccess<int>(geneHediffActivatorExtType, "cooldown");
            geneApplyHediff = AccessTools.DeclaredMethod(geneHediffActivatorType, "ApplyHediff", [typeof(HediffDef)]);

            MP.RegisterSyncMethod(typeof(TabulaRasa), nameof(SyncedActivateGene));
            MpCompat.harmony.Patch(lambda, prefix: new HarmonyMethod(typeof(TabulaRasa), nameof(PreGeneActivate)));
        }

        private static bool PreGeneActivate(object __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;

            SyncedActivateGene(geneLambdaThis(__instance) as Gene);
            return false;
        }

        private static void SyncedActivateGene(Gene gene)
        {
            if (gene == null || !geneHediffActivatorType.IsInstanceOfType(gene))
                return;

            var ext = gene.def.modExtensions?.FirstOrDefault(e => geneHediffActivatorExtType.IsInstanceOfType(e));
            if (ext == null)
                return;

            geneApplyHediff.Invoke(gene, [geneExtHediff(ext)]);
            geneCooldownTicks(gene) = geneExtCooldown(ext);
        }

        // Comp_ExtraGraphics.SelectableGraphicListing() (Comps/Comp_ExtraGraphics.cs): each float
        // menu option calls SetGraphic(egd) - writes the Scribe-saved newGraphicPath /
        // newGraphicSinglePath - and dirties the map mesh. Cosmetic, but saved state that would
        // differ per client. ExtraGraphicDetails has no sync worker, so it is sent as its index
        // in the comp's Props.extraGraphics.
        private static AccessTools.FieldRef<object, object> extraGraphicsLambdaThis;
        private static AccessTools.FieldRef<object, object> extraGraphicsLambdaDetails;
        private static AccessTools.FieldRef<object, IList> extraGraphicsList;
        private static MethodInfo extraGraphicsSetGraphic;

        private static void PatchCompExtraGraphics()
        {
            var type = AccessTools.TypeByName("TabulaRasa.Comp_ExtraGraphics");
            var propsType = AccessTools.TypeByName("TabulaRasa.CompProperties_ExtraGraphics");
            var detailsType = AccessTools.TypeByName("TabulaRasa.ExtraGraphicDetails");
            if (type == null || propsType == null || detailsType == null)
            {
                Log.Warning("MPCompat :: TabulaRasa - could not find type TabulaRasa.Comp_ExtraGraphics or its props, skipping");
                return;
            }

            var lambda = MpMethodUtil.GetLambda(type, "SelectableGraphicListing", lambdaOrdinal: 0);
            extraGraphicsLambdaThis = AccessTools.FieldRefAccess<object>(lambda.DeclaringType, "<>4__this");
            extraGraphicsLambdaDetails = AccessTools.FieldRefAccess<object>(lambda.DeclaringType, "egd");
            extraGraphicsList = AccessTools.FieldRefAccess<IList>(propsType, "extraGraphics");
            extraGraphicsSetGraphic = AccessTools.DeclaredMethod(type, "SetGraphic", [detailsType]);

            MP.RegisterSyncMethod(typeof(TabulaRasa), nameof(SyncedSetExtraGraphic));
            MpCompat.harmony.Patch(lambda, prefix: new HarmonyMethod(typeof(TabulaRasa), nameof(PreSelectExtraGraphic)));
        }

        private static bool PreSelectExtraGraphic(object __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (extraGraphicsLambdaThis(__instance) is ThingComp comp)
            {
                var index = extraGraphicsList(comp.props)?.IndexOf(extraGraphicsLambdaDetails(__instance)) ?? -1;
                if (index >= 0)
                    SyncedSetExtraGraphic(comp, index);
            }

            return false;
        }

        private static void SyncedSetExtraGraphic(ThingComp comp, int index)
        {
            var list = comp?.props == null ? null : extraGraphicsList(comp.props);
            if (list == null || index < 0 || index >= list.Count)
                return;

            extraGraphicsSetGraphic.Invoke(comp, [list[index]]);
            comp.parent.Map?.mapDrawer.MapMeshDirty(comp.parent.Position, (ulong)MapMeshFlagDefOf.Things | (ulong)MapMeshFlagDefOf.Buildings);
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
