using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // [sd] Bridges (Continued) (mlie.sdbridges)
    // <see href="https://github.com/emipa606/SDBridges"/>
    //
    // Root cause: every drawbridge Building's
    // default gizmo (Building_sd_bridges_basedrawbridge.GetGizmos, in
    // Source/sd_bridges/Building_sd_bridges_basedrawbridge.cs) is a
    // plain Command_Action whose action is bound directly to the instance's
    // SpawnDrawbridge() override - which spawns the raised/lowered replacement Building,
    // destroys the old one and rewrites terrain, all synchronously and un-synced. Only the
    // clicking client's map ends up with the new building/terrain state, which is exactly
    // the reported "raising/lowering the drawbridge consistently caused game
    // desynchronization" (everyone else's map still has the old building).
    //
    // Fix: register each concrete drawbridge type's SpawnDrawbridge() override as a synced
    // method directly - no wrapper needed, since it's a real bound method (not a lambda)
    // and takes no extra data beyond the instance itself.
    [MpCompatFor("mlie.sdbridges")]
    public class SDBridges
    {
        // SpawnDrawbridge() is declared abstract on the base Building_sd_bridges_basedrawbridge
        // (no IL body - Harmony can't patch an abstract method), so every concrete override
        // needs its own registration.
        private static readonly string[] DrawbridgeTypeNames =
        {
            "sd_bridges.Building_sd_bridges_drawbridge_up",
            "sd_bridges.Building_sd_bridges_drawbridge_down",
            "sd_bridges.Building_sd_bridges_doubledrawbridge_up",
            "sd_bridges.Building_sd_bridges_doubledrawbridge_down",
            "sd_bridges.Building_sd_bridges_tripledrawbridge_up",
            "sd_bridges.Building_sd_bridges_tripledrawbridge_down",
            "sd_bridges.Building_sd_bridges_quaddrawbridge_up",
            "sd_bridges.Building_sd_bridges_quaddrawbridge_down",
        };

        public SDBridges(ModContentPack mod)
        {
            // Resolving each concrete drawbridge type below runs its static field
            // initializers (Building_sd_bridges_basedrawbridge.cs looks up its ThingDefs via
            // DefDatabase<ThingDef>.GetNamed at the class level) - confirmed live: this threw
            // "Failed to find Verse.ThingDef ... There are 0 defs of this type loaded" when
            // [MpCompatFor] constructors ran before defs finished loading. Defer to after the
            // startup long event, same fix as AdaptiveStorageFramework.cs.
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            foreach (var typeName in DrawbridgeTypeNames)
            {
                var type = AccessTools.TypeByName(typeName);
                if (type == null)
                {
                    Log.Warning($"MPCompat :: SDBridges - could not find type {typeName}, skipping");
                    continue;
                }

                MP.RegisterSyncMethod(type, "SpawnDrawbridge");
            }

            // Note: the mod also has an opt-in "UseJob" setting (off by default) that
            // instead routes raising/lowering through a Command_Toggle on the WantsDrawing
            // field plus a WorkGiver/JobDriver. That path is not covered here - the toggle
            // is a compiler-generated lambda inside GetGizmos (would need
            // MP.RegisterSyncMethodLambda against that closure), it's not the path the
            // playtester report describes, and it's off by default.
        }
    }
}
