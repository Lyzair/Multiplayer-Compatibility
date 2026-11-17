using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Animals are fun! (Continued) by ColossalFossil</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3245454244"/>
    // AnimalCache.GetAvailableAnimal (reached from the WantToWalkPet/WantToPlayFetch joy givers'
    // TryGiveJob, i.e. the think tree) decides whether a pawn prefers its bonded animal with
    // `_random.Next(0, 100)`, `_random` being a `static readonly System.Random` created in the
    // class constructor. Each peer's generator is seeded differently, so the chosen animal (and
    // the job) differs between peers. The field load is replaced with Multiplayer-Compat's
    // RandRedirector, which draws from Verse.Rand.
    [MpCompatFor("ColossalFossil.AnimalsAreFunContinued")]
    public class AnimalsAreFunContinued
    {
        private static FieldInfo randomField;

        public AnimalsAreFunContinued(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("AnimalsAreFunContinued.Data.AnimalCache");
            if (type == null)
            {
                Log.Warning("MPCompat :: AnimalsAreFunContinued - could not find type AnimalsAreFunContinued.Data.AnimalCache, skipping");
                return;
            }

            randomField = AccessTools.DeclaredField(type, "_random");
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, "GetAvailableAnimal"),
                transpiler: new HarmonyMethod(typeof(AnimalsAreFunContinued), nameof(ReplaceRandomField)));
        }

        private static IEnumerable<CodeInstruction> ReplaceRandomField(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            var redirector = AccessTools.DeclaredPropertyGetter(typeof(PatchingUtilities.RandRedirector), nameof(PatchingUtilities.RandRedirector.Instance));
            var replaced = 0;
            foreach (var ci in instr)
            {
                if (randomField != null && ci.opcode == OpCodes.Ldsfld && ci.operand is FieldInfo field && field == randomField)
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = redirector;
                    replaced++;
                }

                yield return ci;
            }

            if (replaced == 0)
                Log.Warning($"MPCompat :: AnimalsAreFunContinued - no System.Random field load replaced in {original.FullDescription()}");
        }
    }
}
