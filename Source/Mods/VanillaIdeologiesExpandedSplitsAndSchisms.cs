using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Vanilla Ideologies Expanded - Splits and Schisms by Oskar Potocki, Taranchuk</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2573138902"/>
    // VIESAS.IdeologyTracker.TrySplitIdeo runs from GameComponentTick: it rolls the converts and
    // generates the split ideo (deterministic there), then opens Window_ConfigureIdeo on every
    // peer. The split itself happens in Window_ConfigureIdeo.Close (SetIdeo on each convert, a
    // Rand certainty roll, IdeoManager.Add, IdeologyTracker.nextConversionTickCheck) - on the
    // clicking peer only. The window's Fluid/Custom options open a Page_ConfigureIdeo subclass
    // editing the new ideo locally; the vanilla ideo editor has no MP sync either, so the edited
    // ideo cannot be carried to the other peers. In MP the window's forcePause does not stop
    // ticks, so the tick check also re-rolled and replaced the window every 60 ticks until
    // someone accepted.
    //
    // Fix (MP only): the window is still opened, but the split is applied right there, in tick
    // context, by calling the mod's own Close on the not-yet-shown window (its base.Close is a
    // no-op TryRemove at that point). The window then only announces the result: the later
    // Accept/Close only removes it, and the Fluid/Custom customisation options are hidden.
    // Lost in MP: customising the split ideo while it forms (it can still be reformed later via
    // the normal fluid ideo development, and edited by the host through dev tools).
    [MpCompatFor("vanillaexpanded.viesas")]
    public class VanillaIdeologiesExpandedSplitsAndSchisms
    {
        private static readonly ConditionalWeakTable<Window, object> Applied = new();
        private static bool applying;

        public VanillaIdeologiesExpandedSplitsAndSchisms(ModContentPack mod)
        {
            var trySplit = AccessTools.DeclaredMethod("VIESAS.IdeologyTracker:TrySplitIdeo");
            var close = AccessTools.DeclaredMethod("VIESAS.Window_ConfigureIdeo:Close");
            var choices = AccessTools.DeclaredPropertyGetter("VIESAS.Window_ConfigureIdeo:Choices");
            var customize = AccessTools.DeclaredMethod("VIESAS.Window_ConfigureIdeo:DoCustomize");
            if (trySplit == null || close == null || choices == null || customize == null)
            {
                Log.Warning($"MPCompat :: Splits and Schisms - could not find members " +
                            $"(TrySplitIdeo {trySplit != null}, Close {close != null}, Choices {choices != null}, DoCustomize {customize != null})");
                return;
            }

            MpCompat.harmony.Patch(trySplit, transpiler: new HarmonyMethod(typeof(VanillaIdeologiesExpandedSplitsAndSchisms), nameof(TrySplitIdeoTranspiler)));
            MpCompat.harmony.Patch(close, prefix: new HarmonyMethod(typeof(VanillaIdeologiesExpandedSplitsAndSchisms), nameof(PreClose)));
            MpCompat.harmony.Patch(choices, postfix: new HarmonyMethod(typeof(VanillaIdeologiesExpandedSplitsAndSchisms), nameof(PostChoices)));
            MpCompat.harmony.Patch(customize, prefix: new HarmonyMethod(typeof(VanillaIdeologiesExpandedSplitsAndSchisms), nameof(PreDoCustomize)));
        }

        private static IEnumerable<CodeInstruction> TrySplitIdeoTranspiler(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var target = AccessTools.DeclaredMethod(typeof(WindowStack), nameof(WindowStack.Add));
            var replacement = AccessTools.DeclaredMethod(typeof(VanillaIdeologiesExpandedSplitsAndSchisms), nameof(AddAndApply));
            var replaced = 0;

            foreach (var ci in instr)
            {
                if (ci.Calls(target))
                {
                    ci.opcode = System.Reflection.Emit.OpCodes.Call;
                    ci.operand = replacement;
                    replaced++;
                }

                yield return ci;
            }

            if (replaced != 1)
                Log.Warning($"MPCompat :: Splits and Schisms - expected 1 WindowStack.Add call in {baseMethod.FullDescription()}, patched {replaced}");
        }

        private static void AddAndApply(WindowStack stack, Window window)
        {
            if (MP.IsInMultiplayer && !Applied.TryGetValue(window, out _))
            {
                // Runs inside GameComponentTick on every peer, so the Rand roll and IdeoManager.Add in
                // the mod's Close happen in synced simulation.
                applying = true;
                try
                {
                    window.Close(false);
                }
                finally
                {
                    applying = false;
                }

                Applied.Add(window, null);
            }

            stack.Add(window);
        }

        private static bool PreClose(Window __instance, bool doCloseSound)
        {
            if (applying || !Applied.TryGetValue(__instance, out _))
                return true;

            // Already applied in simulation: closing only removes the notice.
            Find.WindowStack.TryRemove(__instance, doCloseSound);
            return false;
        }

        private static void PostChoices(Window __instance, ref IEnumerable<DiaOption> __result)
        {
            if (Applied.TryGetValue(__instance, out _))
                __result = __result.Where(o => o.resolveTree).ToList();
        }

        private static bool PreDoCustomize(Window __instance) => !Applied.TryGetValue(__instance, out _);
    }
}
