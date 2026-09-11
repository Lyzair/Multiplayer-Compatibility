using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Pen Audit by Funstab</summary>
/// <remarks>Fix for the unsynced auto-repair gizmo on animal pen markers</remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3701471570"/>
[MpCompatFor("funstab.penaudit")]
public class PenAudit
{
    public PenAudit(ModContentPack mod)
    {
        var type = AccessTools.TypeByName("PenAudit.PenAuditPatcher");
        if (type == null)
        {
            Log.Warning("MPCompat :: Pen Audit - could not find type PenAudit.PenAuditPatcher, skipping");
            return;
        }

        // The mod adds two gizmos to every player pen marker from a postfix on
        // ThingWithComps.GetGizmos, each a Command_Action built in its own factory method, so each
        // factory holds exactly one lambda - its action - at ordinal 0:
        //   CreateAuditCommand  - runs PenAuditAnalyzer.Analyze and shows the report. The analyzer
        //     only reads the map (flood fills, roof and feed counts) and the results go to a message,
        //     a Dialog_MessageBox and the selection overlay, so this one is per-client display and
        //     must NOT be synced.
        //   CreateFixCommand    - runs the same analysis and then PenAuditFixer.TryFixLeak, which
        //     places a construction blueprint at the inferred breach cell through
        //     GenConstruct.PlaceBlueprintForBuild. That is a map object appearing on the clicking
        //     player's client only, and it is what this registration covers.
        // The closure captures only the pen marker Thing, which serialises natively, and the fix is
        // re-derived from the map when the command executes, so it lands identically everywhere.
        MpCompat.RegisterLambdaDelegate(type, "CreateFixCommand", 0);
    }
}
