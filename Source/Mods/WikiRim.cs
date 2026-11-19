using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>WikiRim by Mlie</summary>
    /// <see href="https://github.com/emipa606/WikiRim"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2198532017"/>
    [MpCompatFor("Mlie.WikiRim")]
    public class WikiRim
    {
        // The help tab's "Research" button (MainTabWindow_ModHelp.DrawDisplayArea) stores
        // Find.ResearchManager.currentProj = research directly, so the saved current project changed on the
        // clicking peer only (sync-lint ui-write, ISSUES #341). ResearchManager.SetCurrentProject is synced by
        // Multiplayer but debug-only (it can skip prerequisites), so in multiplayer the store goes out as our own
        // synced call, which re-checks that the project can still be started on every peer.
        public WikiRim(ModContentPack mod)
        {
            var method = AccessTools.DeclaredMethod("HelpTab.MainTabWindow_ModHelp:DrawDisplayArea");
            if (method == null)
            {
                Log.Warning("MPCompat :: WikiRim - could not find HelpTab.MainTabWindow_ModHelp.DrawDisplayArea, the help tab Research button stays unsynced");
                return;
            }

            MpCompat.harmony.Patch(method, transpiler: new HarmonyMethod(typeof(WikiRim), nameof(ReplaceCurrentProjectStore)));
            MP.RegisterSyncMethod(typeof(WikiRim), nameof(SyncedStartResearch));
        }

        private static IEnumerable<CodeInstruction> ReplaceCurrentProjectStore(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
        {
            var field = AccessTools.DeclaredField(typeof(ResearchManager), nameof(ResearchManager.currentProj));
            var replacement = AccessTools.DeclaredMethod(typeof(WikiRim), nameof(SetCurrentProject));
            var replaced = 0;

            foreach (var ci in instr)
            {
                if (ci.opcode == OpCodes.Stfld && ci.operand is FieldInfo f && f == field)
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = replacement;
                    replaced++;
                }

                yield return ci;
            }

            if (replaced != 1)
                Log.Warning($"MPCompat :: WikiRim - expected 1 currentProj store in {baseMethod.DeclaringType?.Name}:{baseMethod.Name}, replaced {replaced}");
        }

        private static void SetCurrentProject(ResearchManager manager, ResearchProjectDef project)
        {
            if (MP.IsInMultiplayer)
                SyncedStartResearch(project);
            else
                manager.currentProj = project;
        }

        private static void SyncedStartResearch(ResearchProjectDef project)
        {
            if (project == null || project.IsFinished || !project.CanStartNow)
                return;

            Find.ResearchManager.SetCurrentProject(project);
        }
    }
}
