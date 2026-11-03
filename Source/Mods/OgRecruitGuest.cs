using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>[Og] Recruit Guest by Oganesson</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3719628649"/>
    // The "ask to join" job (Og_AskToJoin.JobDriver_Og_AskToJoin) opens a Dialog_NodeTree from
    // a toil initAction, i.e. in simulation, so the dialog appears on every peer. Its DiaOption
    // actions call Og_AskToJoin.Misc.RecruitPawn(recruiter, recruitee, cost, keepInv) unsynced:
    // the recruit, silver payment and gear transfer happened on the clicking peer only, and the
    // other peers' copies of the dialog stayed open for a second pick.
    // Fix: register the initAction lambda for MP's dialog node tree sync, so the chosen option
    // is sent by index and pressed on every peer (the dialog resolves everywhere at once). The
    // option list is built in simulation, so the indices (and disabled states) match.
    // The cost Rand is Rand.PushState(thingIDNumber)-seeded (Misc.GetFixedRandomFactor), and the
    // float menu only issues TryTakeOrderedJob (synced by MP).
    [MpCompatFor("og.recruit.guest")]
    public class OgRecruitGuest
    {
        public OgRecruitGuest(ModContentPack mod)
        {
            var driver = AccessTools.TypeByName("Og_AskToJoin.JobDriver_Og_AskToJoin");
            if (driver == null)
            {
                Log.Warning("MPCompat :: Recruit Guest - could not find type Og_AskToJoin.JobDriver_Og_AskToJoin");
                return;
            }

            // The initAction is a compiler-generated closure method (<MakeNewToils>b__N on a
            // display class); find it by the Dialog_NodeTree it constructs rather than by ordinal.
            var opener = driver.GetNestedTypes(AccessTools.all)
                .SelectMany(t => t.GetMethods(AccessTools.allDeclared))
                .FirstOrDefault(m => !m.IsAbstract && m.GetMethodBody() != null && PatchProcessor.ReadMethodBody(m)
                    .Any(op => op.Key == OpCodes.Newobj && op.Value is ConstructorInfo ctor && ctor.DeclaringType == typeof(Dialog_NodeTree)));
            if (opener == null)
            {
                Log.Warning("MPCompat :: Recruit Guest - could not find the method opening the recruit Dialog_NodeTree");
                return;
            }

            MP.RegisterSyncDialogNodeTree(opener);
        }
    }
}
