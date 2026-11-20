using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using UnityEngine;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Anthrosonae by ATK</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2902258418"/>
    // The fur colour picker (Window_ColorPicker) writes the picked colours straight into the pawn's
    // FurGene (colorOne/colorTwo, saved) when Accept is clicked, on the clicking peer only (sync-lint
    // sim-view on JobDriver_ChangeFur, ISSUES #245). The window opens from the styling-station job
    // (inside the job's toil, so on every peer) and from Character Editor's pawn editor. Closing the
    // window puts the gene's colours back to what they were when it opened and sends the new ones; the
    // synced call sets them and refreshes the graphics on every peer. Cancel leaves them unchanged,
    // so nothing is sent.
    [MpCompatFor("ATK.Anthrosonae")]
    public class Anthrosonae
    {
        private sealed class OpenColors
        {
            public Color one;
            public Color? two;
        }

        private static readonly ConditionalWeakTable<Window, OpenColors> ColorsAtOpen = new();
        private static AccessTools.FieldRef<Window, Gene> windowGene;
        private static AccessTools.FieldRef<Gene, Color> colorOne;
        private static AccessTools.FieldRef<Gene, Color?> colorTwo;
        private static FastInvokeHandler applyColors;
        private static System.Type furGeneType;

        public Anthrosonae(ModContentPack mod)
        {
            // FurGene.GetGraphicOverriden (pawn rendering) rolls a random fur colour and stamps it into the
            // saved gene when furColor is still null - from the interface, on whichever peer draws the pawn
            // first, with that frame's Verse.Rand state. Seed the roll from the pawn so every peer rolls
            // the same colour whenever it first draws the pawn.
            var furType = AccessTools.TypeByName("Anthrosonae.FurGene");
            var getGraphic = furType == null ? null : AccessTools.DeclaredMethod(furType, "GetGraphicOverriden");
            if (getGraphic == null)
                Log.Warning("MPCompat :: Anthrosonae - could not find FurGene:GetGraphicOverriden, the lazy fur colour roll stays unseeded");
            else
            {
                furColorField = AccessTools.FieldRefAccess<Gene, Def>(AccessTools.Field(furType, "furColor"));
                MpCompat.harmony.Patch(getGraphic,
                    prefix: new HarmonyMethod(typeof(Anthrosonae), nameof(PreGetGraphic)),
                    finalizer: new HarmonyMethod(typeof(Anthrosonae), nameof(PostGetGraphic)));
            }

            var windowType = AccessTools.TypeByName("Anthrosonae.Window_ColorPicker");
            furGeneType = AccessTools.TypeByName("Anthrosonae.FurGene");
            var ctor = windowType == null || furGeneType == null ? null : AccessTools.DeclaredConstructor(windowType, new[] { furGeneType });
            var close = windowType == null ? null : AccessTools.DeclaredMethod(windowType, "Close", new[] { typeof(bool) });
            var apply = furGeneType == null ? null : AccessTools.DeclaredMethod(furGeneType, "ApplyColors");
            if (ctor == null || close == null || apply == null)
            {
                Log.Warning("MPCompat :: Anthrosonae - could not find Window_ColorPicker(FurGene)/Close/FurGene.ApplyColors, fur colours stay unsynced");
                return;
            }

            windowGene = AccessTools.FieldRefAccess<Window, Gene>(AccessTools.Field(windowType, "furGene"));
            colorOne = AccessTools.FieldRefAccess<Gene, Color>(AccessTools.Field(furGeneType, "colorOne"));
            colorTwo = AccessTools.FieldRefAccess<Gene, Color?>(AccessTools.Field(furGeneType, "colorTwo"));
            applyColors = MethodInvoker.GetHandler(apply);

            MP.RegisterSyncMethod(typeof(Anthrosonae), nameof(SyncedSetFurColors));
            MpCompat.harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(Anthrosonae), nameof(PostOpen)));
            MpCompat.harmony.Patch(close, prefix: new HarmonyMethod(typeof(Anthrosonae), nameof(PreClose)));
        }

        private static AccessTools.FieldRef<Gene, Def> furColorField;

        private static void PreGetGraphic(Gene __instance, ref bool __state)
        {
            if (!MP.IsInMultiplayer || furColorField == null || furColorField(__instance) != null)
                return;

            Rand.PushState(Gen.HashCombineInt(__instance.pawn?.thingIDNumber ?? 0, __instance.def.shortHash));
            __state = true;
        }

        private static void PostGetGraphic(bool __state)
        {
            if (__state)
                Rand.PopState();
        }

        private static void PostOpen(Window __instance)
        {
            if (!MP.IsInMultiplayer || windowGene(__instance) is not { } gene)
                return;

            ColorsAtOpen.Remove(__instance);
            ColorsAtOpen.Add(__instance, new OpenColors { one = colorOne(gene), two = colorTwo(gene) });
        }

        private static void PreClose(Window __instance)
        {
            if (!MP.IsInMultiplayer || windowGene(__instance) is not { } gene || gene.pawn == null ||
                !ColorsAtOpen.TryGetValue(__instance, out var open))
                return;

            ColorsAtOpen.Remove(__instance);
            var one = colorOne(gene);
            var two = colorTwo(gene);
            if (one == open.one && two == open.two)
                return;

            // Back to the opening colours locally (Close then refreshes the graphics with them); the
            // synced call applies the picked ones everywhere.
            colorOne(gene) = open.one;
            colorTwo(gene) = open.two;
            var twoValue = two ?? Color.white;
            SyncedSetFurColors(gene.pawn, gene.def, two.HasValue,
                new[] { one.r, one.g, one.b, one.a, twoValue.r, twoValue.g, twoValue.b, twoValue.a });
        }

        // Four parameters, colours packed: Harmony's fast invoker that RegisterSyncMethod builds emits ldc.i4.s with a
        // byte operand for argument indices > 8 and throws "opcode" (an 11-argument version failed to load, 2026-11-18).
        private static void SyncedSetFurColors(Pawn pawn, GeneDef def, bool hasTwo, float[] c)
        {
            if (c == null || c.Length < 8)
                return;
            var gene = pawn?.genes?.GenesListForReading.FirstOrDefault(g => g.def == def && furGeneType.IsInstanceOfType(g));
            if (gene == null)
                return;

            colorOne(gene) = new Color(c[0], c[1], c[2], c[3]);
            colorTwo(gene) = hasTwo ? new Color(c[4], c[5], c[6], c[7]) : null;
            applyColors(gene);
        }
    }
}
