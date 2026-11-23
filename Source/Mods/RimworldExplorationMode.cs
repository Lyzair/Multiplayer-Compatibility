using HarmonyLib;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Rimworld Exploration Mode by TheLastBulletBender</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2941608795"/>
    /// Workshop-only, no source; read from the decompiled 1.7 RimworldExplorationMode.dll.
    [MpCompatFor("TheLastBulletBender.RWExploration")]
    public class RimworldExplorationMode
    {
        public RimworldExplorationMode(ModContentPack mod)
        {
            // Current_ProgramStateInit_RWE prefixes Current.set_ProgramState and, for any state but Entry, runs
            // VisibilityManager.MassCheckTile/UpdateGraphics (Find.World.renderer.SetDirty...). Multiplayer's
            // SaveAndReload calls Root.Start() after MemoryUtility.ClearAllMapsAndWorld, which leaves Find.World
            // in place with every class field (renderer, grid, ...) nulled. UpdateGraphics then throws a
            // NullReferenceException inside Root.Start's try block, before `soundRoot = new SoundRoot()` and the
            // UI root are rebuilt. The reload keeps the old SoundRoot whose camera source container Multiplayer has
            // just destroyed: every one-shot sound throws "Component is not tracked by the Unity world" and the
            // next join point's reload fails on the music source move ("Object is not tracked"), so no client can
            // join. Skip the prefix while the world is gutted; the mod's GameComponent.LoadedGame redoes the
            // same work once the reloaded game is in.
            var prefix = AccessTools.DeclaredMethod("RimworldExploration.Current_ProgramStateInit_RWE:Prefix");
            if (prefix == null)
                Log.Error("MPCompat :: Rimworld Exploration Mode - could not find Current_ProgramStateInit_RWE.Prefix");
            else
                MpCompat.harmony.Patch(prefix, prefix: new HarmonyMethod(typeof(RimworldExplorationMode), nameof(SkipWhileWorldCleared)));

            // Two simulation paths draw from static System.Random fields: the map-item drop in
            // PawnInventoryGenerator.GenerateInventoryFor (every generated humanlike pawn) and the location reveal
            // on RecruitUtility.Recruit. Route both through Verse.Rand.
            foreach (var (typeName, fieldName) in new[]
                     {
                         ("RimworldExploration.PawnInventoryGenerator_GenerateInventoryFor_RWE", "rand"),
                         ("RimworldExploration.Pawn_InteractionsTracker_Notify_PawnRecruited_RWE", "_random"),
                     })
            {
                var field = AccessTools.DeclaredField(AccessTools.TypeByName(typeName), fieldName);
                if (field == null)
                    Log.Error($"MPCompat :: Rimworld Exploration Mode - could not find {typeName}.{fieldName}");
                else
                    field.SetValue(null, PatchingUtilities.RandRedirector.Instance);
            }
        }

        private static bool SkipWhileWorldCleared() => Find.World == null || Find.World.renderer != null;
    }
}
