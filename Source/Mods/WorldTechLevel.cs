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
        }
    }
}
