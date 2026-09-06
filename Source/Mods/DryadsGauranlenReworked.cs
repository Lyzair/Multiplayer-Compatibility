using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Dryads & Gauranlen Trees Reworked (redmattis.dryads)
    //
    // Root cause: CompNewTreeConnection.CompGetGizmosExtra() (in
    // Dryad/CompNewTreeConnection.cs - the mod ships no
    // source, this is a decompile) - a subclass of the vanilla Ideology CompTreeConnection - adds
    // a "Sever Connection" Command_Action bound directly to the real instance method
    // DeleteConnection() (`action = DeleteConnection`, not a lambda). DeleteConnection removes
    // each connected dryad's tier hediff, removes the connected pawn's hediff, and clears the
    // comp's own `connectedPawn`/`nextUntornTick` fields (base CompTreeConnection state, read back
    // by ConnectedPawn/CompTick and Scribe-saved) - with no MP.RegisterSyncMethod anywhere, so
    // severing the connection only actually applies on the clicking client.
    [MpCompatFor("redmattis.dryads")]
    public class DryadsGauranlenReworked
    {
        public DryadsGauranlenReworked(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("Dryad.CompNewTreeConnection");
            if (type == null)
            {
                Log.Warning("MPCompat :: DryadsGauranlenReworked - could not find type Dryad.CompNewTreeConnection, skipping");
                return;
            }

            MP.RegisterSyncMethod(AccessTools.Method(type, "DeleteConnection"));
        }
    }
}
