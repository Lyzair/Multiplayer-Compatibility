using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Mass Graves (Continued) (pyrce.mass.graves.continued)
    //
    // Building_MassGrave.GetGizmos (1.6/Source/Building_MassGrave.cs) yields a
    // "Destroy corpses" Command_Action whose action is `delegate { DeleteCorpses(); }`.
    // DeleteCorpses() calls `innerContainer.ClearAndDestroyContents()` directly - unsynced,
    // no MP.RegisterSyncMethod anywhere in the mod.
    //
    // The lambda captures only `this` (DeleteCorpses is an instance method, no outer
    // locals) - compiles as a private instance method with no display class. It's the only
    // lambda in GetGizmos - ordinal 0.
    [MpCompatFor("pyrce.mass.graves.continued")]
    public class MassGravesContinued
    {
        public MassGravesContinued(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("MassGravesContinued.Building_MassGrave");
            if (type == null)
            {
                Log.Warning("MPCompat :: MassGravesContinued - could not find type MassGravesContinued.Building_MassGrave, skipping");
                return;
            }

            MpCompat.RegisterLambdaMethod(type, "GetGizmos", 0);
        }
    }
}
