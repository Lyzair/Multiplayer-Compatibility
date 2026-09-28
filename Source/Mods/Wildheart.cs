using HarmonyLib;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Wildheart Psycast by Aranmaho</summary>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3043229067"/>
[MpCompatFor("Aranmaho.RavenousEye.Wildhunter.Psycast")]
public class Wildheart
{
    public Wildheart(ModContentPack mod)
    {
        var type = AccessTools.TypeByName("Wildheart.Ability_PackDefense");
        if (type == null)
        {
            Log.Warning("MPCompat :: Wildheart - could not find type Wildheart.Ability_PackDefense, skipping");
            return;
        }

        // Pack Defense's "deactivate" gizmo removes the defense hediff from its action lambda,
        // the only lambda in GetGizmo (ordinal 0). Abilities themselves are cast through
        // VEF's synced StartAbilityJob.
        MpCompat.RegisterLambdaDelegate(type, "GetGizmo", 0);
    }
}
