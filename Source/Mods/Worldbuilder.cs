using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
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
    }
}
