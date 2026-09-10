using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Dynamic Anime Combat (tiuchnir.dac)
    //
    // Root cause: two ThingComps each add one gizmo whose action lambda mutates Scribe-saved comp
    // state directly, with no MP.RegisterSyncMethod* anywhere (mod ships no source, both files are
    // decompiles under DynamicAnimeCombat.Components/):
    //
    //  - CompHoldFormation.CompGetGizmosExtra() adds a "Hold Formation" Command_Toggle whose
    //    toggleAction lambda flips `_holdFormation` directly. `_holdFormation` is Scribe-saved
    //    (PostExposeData, "holdFormation") and read by combat AI to decide whether the pawn holds
    //    formation - not cosmetic.
    //  - CompForceExchange.CompGetGizmosExtra() adds a "Force Exchange" Command_Action whose action
    //    lambda calls the private instance method TryForceExchange(), which redistributes an
    //    ability-cooldown between the pawn and its current job target (SetCooldownTicks on both
    //    pawns) - a real simulation mutation affecting two pawns' combat cooldowns.
    //
    // Both lambdas capture only `this` (confirmed via ilspycmd -l c against the built
    // DynamicAnimeCombat.dll, Steam Workshop item 3775675828/1.6/Assemblies/
    // DynamicAnimeCombat.dll: neither CompHoldFormation nor CompForceExchange has a
    // <>c__DisplayClass, only the iterator state machine for CompGetGizmosExtra itself), so they
    // compile to plain private instance methods - registered via RegisterLambdaMethod, not
    // RegisterLambdaDelegate.
    //
    // CompHoldFormation.CompGetGizmosExtra contains two lambdas, in source order: ordinal 0 is the
    // Command_Toggle's isActive getter (`() => _holdFormation`), ordinal 1 is its toggleAction.
    // Only ordinal 1 mutates state; syncing ordinal 0 sends a command every frame the gizmo is
    // drawn and leaves the toggle itself unsynced. CompForceExchange.CompGetGizmosExtra has a
    // single lambda, its Command_Action action, so ordinal 0 is correct there.
    [MpCompatFor("tiuchnir.dac")]
    public class DynamicAnimeCombat
    {
        public DynamicAnimeCombat(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var holdFormationType = AccessTools.TypeByName("DynamicAnimeCombat.Components.CompHoldFormation");
            if (holdFormationType == null)
            {
                Log.Warning("MPCompat :: DynamicAnimeCombat - could not find type DynamicAnimeCombat.Components.CompHoldFormation, skipping");
            }
            else
            {
                MpCompat.RegisterLambdaMethod(holdFormationType, "CompGetGizmosExtra", MethodType.Normal, 1);
            }

            var forceExchangeType = AccessTools.TypeByName("DynamicAnimeCombat.Components.CompForceExchange");
            if (forceExchangeType == null)
            {
                Log.Warning("MPCompat :: DynamicAnimeCombat - could not find type DynamicAnimeCombat.Components.CompForceExchange, skipping");
            }
            else
            {
                MpCompat.RegisterLambdaMethod(forceExchangeType, "CompGetGizmosExtra", MethodType.Normal, 0);
            }
        }
    }
}
