using System;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Allied Ideologies by heartray</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3768592866"/>
    // The alliance list lives in AllianceManager (a WorldComponent). Dialog_AllianceManager, opened
    // from a button on the Ideoligions tab, calls SetPair (relation buttons) and RemovePair (delete
    // icon) on it directly, so an alliance was made or dissolved on the clicking peer only, and the
    // thought workers and ritual/conversion patches that read it then diverged. Both are synced.
    // The dialog discards SetPair's return value and re-reads the manager every frame, so a synced
    // call returning null on the issuer changes nothing in the UI.
    // Already safe: the dev-mode debug action is synced by MP's debug tools; RitualPatchState is set
    // and cleared within LordJob_Ritual.AddParticipantThoughts. The mod-settings mood sliders are
    // per-player config (rewritten into the ThoughtDefs locally), like any mod setting.
    [MpCompatFor("heartray.alliedideologies")]
    public class AlliedIdeologies
    {
        public AlliedIdeologies(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("AlliedIdeologies.Alliances.AllianceManager");
            var relationType = AccessTools.TypeByName("AlliedIdeologies.Alliances.IdeoAllianceRelation");
            if (type == null || relationType == null)
            {
                Log.Error("MPCompat :: Allied Ideologies - could not find type, alliance changes will not be synced.");
                return;
            }

            MP.RegisterSyncMethod(AccessTools.DeclaredMethod(type, "SetPair",
                [typeof(Ideo), typeof(Ideo), typeof(bool), relationType]));
            MP.RegisterSyncMethod(AccessTools.DeclaredMethod(type, "RemovePair",
                [typeof(Ideo), typeof(Ideo)]));
        }
    }
}
