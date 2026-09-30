using System;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld.Planet;
using Verse;

namespace Multiplayer.Compat
{
    // Stargates (ccyt.stargatesmod)
    // <see href="https://steamcommunity.com/workshop/filedetails/"/>
    //
    // Root cause: CompStargate.CompGetGizmosExtra() (in
    // Source/Stargates/CompStargate.cs) binds two gizmos directly to
    // private instance methods that mutate Scribe-saved comp state with zero sync:
    //
    //  - "Open/Close Iris" (Props.canHaveIris && HasIris) -> ChangeIrisState() flips
    //    IrisIsActivated (Scribe_Values, line ~860) and plays a sound.
    //  - "Wake Hibernation" (IsHibernating) -> InitGate() flips IsHibernating (Scribe_Values,
    //    line ~864) and, on success, re-registers the gate's GateAddress/GateDesignation in the
    //    address book (AddressComp.AddAddress/AddPocketMapAddress) - map-wide/network state, not
    //    just this comp's own fields.
    //
    // Both are real bound methods (action = ChangeIrisState / action = InitGate, not lambdas), so
    // this is the SDBridges bound-method shape, not the Drawbridges lambda shape - no ordinal
    // resolution needed.
    //
    // CompDialHomeDevice's "Close stargate" gizmo calls CompStargate.CloseStargate(true) from a
    // lambda - synced as a method.
    //
    // The caravan "Create stargate site" gizmo (AddCreateSgSiteToCaravanGizmos.Postfix) removes the
    // gate and DHD from the caravan and adds a world object - synced as a delegate, it closes over
    // the caravan.
    //
    // FloatMenuOptionProvider_Dhd's "Dial gate" options write the DHD's QueuedAddress and DialMode,
    // then order the dial job. The job is synced by MP, the two fields were not, so the dialing
    // job read a stale address on every other client. The lambdas also close over the
    // FloatMenuContext, so they are not synced whole: a postfix broadcasts the two fields they set.
    // Ordinal 0 = dial a map, 1 = dial a pocket map.
    [MpCompatFor("ccyt.stargatesmod")]
    public class Stargates
    {
        private static Type dhdType;
        private static FieldInfo queuedAddressField;
        private static FieldInfo dialModeField;

        public Stargates(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("StargatesMod.CompStargate");
            if (type == null)
            {
                Log.Warning("MPCompat :: Stargates - could not find type StargatesMod.CompStargate, skipping");
                return;
            }

            MP.RegisterSyncMethod(type, "ChangeIrisState");
            MP.RegisterSyncMethod(type, "InitGate");
            MP.RegisterSyncMethod(type, "CloseStargate");

            MpCompat.RegisterLambdaDelegate("StargatesMod.AddCreateSgSiteToCaravanGizmos", "Postfix", 3);

            dhdType = AccessTools.TypeByName("StargatesMod.CompDialHomeDevice");
            queuedAddressField = AccessTools.DeclaredField(dhdType, "QueuedAddress");
            dialModeField = AccessTools.DeclaredField(dhdType, "DialMode");
            MP.RegisterSyncMethod(typeof(Stargates), nameof(SyncedSetDial));

            var providerType = AccessTools.TypeByName("StargatesMod.FloatMenuOptionProvider_Dhd");
            var postfix = new HarmonyMethod(typeof(Stargates), nameof(PostDialOption));
            MpCompat.harmony.Patch(MpMethodUtil.GetLambda(providerType, "GetOptionsFor", lambdaOrdinal: 0), postfix: postfix);
            MpCompat.harmony.Patch(MpMethodUtil.GetLambda(providerType, "GetOptionsFor", lambdaOrdinal: 1), postfix: postfix);
        }

        private static void PostDialOption(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return;

            var dhd = FindInClosure(__instance, 3);
            if (dhd == null)
            {
                Log.ErrorOnce("MPCompat :: Stargates - dial option closure holds no CompDialHomeDevice", 0x5A7E6A7E);
                return;
            }

            SyncedSetDial(dhd, (PlanetTile)queuedAddressField.GetValue(dhd), Convert.ToInt32(dialModeField.GetValue(dhd)));
        }

        private static void SyncedSetDial(ThingComp dhd, PlanetTile address, int dialMode)
        {
            queuedAddressField.SetValue(dhd, address);
            dialModeField.SetValue(dhd, Enum.ToObject(dialModeField.FieldType, dialMode));
        }

        private static ThingComp FindInClosure(object closure, int depth)
        {
            if (closure == null || depth == 0)
                return null;

            foreach (var field in AccessTools.GetDeclaredFields(closure.GetType()))
            {
                if (field.IsStatic)
                    continue;
                var value = field.GetValue(closure);
                if (value != null && dhdType.IsInstanceOfType(value))
                    return (ThingComp)value;
                if (field.FieldType.Name.Contains("DisplayClass") && FindInClosure(value, depth - 1) is { } found)
                    return found;
            }

            return null;
        }
    }
}
