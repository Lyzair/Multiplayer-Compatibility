using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Actually Date (hyomoto.actuallydate)
    //
    // Root cause: Pawn_GetGizmos_SocialActivity_Patch.Postfix (a [HarmonyPatch(typeof(Pawn),
    // "GetGizmos")] postfix - in
    // ActuallyDate/Pawn_GetGizmos_SocialActivity_Patch.cs, the mod
    // ships no source) adds an "End Date"/"End Hang Out" Command_Action whose action lambda
    // captures the local `lord` and calls SocialActivityEndUtil.EndLord(lord). EndLord ends the
    // LordJob for every pawn in that Lord (invokes SocialActivityAvatarHooks.OnLordEnding, then
    // calls Jobs.EndCurrentJob on each owned pawn with a curJob) - a real simulation mutation
    // affecting every pawn in the date/hang-out group, not just the clicking pawn - with no
    // MP.RegisterSyncMethod* anywhere.
    //
    // The lambda captures a local (`lord`), so it compiles to a display-class delegate, not a
    // plain instance method - confirmed via ilspycmd -l c against the built ActuallyDate.dll
    // (Steam Workshop item 3762663803/1.6/Assemblies/ActuallyDate.dll): the only closure class in
    // Pawn_GetGizmos_SocialActivity_Patch is <>c__DisplayClass0_0, and the postfix method's own
    // lambda group has exactly one entry (ordinal 0) - the "end gizmo" action delegate.
    [MpCompatFor("hyomoto.actuallydate")]
    public class ActuallyDate
    {
        public ActuallyDate(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("ActuallyDate.Pawn_GetGizmos_SocialActivity_Patch");
            if (type == null)
            {
                Log.Warning("MPCompat :: ActuallyDate - could not find type ActuallyDate.Pawn_GetGizmos_SocialActivity_Patch, skipping");
                return;
            }

            MpCompat.RegisterLambdaDelegate(type, "Postfix", 0);
        }
    }
}
