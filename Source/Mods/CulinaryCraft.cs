using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // CulinaryCraft (gg.culinarycraft)
    //
    // Root cause: CulinaryGeneratedMealUtility.TryAssignGeneratedProfile(Thing, CompCulinaryTraits)
    // (in CulinaryCraft/CulinaryGeneratedMealUtility.cs - the mod
    // ships no source, this is a decompile) generates a meal's flavor-trait profile
    // (comp.SetTraits(list), Scribe-saved on CompCulinaryTraits) using `new Random(CreateSeed(thing))`.
    // The seed itself is the bug, not the fact that it's "seeded": CreateSeed hashes
    // `((object)thing).GetHashCode()` - Thing does not override GetHashCode, so this resolves to
    // the base Object.GetHashCode(), a runtime-identity-derived value that is not guaranteed to be
    // the same across processes for the same logical Thing (unlike thing.thingIDNumber, which
    // would have been the correct, synced, deterministic choice). Every client computes a
    // different seed for the same meal, so the generated trait list - and thus the meal's flavor
    // traits - diverges per client. See Docs/mods/mp-desync-unsynced-rng.md for the general
    // pattern and this as a new documented sub-shape (identity-hash-derived seed, not "unseeded").
    //
    // Fix: rather than chase the seed-quality question, redirect the System.Random entirely
    // through Verse.Rand via PatchSystemRand - the whole point is determinism, and Rand's stream
    // is already deterministic simulation state, so the seed becomes irrelevant. Targets
    // TryAssignGeneratedProfile directly (the `new Random(...)` newobj instruction lives in that
    // method's own IL, not in CreateSeed or Generate), wrapped in Rand.PushState/PopState by
    // default so this call can't perturb the ambient Rand stream for anything else running the
    // same tick.
    [MpCompatFor("gg.culinarycraft")]
    public class CulinaryCraft
    {
        public CulinaryCraft(ModContentPack mod)
        {
            PatchingUtilities.PatchSystemRand("CulinaryCraft.CulinaryGeneratedMealUtility:TryAssignGeneratedProfile");

            // Ingredient selection snapshot (sync-lint proof ui-state): the mod's prefix on
            // WorkGiver_DoBill.TryFindBestBillIngredientsInSet_AllowMix ends in CulinarySelectionCache.Record, which
            // stores the chosen slots' flavour traits under the bill's load id and the ingredient signature (saved
            // TraitsByKey, cleared at 1024 entries). Vanilla's right-click menu (FloatMenuOptionProvider_WorkGivers)
            // runs JobOnThing -> ingredient search in the interface, so the right-clicking peer alone stored an
            // entry, and the meal made from an ordered bill job took that snapshot there while every other peer fell
            // back to CalculateFallbackForMultiSlot - different flavour traits on the same meal. Not recorded in the
            // interface: every peer then calculates the ordered meal the same way.
            var record = AccessTools.DeclaredMethod("CulinaryCraft.CulinarySelectionCache:Record");
            if (record == null)
                Log.Warning("MPCompat :: CulinaryCraft - could not find CulinarySelectionCache.Record, the float menu keeps storing ingredient snapshots on one peer");
            else
                MpCompat.harmony.Patch(record, prefix: new HarmonyMethod(typeof(CulinaryCraft), nameof(SkipInInterface)));
        }

        private static bool SkipInInterface() => !MP.IsInMultiplayer || !MP.InInterface;
    }
}
