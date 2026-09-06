using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Drawbridges (mlie.drawbridges)
    // <see href="https://github.com/emipa606/Drawbridges"/>
    //
    // Root cause: Drawbridge.GetGizmos() (in
    // Source/Drawbridges/Drawbridge.cs) gives every drawbridge a plain
    // Command_Action whose action is an inline `delegate { ... }` - one for "Raise", one for
    // "Lower" - that directly spawns the raised/lowered replacement Building via
    // ThingMaker.MakeThing, destroys the old one (SpawnBridge) and rewrites terrain
    // (RecoverTerrain), entirely un-synced. Only the clicking client's map ends up with the new
    // building/terrain state, which is the same desync shape as SDBridges.cs.
    //
    // Unlike SDBridges (whose equivalent logic was a real bound SpawnDrawbridge() method that
    // could be registered directly), here the mutating logic lives inside two compiler-generated
    // lambdas nested in the GetGizmos() iterator, with a shared private SpawnBridge(Drawbridge)
    // helper called from both. Registering SpawnBridge directly would require MP to serialize the
    // freshly-created, not-yet-spawned Drawbridge argument across the sync boundary - avoidable
    // complexity. Inspecting the built assembly (1.6/Assemblies/
    // Drawbridges.dll) with monodis shows both lambdas compile as plain private instance methods
    // directly on Drawbridge (no separate display class, since they only capture `this`):
    // `<GetGizmos>b__8_0` (Raise: sets raised = true, calls SpawnBridge) and `<GetGizmos>b__8_1`
    // (Lower: sets raised = false, calls SpawnBridge) - both take zero parameters. That means they
    // can be registered as synced methods exactly like the already-established pattern for
    // lambda-based gizmo actions elsewhere in this project (see MpCompat.RegisterLambdaMethod,
    // used e.g. by JecsTools.cs for CompActivatableEffect.EquippedGizmos), with nothing but the
    // instance itself needing to cross the sync boundary - ThingMaker.MakeThing is deterministic
    // (defName lookup, no RNG), so replaying the whole lambda on every client is safe.
    [MpCompatFor("mlie.drawbridges")]
    public class Drawbridges
    {
        public Drawbridges(ModContentPack mod)
        {
            // Defer type/lambda resolution past the startup long event - the SDBridges.cs fix in
            // this same batch hit "0 defs of this type loaded" when a [MpCompatFor] constructor
            // resolved types eagerly, before defs finished loading. Same precaution here even
            // though Drawbridge itself has no static def lookups, to avoid reintroducing that bug.
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("Drawbridges.Drawbridge");
            if (type == null)
            {
                Log.Warning("MPCompat :: Drawbridges - could not find type Drawbridges.Drawbridge, skipping");
                return;
            }

            // Ordinal 0 = <GetGizmos>b__8_0 (Raise), ordinal 1 = <GetGizmos>b__8_1 (Lower) -
            // confirmed via monodis against the built Drawbridges.dll, not assumed from
            // declaration order.
            MpCompat.RegisterLambdaMethod(type, "GetGizmos", 0, 1);
        }
    }
}
