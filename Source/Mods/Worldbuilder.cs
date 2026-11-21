using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System;
using System.Linq;
using RimWorld.Planet;
using UnityEngine;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    // Worldbuilder (ferny.Worldbuilder)
    // <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3522102833"/>
    // <see href="https://github.com/fernyrepos/Worldbuilder"/>
    //
    // Root cause: WorldObject_MapMarker.GetGizmos() (in
    // 1.6/Source/WorldObject_MapMarker.cs) yields an "erase marker"
    // Command_Action whose action is an inline `delegate { ... }` that directly calls
    // MarkerDataManager.RemoveData(this) and this.Destroy() on the WorldObject - removing it from
    // Find.World.worldObjects and its Scribe_Deep-saved MarkerData with zero sync. Only the
    // clicking client's world state loses the marker; every other client's WorldObject list
    // diverges from theirs. (The mod's other gizmo on this type, "customize marker", only opens a
    // client-local Window_MapMarkerCustomization dialog - not itself a mutation, though any confirm
    // action inside that dialog would be worth a follow-up check.)
    //
    // Both action lambdas capture nothing but `this` (MarkerDataManager.RemoveData/GetData take an
    // explicit WorldObject argument satisfied by the enclosing instance, no other locals) so they
    // compile to plain private instance methods with no closure class - same shape as
    // Drawbridges.cs. The built Worldbuilder.dll could not be disassembled with monodis here (it
    // fails to resolve Assembly-CSharp/UnityEngine.CoreModule refs with no local RimWorld install
    // to point it at, unlike Drawbridges' successful check), so the lambda ordinals below are
    // reasoned from source order per lambda-ordinal-resolution.md's capture rules rather than
    // confirmed via decompiler: ordinal 0 = the "customize" dialog opener (declared first, though
    // conditionally yielded - the compiler still emits both lambda methods unconditionally),
    // ordinal 1 = "erase". RegisterLambdaMethod resolves by parent-method name + IL-derived debug
    // id regardless of shape, so a wrong guess here would fail loudly (log warning / no-op) rather
    // than silently registering the wrong action - re-check against the built DLL with a decompiler
    // if the log shows a resolution failure for this mod.
    [MpCompatFor("ferny.Worldbuilder")]
    public class Worldbuilder
    {
        public Worldbuilder(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            KeepStyleDefInMultiplayer();
            SyncCustomizationSaves();

            var type = AccessTools.TypeByName("Worldbuilder.WorldObject_MapMarker");
            if (type == null)
            {
                Log.Warning("MPCompat :: Worldbuilder - could not find type Worldbuilder.WorldObject_MapMarker, skipping");
                return;
            }

            MpCompat.RegisterLambdaMethod(type, "GetGizmos", 1);
        }

        // Thing customization: the customize window's preview (ApplyVisualChanges) and its Save
        // (CustomizationData.SetGraphic) set Thing.StyleDef = null so the custom graphic replaces the ideoligion style;
        // close-without-save and Reset write the original style back. SetGraphic also runs from Thing.SpawnSetup's
        // postfix through LongEventHandler.toExecuteWhenFinished (frame time) for every newly spawned thing with a
        // per-def player default or preset customization, which only the peer that saved it has. StyleDef is simulation
        // state with Ideology: IdeoUtility.ThingSatisfiesIdeo / room style dominance (StyleDominance mood thoughts), so
        // it diverged on the customizing peer. In MP the style is left as it is (the customized graphic is still shown:
        // SetGraphic also sets styleGraphicInt, which Thing.Graphic returns while a style is set).
        private static void KeepStyleDefInMultiplayer()
        {
            var targets = new[]
            {
                AccessTools.DeclaredMethod("Worldbuilder.CustomizationData:SetGraphic", [typeof(Thing)]),
                AccessTools.DeclaredMethod("Worldbuilder.Window_ThingCustomization:ApplyVisualChanges"),
                AccessTools.DeclaredMethod("Worldbuilder.Window_ThingCustomization:RestoreOriginalState"),
                AccessTools.DeclaredMethod("Worldbuilder.Window_ThingCustomization:DrawBottomButtons"),
            };
            foreach (var method in targets)
            {
                if (method == null)
                    Log.Warning("MPCompat :: Worldbuilder - could not find a thing customization method, customizing a styled thing clears its style on that peer only");
                else
                    MpCompat.harmony.Patch(method, transpiler: new HarmonyMethod(typeof(Worldbuilder), nameof(ReplaceStyleDefSetter)));
            }
        }

        private static IEnumerable<CodeInstruction> ReplaceStyleDefSetter(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var target = AccessTools.PropertySetter(typeof(Thing), nameof(Thing.StyleDef));
            var replacement = AccessTools.DeclaredMethod(typeof(Worldbuilder), nameof(SetStyleDefOutsideMultiplayer));
            var replaced = 0;
            foreach (var ci in instr)
            {
                if ((ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call) && ci.operand is MethodInfo method && method == target)
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = replacement;
                    replaced++;
                }

                yield return ci;
            }

            if (replaced == 0)
                Log.Warning($"MPCompat :: Worldbuilder - no Thing.StyleDef write found in {baseMethod.DeclaringType?.Name}.{baseMethod.Name}");
        }

        private static void SetStyleDefOutsideMultiplayer(Thing thing, ThingStyleDef style)
        {
            if (!MP.IsInMultiplayer)
                thing.StyleDef = style;
        }

        // Settlement / faction customization Save (lint-blind): Window_SettlementCustomization.SaveIndividualChanges and
        // SaveToFaction, Window_FactionCustomization.SaveIndividualChanges write Settlement.Name, Faction.Name/color, the
        // saved SettlementCustomData and World_ExposeData_Patch dictionaries from the window's fields on the clicking peer.
        // The click sends the window's edited fields; every peer builds a fresh window for the target (its constructor reads
        // the current data), overwrites the edited fields and runs the original save method on it.
        private static Type settlementWindowType, factionWindowType;
        private static MethodInfo settlementSave, settlementSaveToFaction, factionSave;
        private static AccessTools.FieldRef<object, string> swSettlementName, swFactionName, swFactionDesc, swDesc, fwFactionName, fwDesc;
        private static AccessTools.FieldRef<object, object> swCustomizationData;
        private static FieldInfo swSettlement, fwFaction, selColor, selFactionIcon, selCulturalIcon, territoryColor, cdNarrative, cdFilePath, cdSyncToFile;
        private static bool replayingSave;

        private static void SyncCustomizationSaves()
        {
            settlementWindowType = AccessTools.TypeByName("Worldbuilder.Window_SettlementCustomization");
            factionWindowType = AccessTools.TypeByName("Worldbuilder.Window_FactionCustomization");
            var objectWindow = AccessTools.TypeByName("Worldbuilder.Window_WorldObjectCustomization");
            var baseWindow = AccessTools.TypeByName("Worldbuilder.Window_BaseCustomization");
            var dataType = AccessTools.TypeByName("Worldbuilder.CustomizationData");
            if (settlementWindowType == null || factionWindowType == null || objectWindow == null || baseWindow == null || dataType == null)
            {
                Log.Warning("MPCompat :: Worldbuilder - could not find the settlement/faction customization windows, their Save stays unsynced");
                return;
            }

            settlementSave = AccessTools.DeclaredMethod(settlementWindowType, "SaveIndividualChanges", Type.EmptyTypes);
            settlementSaveToFaction = AccessTools.DeclaredMethod(settlementWindowType, "SaveToFaction", Type.EmptyTypes);
            factionSave = AccessTools.DeclaredMethod(factionWindowType, "SaveIndividualChanges", Type.EmptyTypes);
            swSettlement = AccessTools.DeclaredField(settlementWindowType, "settlement");
            fwFaction = AccessTools.DeclaredField(factionWindowType, "faction");
            selColor = AccessTools.DeclaredField(objectWindow, "selectedColor");
            selFactionIcon = AccessTools.DeclaredField(objectWindow, "selectedFactionIconDef");
            selCulturalIcon = AccessTools.DeclaredField(objectWindow, "selectedCulturalIconDef");
            territoryColor = AccessTools.DeclaredField(objectWindow, "currentTerritoryColor");
            var customizationData = AccessTools.DeclaredField(baseWindow, "customizationData");
            cdNarrative = AccessTools.DeclaredField(dataType, "narrativeText");
            cdFilePath = AccessTools.DeclaredField(dataType, "syncedFilePath");
            cdSyncToFile = AccessTools.DeclaredField(dataType, "syncToExternalFile");
            swSettlementName = AccessTools.FieldRefAccess<string>(settlementWindowType, "currentSettlementName");
            swFactionName = AccessTools.FieldRefAccess<string>(settlementWindowType, "currentFactionName");
            swFactionDesc = AccessTools.FieldRefAccess<string>(settlementWindowType, "currentFactionDescription");
            swDesc = AccessTools.FieldRefAccess<string>(settlementWindowType, "currentDescription");
            fwFactionName = AccessTools.FieldRefAccess<string>(factionWindowType, "currentFactionName");
            fwDesc = AccessTools.FieldRefAccess<string>(factionWindowType, "currentDescription");
            swCustomizationData = AccessTools.FieldRefAccess<object>(baseWindow, "customizationData");
            if (new object[] { settlementSave, settlementSaveToFaction, factionSave, swSettlement, fwFaction, selColor, selFactionIcon, selCulturalIcon,
                    territoryColor, customizationData, cdNarrative, cdFilePath, cdSyncToFile }.Any(x => x == null))
            {
                Log.Warning("MPCompat :: Worldbuilder - a customization window field or method is missing, their Save stays unsynced");
                return;
            }

            MP.RegisterSyncMethod(typeof(Worldbuilder), nameof(SyncedSaveSettlement));
            MP.RegisterSyncMethod(typeof(Worldbuilder), nameof(SyncedSaveFaction));
            var prefix = new HarmonyMethod(typeof(Worldbuilder), nameof(PreSaveSettlement));
            MpCompat.harmony.Patch(settlementSave, prefix: prefix);
            MpCompat.harmony.Patch(settlementSaveToFaction, prefix: new HarmonyMethod(typeof(Worldbuilder), nameof(PreSaveSettlementToFaction)));
            MpCompat.harmony.Patch(factionSave, prefix: new HarmonyMethod(typeof(Worldbuilder), nameof(PreSaveFaction)));
        }

        // [hasColor, r, g, b, a, territory r, g, b, a]
        private static float[] PackColors(object window)
        {
            var color = (Color?)selColor.GetValue(window);
            var territory = (Color)territoryColor.GetValue(window);
            return
            [
                color.HasValue ? 1f : 0f, color?.r ?? 0f, color?.g ?? 0f, color?.b ?? 0f, color?.a ?? 0f,
                territory.r, territory.g, territory.b, territory.a
            ];
        }

        private static void UnpackColors(object window, float[] c)
        {
            selColor.SetValue(window, c[0] > 0.5f ? new Color(c[1], c[2], c[3], c[4]) : (Color?)null);
            territoryColor.SetValue(window, new Color(c[5], c[6], c[7], c[8]));
        }

        private static bool PreSaveSettlement(Window __instance) => PreSaveSettlementImpl(__instance, false);
        private static bool PreSaveSettlementToFaction(Window __instance) => PreSaveSettlementImpl(__instance, true);

        private static bool PreSaveSettlementImpl(Window window, bool toFaction)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || replayingSave)
                return true;

            var settlement = (Settlement)swSettlement.GetValue(window);
            var name = swSettlementName(window);
            // The empty-name check only shows a message; the faction-wide save has none.
            if (settlement == null || (!toFaction && string.IsNullOrWhiteSpace(name)))
                return true;

            var data = swCustomizationData(window);
            string[] texts =
            [
                name ?? "", swFactionName(window) ?? "", swFactionDesc(window) ?? "", swDesc(window) ?? "",
                (string)cdNarrative.GetValue(data) ?? "", (string)cdFilePath.GetValue(data) ?? "",
            ];
            SyncedSaveSettlement(settlement, texts, (FactionDef)selFactionIcon.GetValue(window), (IdeoIconDef)selCulturalIcon.GetValue(window),
                PackColors(window), (bool)cdSyncToFile.GetValue(data), toFaction);
            if (toFaction)
                window.Close(true);
            return false;
        }

        private static void SyncedSaveSettlement(Settlement settlement, string[] texts, FactionDef factionIcon, IdeoIconDef culturalIcon,
            float[] colors, bool syncToFile, bool toFaction)
        {
            if (settlement == null || texts == null || colors == null || colors.Length < 9 || texts.Length < 6)
                return;

            var window = (Window)Activator.CreateInstance(settlementWindowType, settlement);
            swSettlementName(window) = texts[0];
            swFactionName(window) = texts[1];
            swFactionDesc(window) = texts[2];
            swDesc(window) = texts[3];
            var data = swCustomizationData(window);
            cdNarrative.SetValue(data, texts[4]);
            cdFilePath.SetValue(data, texts[5]);
            cdSyncToFile.SetValue(data, syncToFile);
            selFactionIcon.SetValue(window, factionIcon);
            selCulturalIcon.SetValue(window, culturalIcon);
            UnpackColors(window, colors);
            replayingSave = true;
            try
            {
                (toFaction ? settlementSaveToFaction : settlementSave).Invoke(window, null);
            }
            finally
            {
                replayingSave = false;
            }
        }

        private static bool PreSaveFaction(Window __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || replayingSave)
                return true;

            var faction = (Faction)fwFaction.GetValue(__instance);
            var name = fwFactionName(__instance);
            if (faction == null || string.IsNullOrWhiteSpace(name))
                return true;

            SyncedSaveFaction(faction, [name, fwDesc(__instance) ?? ""], (FactionDef)selFactionIcon.GetValue(__instance),
                (IdeoIconDef)selCulturalIcon.GetValue(__instance), PackColors(__instance));
            __instance.Close(true);
            return false;
        }

        private static void SyncedSaveFaction(Faction faction, string[] texts, FactionDef factionIcon, IdeoIconDef culturalIcon, float[] colors)
        {
            if (faction == null || texts == null || colors == null || colors.Length < 9 || texts.Length < 2)
                return;

            var window = (Window)Activator.CreateInstance(factionWindowType, faction);
            fwFactionName(window) = texts[0];
            fwDesc(window) = texts[1];
            selFactionIcon.SetValue(window, factionIcon);
            selCulturalIcon.SetValue(window, culturalIcon);
            UnpackColors(window, colors);
            replayingSave = true;
            try
            {
                factionSave.Invoke(window, null);
            }
            finally
            {
                replayingSave = false;
            }
        }
    }
}
