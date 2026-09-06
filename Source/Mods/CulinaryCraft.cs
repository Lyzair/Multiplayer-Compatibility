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
            => PatchingUtilities.PatchSystemRand("CulinaryCraft.CulinaryGeneratedMealUtility:TryAssignGeneratedProfile");
    }
}
