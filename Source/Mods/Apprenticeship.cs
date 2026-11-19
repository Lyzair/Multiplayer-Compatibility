using System.Collections.Generic;
using HarmonyLib;
using Multiplayer.API;
using RimWorld.Planet;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Apprenticeship by Xeneo</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3730403177"/>
    [MpCompatFor("Xeneo.Apprentices")]
    public class Apprenticeship
    {
        private static AccessTools.FieldRef<WorldComponent, Dictionary<Pawn, Pawn>> apprenticeToMentorField;

        public Apprenticeship(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("Apprenticeship.WorldComponent_Apprenticeships");
            MP.RegisterSyncMethod(type, "SetMentor");

            // GetMentor drops the entry of a dead or destroyed mentor as it reads it. The mentor gizmo calls it
            // every frame, so the drawing peer removed the entry alone (dictionary slot order and the saved map
            // differ until the 2000-tick CleanDeadEntries). In the interface it only reads.
            apprenticeToMentorField = AccessTools.FieldRefAccess<WorldComponent, Dictionary<Pawn, Pawn>>(
                AccessTools.Field(type, "apprenticeToMentor"));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, "GetMentor"),
                prefix: new HarmonyMethod(typeof(Apprenticeship), nameof(ReadOnlyInInterface)));
        }

        private static bool ReadOnlyInInterface(WorldComponent __instance, Pawn apprentice, ref Pawn __result)
        {
            if (!MP.InInterface)
                return true;

            __result = null;
            if (apprentice != null && apprenticeToMentorField(__instance).TryGetValue(apprentice, out var mentor)
                && mentor is { Destroyed: false, Dead: false })
                __result = mentor;
            return false;
        }
    }
}
