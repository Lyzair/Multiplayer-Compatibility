using HarmonyLib;
using Multiplayer.API;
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
    // FloatMenuOption delegate closing over the loop variable `value` (and `prevLevel`), so the
    // compiler lifts it into a display-class instance method rather than a plain static/private
    // method - same shape as a captured lambda, needs RegisterLambdaDelegate not
    // RegisterLambdaMethod. Confirmed via `ilspycmd -il` against the built
    // 1.6/Lunar/Components/WorldTechLevel.dll: the method is
    // `Patch_WITab_Planet+<>c__DisplayClass1_0::'<FillTab_Postfix>g__SetLevel|0'` - ordinal 0,
    // IL-verified (the `g__` prefix marks it as a lifted local function rather than an anonymous
    // lambda, but MpMethodUtil.GetLambda/RegisterLambdaDelegate resolve both shapes the same way).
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

            // 0 = SetLevel, the FloatMenuOption action that writes Current.Game.TechLevel().WorldTechLevel.
            MpCompat.RegisterLambdaDelegate(type, "FillTab_Postfix", 0);
        }
    }
}
