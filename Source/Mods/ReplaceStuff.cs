using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    // Replace Stuff - Continued (memegoddess.replacestuff), a republish of alextd's
    // <see href="https://github.com/alextd/RimWorld-ReplaceStuff"/>
    //
    // Root cause:
    // Designator_ReplaceStuff (Source/Replace/DesignatorReplaceStuff.cs) stores the
    // player's chosen replacement ThingDef in a private `stuffDef` field, set via
    // ProcessInput()'s float menu, then read by DesignateSingleCell -> FindReplace ->
    // ChooseReplace -> DoReplace to decide what to actually build. MP only has a
    // generic catch-all SyncWorker for the Designator base type (see
    // public-git/Multiplayer/Source/Client/Syncing/Dict/SyncDictRimWorld.cs) that just
    // reconstructs the designator via its default constructor and drops any subclass
    // state - which for this designator means `stuffDef` always resets to WoodLog
    // (ResetStuffToDefault(), called from the constructor) on the synced execution
    // path, no matter what the player actually picked in the float menu. Every client
    // reconstructs identically, so it isn't a desync, just "replace with wood" no
    // matter the UI selection - still wrong enough to be worth a real compat patch.
    //
    // Fix: register an explicit SyncWorker for Designator_ReplaceStuff that syncs the
    // private stuffDef field across, same pattern as DubsBadHygiene's
    // Designator_AreaPlaceFertilizer/Designator_RemovePlumbing in
    // Multiplayer-Compatibility's BadHygiene.cs.
    [MpCompatFor("memegoddess.replacestuff")]
    public class ReplaceStuff
    {
        public ReplaceStuff(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("Replace_Stuff.Designator_ReplaceStuff");
            if (type == null)
            {
                Log.Warning("MPCompat :: ReplaceStuff - could not find Designator_ReplaceStuff, skipping");
                return;
            }

            var stuffDefField = AccessTools.FieldRefAccess<ThingDef>(type, "stuffDef");

            MP.RegisterSyncWorker<Designator>((SyncWorker sync, ref Designator designator) =>
            {
                if (sync.isWriting)
                    sync.Write(stuffDefField(designator));
                else
                    stuffDefField(designator) = sync.Read<ThingDef>();
            }, type, shouldConstruct: true);

            // View state in simulation (sync-lint ISSUES #264):
            // - FogUtil.IsUnderFog(Thing) reads Find.CurrentMap's fog grid. UnFogFix (a FogGrid.UnfogWorker postfix,
            //   simulation) uses it to decide whether a blueprint that just left the fog is destroyed or re-checked, so
            //   the answer depended on the map each player was looking at. In MP it reads the thing's own map.
            // - CancelAboveBridges.CancelAbove (Frame/Blueprint destroy prefixes) destroys the blueprints/frames
            //   standing on a cancelled bridge unless Find.Selector has them selected - per-player selection deciding a
            //   Destroy(Refund). In MP the selection is ignored (the later cancel of an already destroyed selected
            //   thing only logs the vanilla "already destroyed" error, on every peer alike).
            var isUnderFog = AccessTools.DeclaredMethod("Replace_Stuff.OverMineable.FogUtil:IsUnderFog", [typeof(Thing)]);
            if (isUnderFog == null)
                Log.Warning("MPCompat :: ReplaceStuff - could not find FogUtil.IsUnderFog(Thing), fog checks keep reading the viewed map");
            else
                MpCompat.harmony.Patch(isUnderFog, prefix: new HarmonyMethod(typeof(ReplaceStuff), nameof(PreIsUnderFog)));

            var cancelAboveType = AccessTools.TypeByName("Replace_Stuff.PlaceBridges.CancelAboveBridges");
            var cancelAboveLambdas = cancelAboveType == null
                ? []
                : cancelAboveType.GetNestedTypes(AccessTools.all).Prepend(cancelAboveType)
                    .SelectMany(AccessTools.GetDeclaredMethods)
                    .Where(m => m.Name.Contains("<CancelAbove>"))
                    .ToList();
            if (cancelAboveLambdas.Count == 0)
                Log.Warning("MPCompat :: ReplaceStuff - could not find the CancelAboveBridges.CancelAbove delegate, bridge cancels keep reading the selection");
            foreach (var method in cancelAboveLambdas)
                MpCompat.harmony.Patch(method, transpiler: new HarmonyMethod(typeof(ReplaceStuff), nameof(ReplaceIsSelected)));

            // NewThingReplacement.IsNewThingReplacement(Thing, out Thing) memoises per thingIDNumber (is it a replacement,
            // which old thing) on the first call, not saved. Blueprint inspect strings, WorkTotal readouts and gizmo
            // labels fill it from the interface of the peer looking at it, the simulation (Frame.WorkToBuild,
            // ReserveSharing, Frame.CompleteConstruction) from whatever the cache holds - and an entry whose old thing
            // was destroyed answers true with a null old thing once and is dropped, where a peer without that entry (no
            // look, a joining client) answers false. In MP the answer is recomputed from the map every call (a scan of
            // the footprint cells; the def-pair replacement memo stays, it is a pure function of the defs).
            // (sync-lint 0.8.24 r2 ui-cache _newThingIsReplacementCache / _newThingThingReplacementCache)
            var replacementType = AccessTools.TypeByName("Replace_Stuff.NewThing.NewThingReplacement");
            var thingReplacement = replacementType == null
                ? null
                : AccessTools.DeclaredMethod(replacementType, "IsNewThingReplacement", [typeof(Thing), typeof(Thing).MakeByRefType()]);
            var defReplacement = replacementType == null
                ? null
                : AccessTools.DeclaredMethod(replacementType, "IsNewThingReplacement",
                    [typeof(ThingDef), typeof(IntVec3), typeof(Rot4), typeof(Map), typeof(Thing).MakeByRefType()]);
            if (thingReplacement == null || defReplacement == null)
                Log.Warning("MPCompat :: ReplaceStuff - could not find NewThingReplacement.IsNewThingReplacement, the per-thing replacement cache stays per peer");
            else
            {
                isNewThingReplacementAt = AccessTools.MethodDelegate<IsNewThingReplacementAt>(defReplacement);
                MpCompat.harmony.Patch(thingReplacement, prefix: new HarmonyMethod(typeof(ReplaceStuff), nameof(PreIsNewThingReplacement)));
            }

            // The "blueprint over rock" play-settings toggle is a static bool (saved with PlaySettings) that
            // CanPlaceBlueprintOver and the fogged-cell acceptance read inside Designator_Build.CanDesignateCell - which
            // the synced DesignateMultiCell re-runs on every peer, so a peer that toggled it locally placed (or refused)
            // drag-built blueprints over rock/fog alone. The toggle is sent as a command.
            // (sync-lint 0.8.24 r2 ui-rand PlaySettings_BlueprintOverRockToggle.AddButton)
            var toggleType = AccessTools.TypeByName("Replace_Stuff.OverMineable.PlaySettings_BlueprintOverRockToggle");
            var addButton = toggleType == null ? null : AccessTools.DeclaredMethod(toggleType, "AddButton");
            var toggleField = toggleType == null ? null : AccessTools.DeclaredField(toggleType, "blueprintOverRock");
            if (addButton == null || toggleField == null)
                Log.Warning("MPCompat :: ReplaceStuff - could not find PlaySettings_BlueprintOverRockToggle, the blueprint-over-rock toggle stays per peer");
            else
            {
                blueprintOverRock = AccessTools.StaticFieldRefAccess<bool>(toggleField);
                MpCompat.harmony.Patch(addButton,
                    prefix: new HarmonyMethod(typeof(ReplaceStuff), nameof(PreAddButton)),
                    postfix: new HarmonyMethod(typeof(ReplaceStuff), nameof(PostAddButton)));
                MP.RegisterSyncMethod(typeof(ReplaceStuff), nameof(SyncedSetBlueprintOverRock));
            }
        }

        private delegate bool IsNewThingReplacementAt(ThingDef newDef, IntVec3 pos, Rot4 rotation, Map map, out Thing oldThing);

        private static IsNewThingReplacementAt isNewThingReplacementAt;
        private static AccessTools.FieldRef<bool> blueprintOverRock;

        private static bool PreIsNewThingReplacement(Thing newThing, ref Thing oldThing, ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            oldThing = null;
            __result = newThing.Spawned
                && isNewThingReplacementAt(newThing.def, newThing.Position, newThing.Rotation, newThing.Map, out oldThing);
            return false;
        }

        private static void PreAddButton(out bool __state) => __state = blueprintOverRock();

        private static void PostAddButton(bool __state)
        {
            var value = blueprintOverRock();
            if (!MP.IsInMultiplayer || value == __state)
                return;

            blueprintOverRock() = __state;
            SyncedSetBlueprintOverRock(value);
        }

        private static void SyncedSetBlueprintOverRock(bool value) => blueprintOverRock() = value;

        private static bool PreIsUnderFog(Thing thing, ref bool __result)
        {
            if (!MP.IsInMultiplayer || thing?.MapHeld is not { } map)
                return true;

            var fogGrid = map.fogGrid;
            __result = GenAdj.OccupiedRect(thing.Position, thing.Rotation, thing.def.Size)
                .Any(c => c.InBounds(map) && fogGrid.IsFogged(c));
            return false;
        }

        private static IEnumerable<CodeInstruction> ReplaceIsSelected(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
            => instr.ReplaceMethod(
                AccessTools.DeclaredMethod(typeof(Selector), nameof(Selector.IsSelected)),
                AccessTools.DeclaredMethod(typeof(ReplaceStuff), nameof(IsSelectedOutsideMultiplayer)),
                baseMethod,
                expectedReplacements: 1);

        private static bool IsSelectedOutsideMultiplayer(Selector selector, object obj)
            => !MP.IsInMultiplayer && selector.IsSelected(obj);
    }
}
