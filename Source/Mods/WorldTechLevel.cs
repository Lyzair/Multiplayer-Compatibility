using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Multiplayer.Compat
{
    // World Tech Level (m00nl1ght.WorldTechLevel)
    // <see href="https://github.com/m00nl1ght-dev/WorldTechLevel"/>
    //
    // Root cause: Patch_WITab_Planet.FillTab_Postfix (a Harmony postfix on WITab_Planet.FillTab,
    // in Sources/WorldTechLevel/Patches/Patch_WITab_Planet.cs) adds a "Change Tech Level" button
    // to the World tab, gated only by `Current.ProgramState == ProgramState.Playing` - i.e. it is
    // reachable mid-session, not just at world-gen time. Clicking it opens a FloatMenu whose
    // options each run a local function, SetLevel, that directly mutates
    // Current.Game.TechLevel().WorldTechLevel - a Scribe-saved singleton read by dozens of other
    // Harmony patches in this same mod (Patch_FactionGenerator, Patch_ResearchPrerequisitesUtility,
    // Patch_PawnGenerator, etc.) to gate faction generation, research prerequisites, quest/threat
    // generation and pawn tech-level hediffs. There is no MP.RegisterSyncMethod anywhere in this
    // mod, so in an active MP session only the clicking client's world tech level changes - every
    // other client keeps generating content against the old value, an immediate and severe desync.
    //
    // SetLevel is declared as a local function inside FillTab_Postfix but is captured as a
    // FloatMenuOption delegate closing over the loop variable `value`, so the compiler lifts it
    // into a display-class instance method: `Patch_WITab_Planet+<>c__DisplayClass1_0::
    // '<FillTab_Postfix>g__SetLevel|0'`. It has to travel as a delegate rather than a method,
    // because `value` is the captured state that says which tech level was picked.
    //
    // A lifted local function is NOT reachable by lambda ordinal: GetLambda matches the anonymous
    // `<Parent>b__` form, while a local function is named `<Parent>g__Name|` and has its own
    // resolver, GetLocalFunc. Registering it as a lambda threw "Couldn't find lambda 0" at load,
    // which meant the mod was not synced at all. Both the display class's numeric id and the
    // trailing ordinal come from the compiler's method debug id and shift between builds, so
    // neither is spelled out here - the method is resolved by the local function's source name and
    // its declaring type read back off the result.
    [MpCompatFor("m00nl1ght.WorldTechLevel")]
    public class WorldTechLevel
    {
        public WorldTechLevel(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("WorldTechLevel.Patches.Patch_WITab_Planet");
            if (type == null)
            {
                Log.Warning("MPCompat :: WorldTechLevel - could not find type WorldTechLevel.Patches.Patch_WITab_Planet, skipping");
                return;
            }

            var setLevel = MpMethodUtil.GetLocalFunc(type, "FillTab_Postfix", localFunc: "SetLevel");
            if (setLevel == null)
            {
                Log.Warning("MPCompat :: WorldTechLevel - could not find the SetLevel local function in FillTab_Postfix, the world tech level will not be synced");
                return;
            }

            MP.RegisterSyncDelegate(type, setLevel.DeclaringType.Name, setLevel.Name);

            PatchAddFactionsWindow();
            PatchQuestRetrySafeguard();
            PatchMapBeingGeneratedReaders();
        }

        // Map Preview (m00nl1ght.MapPreview) sets the static MapGenerator.mapBeingGenerated to its preview map for
        // the whole of a preview, on its own thread, on the previewing peer only. World Tech Level's building-material
        // filters (Patch_BaseGenUtility, Patch_GenStuff, Patch_Sketch) take their replacement path whenever it is set -
        // not only inside a real map generation. Vanilla reaches them from the simulation too:
        // ThingSetMaker_RandomGeneralGoods calls BaseGenUtility.RandomCheapWallStuff(techLevel) for trader stock and
        // quest rewards, so goods generated in a tick on the peer that has a preview rendering (world map open, a tile
        // selected) draw other stuff and other Rand values than on the other peers - desync. Same wait as the vanilla
        // readers in MapPreview.cs: on the main thread, let a running preview finish first.
        private static Func<bool> isGeneratingPreview;
        private static Func<bool> isGeneratingOnCurrentThread;
        private static Func<object> previewGeneratorInstance;
        private static MethodInfo waitUntilIdle;

        private static void PatchMapBeingGeneratedReaders()
        {
            var generating = AccessTools.PropertyGetter("MapPreview.MapPreviewAPI:IsGeneratingPreview");
            var onThread = AccessTools.PropertyGetter("MapPreview.MapPreviewGenerator:IsGeneratingOnCurrentThread");
            var instance = AccessTools.PropertyGetter("MapPreview.MapPreviewGenerator:Instance");
            var wait = AccessTools.Method("MapPreview.MapPreviewGenerator:WaitUntilIdle", [typeof(int)]);
            if (generating == null)
                return; // Map Preview is not loaded
            if (onThread == null || instance == null || wait == null)
            {
                Log.Warning("MPCompat :: WorldTechLevel - could not find Map Preview's generator state, goods generated while a map preview renders can desync");
                return;
            }

            isGeneratingPreview = AccessTools.MethodDelegate<Func<bool>>(generating);
            isGeneratingOnCurrentThread = AccessTools.MethodDelegate<Func<bool>>(onThread);
            previewGeneratorInstance = AccessTools.MethodDelegate<Func<object>>(instance);
            waitUntilIdle = wait;

            var prefix = new HarmonyMethod(typeof(WorldTechLevel), nameof(WaitForPreview)) { priority = Priority.First };
            var targets = new List<MethodBase>();

            foreach (var name in new[] { "RandomCheapWallStuff", "CheapStuffFor", "RandomBasicFloorDef", "TryRandomInexpensiveFloor" })
                targets.AddRange(AccessTools.GetDeclaredMethods(typeof(RimWorld.BaseGen.BaseGenUtility)).Where(m => m.Name == name));
            targets.AddRange(AccessTools.GetDeclaredMethods(typeof(GenStuff)).Where(m => m.Name == nameof(GenStuff.RandomStuffInexpensiveFor)));
            targets.AddRange(AccessTools.GetDeclaredMethods(typeof(RimWorld.Sketch)).Where(m => m.Name == "AddTerrain"));

            if (targets.Count < 5)
                Log.Warning($"MPCompat :: WorldTechLevel - found only {targets.Count} of the vanilla methods World Tech Level reads mapBeingGenerated in; goods generated while a map preview renders can desync");

            foreach (var target in targets)
                MpCompat.harmony.Patch(target, prefix: prefix);
        }

        private static void WaitForPreview()
        {
            if (!MP.IsInMultiplayer || !isGeneratingPreview() || isGeneratingOnCurrentThread()) return;

            var generator = previewGeneratorInstance();
            if (generator == null) return;

            if (!(bool)waitUntilIdle.Invoke(generator, [60]))
                Log.Error("MPCompat :: WorldTechLevel - a map preview did not finish within 60 s; this peer reads its map seed and may desync");
        }

        // QuestRetrySafeguard (mod 1.2.0): QuestManager.Add's tech-level filter lets a blocked quest through once the
        // same QuestScriptDef was blocked 5 times within 90000 ticks. The counts live in a static dictionary that is
        // neither saved nor reset on load, so a client that joined (or a host that reloaded) has none of the counts
        // the other peers built up - one peer adds the quest, the other drops it. In MP the safeguard never fires:
        // quests above the world tech level stay blocked on every peer, as before 1.2.0.
        private static void PatchQuestRetrySafeguard()
        {
            var check = AccessTools.DeclaredMethod("WorldTechLevel.QuestRetrySafeguard:Check", [typeof(QuestScriptDef), typeof(bool)]);
            if (check == null)
            {
                Log.Warning("MPCompat :: WorldTechLevel - could not find QuestRetrySafeguard.Check, its per-peer retry counts stay active");
                return;
            }

            MpCompat.harmony.Patch(check, prefix: new HarmonyMethod(typeof(WorldTechLevel), nameof(PreRetrySafeguardCheck)));
        }

        private static bool PreRetrySafeguardCheck(ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            __result = true;
            return false;
        }

        // Window_AddFactions (sync-lint ui-sim-call, 0.8.24): raising the world tech level (the synced SetLevel above)
        // calls Window_AddFactions.OpenIfAnyAvailable, so the window opened on every peer, and its Confirm button ran
        // FactionGenerator.CreateFactionAndAddToManager, settlement generation (Rand, TileFinder) and
        // Find.WorldObjects.Add inline in DoWindowContents - new factions and settlements on the clicking peer only.
        // The window now opens for the player who changed the level only, and Confirm sends SyncedAddFactions with the
        // chosen defs, which runs the same generation on every peer.
        private static AccessTools.FieldRef<object, FactionDef[]> addFactionsDefs;
        private static AccessTools.FieldRef<object, bool[]> addFactionsSelected;

        private static void PatchAddFactionsWindow()
        {
            var window = AccessTools.TypeByName("WorldTechLevel.Window_AddFactions");
            var open = window == null ? null : AccessTools.DeclaredMethod(window, "OpenIfAnyAvailable");
            var draw = window == null ? null : AccessTools.DeclaredMethod(window, "DoWindowContents");
            if (open == null || draw == null)
            {
                Log.Warning("MPCompat :: WorldTechLevel - could not find Window_AddFactions.OpenIfAnyAvailable/DoWindowContents, adding factions stays unsynced");
                return;
            }

            addFactionsDefs = AccessTools.FieldRefAccess<FactionDef[]>(window, "_factions");
            addFactionsSelected = AccessTools.FieldRefAccess<bool[]>(window, "_selected");
            MP.RegisterSyncMethod(typeof(WorldTechLevel), nameof(SyncedAddFactions));
            MpCompat.harmony.Patch(open, prefix: new HarmonyMethod(typeof(WorldTechLevel), nameof(PreOpenIfAnyAvailable)));
            MpCompat.harmony.Patch(draw, transpiler: new HarmonyMethod(typeof(WorldTechLevel), nameof(TranspileAddFactionsWindow)));
        }

        // SetLevel runs as a synced command on every peer; only its issuer gets the window.
        private static bool PreOpenIfAnyAvailable()
            => !MP.IsInMultiplayer || !MP.IsExecutingSyncCommand || MP.IsExecutingSyncCommandIssuedBySelf;

        private static IEnumerable<CodeInstruction> TranspileAddFactionsWindow(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var gate = AccessTools.DeclaredMethod(typeof(WorldTechLevel), nameof(ConfirmClicked));
            var replaced = 0;

            foreach (var ci in instr)
            {
                yield return ci;

                // The Confirm button: LunarFramework.GUI.LunarGUI.Button(LayoutRect, string) -> bool (Lunar component, not referenced).
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is MethodInfo { Name: "Button" } method
                    && method.DeclaringType?.Name == "LunarGUI" && method.ReturnType == typeof(bool))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, gate);
                    replaced++;
                }
            }

            if (replaced != 1)
                Log.Warning($"MPCompat :: WorldTechLevel - expected one LunarGUI.Button call in {baseMethod.DeclaringType?.FullName}:{baseMethod.Name}, patched {replaced}");
        }

        private static bool ConfirmClicked(bool clicked, Window window)
        {
            if (!clicked || !MP.IsInMultiplayer)
                return clicked;

            var defs = addFactionsDefs(window);
            var selected = addFactionsSelected(window);
            var chosen = new List<FactionDef>();
            for (var i = 0; i < defs.Length && i < selected.Length; i++)
            {
                if (selected[i])
                    chosen.Add(defs[i]);
            }

            SyncedAddFactions(chosen);
            window.Close();
            return false;
        }

        // Window_AddFactions' Confirm body (mod 1.2.0: hidden factions get no settlements), run on every peer.
        private static void SyncedAddFactions(List<FactionDef> defs)
        {
            if (defs == null)
                return;

            foreach (var def in defs)
            {
                try
                {
                    if (def != null)
                        FactionGenerator.CreateFactionAndAddToManager(def);
                }
                catch (Exception e)
                {
                    Log.Error($"MPCompat :: WorldTechLevel - error while generating faction of type {def}: {e}");
                    Messages.Message("WorldTechLevel.AddFactions.Error".Translate(def?.LabelCap ?? "?"), MessageTypeDefOf.RejectInput, false);
                }
            }

            Find.IdeoManager.SortIdeos();

            var added = Find.FactionManager.AllFactions.Where(f => defs.Contains(f.def)).ToList();
            foreach (var faction in added)
            {
                if (faction.def.hidden)
                    continue;

                for (var i = 0; i < Rand.RangeInclusive(3, 7); i++)
                {
                    var settlement = (Settlement)WorldObjectMaker.MakeWorldObject(WorldObjectDefOf.Settlement);
                    settlement.SetFaction(faction);
                    settlement.Tile = TileFinder.RandomSettlementTileFor(faction);
                    settlement.Name = SettlementNameGenerator.GenerateSettlementName(settlement);
                    Find.WorldObjects.Add(settlement);
                }
            }

            if (added.Any())
                Messages.Message("WorldTechLevel.AddFactions.Success".Translate(added.Count), MessageTypeDefOf.NeutralEvent, false);
        }
    }
}
