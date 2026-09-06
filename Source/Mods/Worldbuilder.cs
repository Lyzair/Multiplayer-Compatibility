using HarmonyLib;
using Multiplayer.API;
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
            var type = AccessTools.TypeByName("Worldbuilder.WorldObject_MapMarker");
            if (type == null)
            {
                Log.Warning("MPCompat :: Worldbuilder - could not find type Worldbuilder.WorldObject_MapMarker, skipping");
                return;
            }

            MpCompat.RegisterLambdaMethod(type, "GetGizmos", 1);
        }
    }
}
