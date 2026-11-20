using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Cosmic Horrors Continued (zal.cocch)
    //
    // Building_PitChthonian (Source/Chthonian/Building_PitChthonian.cs) binds several gizmos
    // to real named instance methods, no lambda wrapper:
    //   - "Fill Hole" / its "Cancel" counterpart: action = new Action(TryFillHole) /
    //     new Action(TryCancelFillHole) directly. Both flip `isFilling` (Scribe-saved) and,
    //     for TryFillHole, queue a colonist job to fill the pit (StartFillHole).
    //   - "Sacrifice" / its "Cancel" counterpart: both bound to ProcessInput, which branches
    //     on `isSacrificing` - when false it only opens a client-local FloatMenu (safe, must
    //     stay unregistered), when true it calls TryCancelSacrifice() directly, which flips
    //     `isSacrificing` (Scribe-saved) and calls pawn.jobs.StopAll() on every map pawn
    //     currently hauling a sacrifice - unsynced.
    // `isSacrificing`/`isFilling` are both Scribe-saved ("isSacrificing"/"isFilling") and
    // gate which gizmos are even shown, so a desync here also desyncs the gizmo set itself.
    // No MP.RegisterSyncMethod anywhere in the mod.
    //
    // ProcessInput itself must NOT be registered directly - it also runs the FloatMenu-open
    // branch, which is legitimately client-local UI code and must not be broadcast to every
    // client. Registering TryCancelSacrifice instead is enough: MP's Harmony patch on it
    // intercepts the call ProcessInput already makes internally when isSacrificing is true,
    // without touching the FloatMenu-open branch.
    //
    // The prisoner float menu that branch opens calls TrySacrificePrisoner(prisoner) from its
    // option lambda: picks the first available colonist, sets `isSacrificing` and orders the
    // haul job - on the clicking client only. TrySacrificePrisoner is a named instance method
    // with a Pawn argument and is only called from that option, so registering it syncs the
    // choice without touching the local menu (ISSUES #384).
    //
    // TryCancelFillHole is overloaded (a parameterless one and a `string reason = ""` one);
    // the gizmo binds `action = new Action(TryCancelFillHole)`, which the compiler resolves
    // to the parameterless overload - disambiguate with an explicit empty argTypes array.
    //
    // FloatMenuOptionProvider_MadnessTrade ("Trade sanity for madness" on a pawn with sanity loss) starts a random mental
    // state and removes the sanity loss hediff from its option lambda on the clicking peer only. The provider only applies
    // when Call of Cthulhu - Cults is not loaded (Cults offers its own option, synced in CoCCults); synced as a delegate
    // for modlists without Cults.
    [MpCompatFor("zal.cocch")]
    public class CosmicHorrorsContinued
    {
        public CosmicHorrorsContinued(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("CosmicHorror.Building_PitChthonian");
            if (type == null)
            {
                Log.Warning("MPCompat :: CosmicHorrorsContinued - could not find type CosmicHorror.Building_PitChthonian, skipping");
                return;
            }

            MP.RegisterSyncMethod(type, "TryFillHole");
            MP.RegisterSyncMethod(type, "TryCancelFillHole", new SyncType[0]);
            MP.RegisterSyncMethod(type, "TryCancelSacrifice", new SyncType[] { typeof(string) });
            MP.RegisterSyncMethod(type, "TrySacrificePrisoner", new SyncType[] { typeof(Pawn) });

            var madnessType = AccessTools.TypeByName("CosmicHorror.FloatMenuOptionProvider_MadnessTrade");
            if (madnessType == null)
                Log.Warning("MPCompat :: CosmicHorrorsContinued - could not find CosmicHorror.FloatMenuOptionProvider_MadnessTrade, trading sanity for madness will not be synced");
            else
                MpCompat.RegisterLambdaDelegate(madnessType, "MakeOption", 0);
        }
    }
}
