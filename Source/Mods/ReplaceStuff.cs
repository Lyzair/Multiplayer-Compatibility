using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    // Replace Stuff - Continued (memegoddess.replacestuff), a republish of alextd's
    // <see href="https://github.com/alextd/RimWorld-ReplaceStuff"/>
    //
    // Root cause:
    // Designator_ReplaceStuff (Source/Replace/DesignatorReplaceStuff.cs) stores the
    // player's chosen replacement ThingDef in a private `stuffDef` field, set via
    // ProcessInput()'s float menu, then read by DesignateSingleCell -> FindReplace ->
    // ChooseReplace -> DoReplace to decide what to actually build. MP only has a
    // generic catch-all SyncWorker for the Designator base type (see
    // Source/Client/Syncing/Dict/SyncDictRimWorld.cs) that just
    // reconstructs the designator via its default constructor and drops any subclass
    // state - which for this designator means `stuffDef` always resets to WoodLog
    // (ResetStuffToDefault(), called from the constructor) on the synced execution
    // path, no matter what the player actually picked in the float menu. Every client
    // reconstructs identically, so it isn't a desync, just "replace with wood" no
    // matter the UI selection - still wrong enough to be worth a real compat patch.
    //
    // Fix: register an explicit SyncWorker for Designator_ReplaceStuff that syncs the
    // private stuffDef field across, same pattern as DubsBadHygiene's
    // Designator_AreaPlaceFertilizer/Designator_RemovePlumbing in
    // Multiplayer-Compatibility's BadHygiene.cs.
    [MpCompatFor("memegoddess.replacestuff")]
    public class ReplaceStuff
    {
        public ReplaceStuff(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("Replace_Stuff.Designator_ReplaceStuff");
            if (type == null)
            {
                Log.Warning("MPCompat :: ReplaceStuff - could not find Designator_ReplaceStuff, skipping");
                return;
            }

            var stuffDefField = AccessTools.FieldRefAccess<ThingDef>(type, "stuffDef");

            MP.RegisterSyncWorker<Designator>((SyncWorker sync, ref Designator designator) =>
            {
                if (sync.isWriting)
                    sync.Write(stuffDefField(designator));
                else
                    stuffDefField(designator) = sync.Read<ThingDef>();
            }, type, shouldConstruct: true);
        }
    }
}
