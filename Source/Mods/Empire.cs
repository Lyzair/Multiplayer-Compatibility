using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Empire - 1.6 Continued (matathias.empire)
    // <see href="https://github.com/Sokyran/Empire-1_6-Continued"/>
    //
    // FactionColonies.PawnDraftGizmos (Postfix on Pawn.GetGizmos, in 1.6/Source/Core/
    // FactionColonies/HarmonyPatches/GizmosPatches.cs) adds draft/undraft Command_Toggles to
    // Empire defenders/attackers mid-battle. Each toggleAction lambda calls
    // Pawn.SetFaction directly (a Scribe-saved field) plus follow-on state (drafter.Drafted,
    // MilitaryComp.draftedNPCs / BattlefieldContext.draftedNPCs, lord membership) with no
    // MP.RegisterSyncMethod anywhere in the mod - same unsynced-gizmo-action shape as
    // KeyzAllowUtilities/TabulaRasa/etc. Four lambdas across two enclosing methods, all
    // compiler-generated instance methods closing over locals (pawn/found/p, milComp/bf) from
    // the enclosing static Harmony patch method - RegisterLambdaDelegate, not
    // RegisterLambdaMethod. Ordinals confirmed via ilspycmd -il against
    // 1.6/Assemblies/Empire.dll.
    //
    // Postfix(ref Pawn __instance, ref IEnumerable<Gizmo> __result) - defense draft/undraft:
    //   ordinal 0 = isActive lambda () => false (non-mutating, not registered)
    //   ordinal 1 = draft toggleAction (DisplayClass0_0, closes over pawn/milComp) - SetFaction
    //   ordinal 2 = undraft toggleAction (DisplayClass0_1, closes over found/milComp) - SetFaction
    //   ordinal 3 = Lord predicate used by the undraft body, not itself a gizmo action
    //
    // TryAddOffenseDraftGizmo(Pawn pawn, BattlefieldContext bf, ref IEnumerable<Gizmo> result) -
    // offense mirror:
    //   ordinal 0 = isActive lambda () => false (non-mutating, not registered)
    //   ordinal 1 = draft toggleAction (DisplayClass1_1, closes over p/bf) - SetFaction
    //   ordinal 2 = undraft toggleAction (DisplayClass1_2, closes over found/bf) - SetFaction
    //   ordinal 3 = Lord predicate, not itself a gizmo action
    //
    // A separate lead in the same sweep, FCPolicyBehavior_Feudal.GetMainTabActionButtons
    // (1.6/Source/Core/FactionColonies/Settlements/Behaviors/FCPolicyBehavior_Feudal.cs), is a
    // main-tab button (not a gizmo) whose onClick lambda spawns and SetFactions a mercenary
    // pawn directly - handled separately below since it's a different enclosing shape (an
    // iterator method's yield-returned lambda, capturing only `this`).
    //
    // Finishing-pass part 2 (same 2026-08-30 sweep, remaining files): six more instances of the
    // same shape, confirmed via ilspycmd -il against the same DLL:
    //
    //  - CompPowerEmpire.CompGetGizmosExtra (Comps/FCPower.cs) - "Set as Empire power output"
    //    Command_Action sets FactionFC.powerOutput directly. Lambda b__2_0 is an instance method
    //    directly on CompPowerEmpire (no display class, captures only `this`) -
    //    RegisterLambdaMethod.
    //  - WorldObjectComp_SettlementMilitary.DefendColonyAction / DefendColonyCaravan
    //    (Comps/SettlementMilitary.cs) - "Defend Colony" gizmo/caravan-option calls StartDefence,
    //    which mutates MilitaryOperation.phase and BattlefieldContext state. DefendColonyAction's
    //    b__60_0 is an instance method directly on the type (captures only `this`) -
    //    RegisterLambdaMethod. DefendColonyCaravan's b__0 closes over a captured `caravan` local
    //    (DisplayClass63_0) - RegisterLambdaDelegate.
    //  - WorldObjectComp_OffenseControls.GetCaravanGizmos / GetGizmos (Comps/OffenseControls.cs) -
    //    "Join Attack" (GetCaravanGizmos b__0, DisplayClass1_0, closes over bf/caravan) calls
    //    BattlefieldContext.CaravanJoinAttack directly; "Withdraw" (GetGizmos b__0,
    //    DisplayClass3_0, closes over bf) sets bf.endingBattle and calls bf.EndOffense via a
    //    queued long event. Both RegisterLambdaDelegate. (GetGizmos b__3, "Watch Battle", is a
    //    camera jump only - not a finding.)
    //  - WorldObjectComp_FactionInteraction.PeacefulAction (Comps/FactionInteraction.cs) -
    //    "Increase Relations" gizmo calls FactionFC.SendDiplomaticEnvoy directly. b__0
    //    (DisplayClass3_0, closes over factionFC/faction - both parameters of the static factory
    //    method) - RegisterLambdaDelegate. (HostileAction's lambda only opens
    //    Dialog_AttackSettlement - not a finding.)
    //  - Building_TaxSpot.GetGizmos / Building_CapitalSpot.GetGizmos (Buildings/*.cs) - toggle
    //    gizmos set IsActiveTaxDeliverySpot / IsActiveCapitalSpot directly (Scribe-saved fields;
    //    the capital toggle also writes FactionFC.capitalLocation). Both toggleAction lambdas
    //    (ordinal 1, after the ordinal-0 isActive getter) are instance methods directly on their
    //    respective types (no display class, capture only `this`) - RegisterLambdaMethod.
    [MpCompatFor("matathias.empire")]
    public class Empire
    {
        public Empire(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            PatchPawnDraftGizmos();
            PatchFCPolicyBehaviorFeudal();
            PatchCompPowerEmpire();
            PatchSettlementMilitary();
            PatchOffenseControls();
            PatchFactionInteraction();
            PatchTaxSpot();
            PatchCapitalSpot();
        }

        private static void PatchPawnDraftGizmos()
        {
            var type = AccessTools.TypeByName("FactionColonies.PawnDraftGizmos");
            if (type == null)
            {
                Log.Warning("MPCompat :: Empire - could not find type FactionColonies.PawnDraftGizmos, skipping");
                return;
            }

            // Defense draft/undraft toggles.
            MpCompat.RegisterLambdaDelegate(type, "Postfix", 1, 2);
            // Offense mirror draft/undraft toggles.
            MpCompat.RegisterLambdaDelegate(type, "TryAddOffenseDraftGizmo", 1, 2);
        }

        // FCPolicyBehavior_Feudal.GetMainTabActionButtons's "Request Mercenary" onClick lambda
        // (yield-returned from an iterator method) generates a raid Pawn via
        // PawnGenerator.GeneratePawn, arrives it onto the map via
        // PawnsArrivalModeWorker_EdgeWalkIn, and calls pawn.SetFaction(Faction.OfPlayer) -
        // entirely unsynced. The lambda captures only `this` (mercenaryCooldown and the
        // Ext<FCPolicyBehaviorExt_Feudal>() extension lookup are both instance members, no outer
        // locals besides the FCPolicyBehavior_Feudal instance itself), so it compiles as a
        // private instance method with no display class - RegisterLambdaMethod, not
        // RegisterLambdaDelegate. GetMainTabActionButtons is an iterator (yield return), whose
        // enclosing method the lambda still closes over directly per Roslyn's lambda-caching
        // rules for `this`-only captures.
        private static void PatchFCPolicyBehaviorFeudal()
        {
            var type = AccessTools.TypeByName("FactionColonies.FCPolicyBehavior_Feudal");
            if (type == null)
            {
                Log.Warning("MPCompat :: Empire - could not find type FactionColonies.FCPolicyBehavior_Feudal, skipping");
                return;
            }

            MpCompat.RegisterLambdaMethod(type, "GetMainTabActionButtons", 0);
        }

        // CompPowerEmpire.CompGetGizmosExtra's "Set as Empire power output" Command_Action sets
        // FindFC.FactionComp.powerOutput directly - entirely unsynced. The lambda captures only
        // `this` (parent is an instance member), so it compiles as a private instance method
        // with no display class.
        private static void PatchCompPowerEmpire()
        {
            var type = AccessTools.TypeByName("FactionColonies.CompPowerEmpire");
            if (type == null)
            {
                Log.Warning("MPCompat :: Empire - could not find type FactionColonies.CompPowerEmpire, skipping");
                return;
            }

            MpCompat.RegisterLambdaMethod(type, "CompGetGizmosExtra", 0);
        }

        // WorldObjectComp_SettlementMilitary.DefendColonyAction / DefendColonyCaravan's "Defend
        // Colony" gizmo/caravan-option call StartDefence, which mutates MilitaryOperation.phase
        // (op.BeginEngagement()) and BattlefieldContext state (bf.StartDefense) - unsynced.
        // DefendColonyAction's lambda captures only `this` (instance method, no display class);
        // DefendColonyCaravan's closes over a captured `caravan` local (DisplayClass63_0).
        private static void PatchSettlementMilitary()
        {
            var type = AccessTools.TypeByName("FactionColonies.WorldObjectComp_SettlementMilitary");
            if (type == null)
            {
                Log.Warning("MPCompat :: Empire - could not find type FactionColonies.WorldObjectComp_SettlementMilitary, skipping");
                return;
            }

            MpCompat.RegisterLambdaMethod(type, "DefendColonyAction", 0);
            MpCompat.RegisterLambdaDelegate(type, "DefendColonyCaravan", 0);
        }

        // WorldObjectComp_OffenseControls: "Join Attack" (GetCaravanGizmos) calls
        // BattlefieldContext.CaravanJoinAttack directly; "Withdraw" (GetGizmos) sets
        // bf.endingBattle and calls bf.EndOffense via a queued long event. Both lambdas close
        // over captured locals (bf, and bf/caravan respectively) - unsynced. ("Watch Battle" in
        // the same GetGizmos, ordinal 3, is a camera jump only - not registered.)
        private static void PatchOffenseControls()
        {
            var type = AccessTools.TypeByName("FactionColonies.WorldObjectComp_OffenseControls");
            if (type == null)
            {
                Log.Warning("MPCompat :: Empire - could not find type FactionColonies.WorldObjectComp_OffenseControls, skipping");
                return;
            }

            MpCompat.RegisterLambdaDelegate(type, "GetCaravanGizmos", 0);
            MpCompat.RegisterLambdaDelegate(type, "GetGizmos", 0);
        }

        // WorldObjectComp_FactionInteraction.PeacefulAction's "Increase Relations" gizmo calls
        // FactionFC.SendDiplomaticEnvoy directly - unsynced. The lambda closes over the static
        // factory method's factionFC/faction parameters (DisplayClass3_0). (HostileAction's
        // lambda only opens Dialog_AttackSettlement - not a finding.)
        private static void PatchFactionInteraction()
        {
            var type = AccessTools.TypeByName("FactionColonies.WorldObjectComp_FactionInteraction");
            if (type == null)
            {
                Log.Warning("MPCompat :: Empire - could not find type FactionColonies.WorldObjectComp_FactionInteraction, skipping");
                return;
            }

            MpCompat.RegisterLambdaDelegate(type, "PeacefulAction", 0);
        }

        // Building_TaxSpot.GetGizmos's toggle sets isActiveTaxDeliverySpot (and disables other
        // tax spots) directly - unsynced. Ordinal 1 (after the ordinal-0 isActive getter); an
        // instance method directly on the type, no display class.
        private static void PatchTaxSpot()
        {
            var type = AccessTools.TypeByName("FactionColonies.Building_TaxSpot");
            if (type == null)
            {
                Log.Warning("MPCompat :: Empire - could not find type FactionColonies.Building_TaxSpot, skipping");
                return;
            }

            MpCompat.RegisterLambdaMethod(type, "GetGizmos", 1);
        }

        // Building_CapitalSpot.GetGizmos's toggle sets isActiveCapitalSpot (and, via
        // SetAsEmpireCapital, FactionFC.capitalLocation) directly - unsynced. Same shape as
        // Building_TaxSpot: ordinal 1, instance method, no display class.
        private static void PatchCapitalSpot()
        {
            var type = AccessTools.TypeByName("FactionColonies.Building_CapitalSpot");
            if (type == null)
            {
                Log.Warning("MPCompat :: Empire - could not find type FactionColonies.Building_CapitalSpot, skipping");
                return;
            }

            MpCompat.RegisterLambdaMethod(type, "GetGizmos", 1);
        }
    }
}
