using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Handy Lantern (seekiworksmod.no5)
    // <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2808047855"/>
    //
    // Root cause: HL_Gizmos_powerswitch's constructor sets its action delegate directly to
    // `thingComp.powerswitch = <next state>`, one lambda per branch (Off, On, Auto), with no
    // sync at all. powerswitch is Scribe_Values-saved on HL_Comp_LanternLight and gates the
    // light's actual glow behaviour, so an unsynced click desyncs simulation state.
    //
    // Can't use MpCompat.RegisterLambdaMethod, need to pass the constructor as parent - same
    // shape as LinkedPlanters.
    // 0 - Off->On, 1 - On->Auto, 2 - Auto->Off
    [MpCompatFor("seekiworksmod.no5")]
    public class HandyLantern
    {
        public HandyLantern(ModContentPack mod)
        {
            // The 1.7 build (Workshop, 2026-11) moved its types from Handy_Lantern to
            // seekiworks_HandyLantern (only HL_OtherModCompatibility stayed); the 1.6 build keeps the
            // old namespace. The lambdas are unchanged: <>c__DisplayClass0_0 b__0..b__2.
            var type = TypeInEither("HL_Gizmos_powerswitch");
            // The constructor takes the comp, and DeclaredConstructor treats a null argument list
            // as "no parameters" - so leaving it out looked for a parameterless constructor that
            // does not exist, and the patch threw "Couldn't find parent method (Constructor)" at
            // load rather than syncing anything.
            var compType = TypeInEither("HL_Comp_LanternLight");

            if (type == null || compType == null)
            {
                Log.Warning("MPCompat :: Handy Lantern - could not find HL_Gizmos_powerswitch or HL_Comp_LanternLight, the power switch will not be synced");
                return;
            }

            var methods = MpMethodUtil.GetLambda(type, null, MethodType.Constructor, [compType], 0, 1, 2);
            foreach (var method in methods)
                MP.RegisterSyncDelegate(type, method.DeclaringType!.Name, method.Name).SetContext(SyncContext.MapSelected);
        }

        private static System.Type TypeInEither(string name)
            => AccessTools.TypeByName("seekiworks_HandyLantern." + name) ?? AccessTools.TypeByName("Handy_Lantern." + name);
    }
}
