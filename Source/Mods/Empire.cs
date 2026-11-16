using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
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
    // the enclosing static Harmony patch method. The 1.6 build had them as lambdas 1 and 2 of
    // Postfix and of TryAddOffenseDraftGizmo; the 1.7 build moved them into MakeDraftToggle /
    // HookUndraftToggle with captures a sync delegate cannot carry - see PatchPawnDraftGizmos.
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

        // Each part on its own: on 1.7 the first one threw (lambda ordinals of a refactored
        // PawnDraftGizmos) and took every later registration in this post-long-event action with it.
        private static void Init()
        {
            foreach (var (patch, name) in new (Action, string)[]
                     {
                         (PatchPawnDraftGizmos, "draft gizmos"),
                         (PatchFCPolicyBehaviorFeudal, "feudal mercenary request"),
                         (PatchCompPowerEmpire, "empire power output"),
                         (PatchSettlementMilitary, "defend colony"),
                         (PatchOffenseControls, "offense controls"),
                         (PatchFactionInteraction, "faction interaction"),
                         (PatchExclusiveSpots, "tax and capital spots"),
                     })
            {
                try
                {
                    patch();
                }
                catch (Exception e)
                {
                    Log.Error($"MPCompat :: Empire - failed to patch {name}: {e}");
                }
            }
        }

        // Since the 1.7 refactor PawnDraftGizmos builds its toggles in two helpers:
        //   MakeDraftToggle(pawn, bf, groupKey)  - draft an Empire defender/attacker: SetFaction to
        //       the player, draft, bf.draftedNPCs.Add. Lambda closes over pawn and a
        //       BattlefieldContext (no sync worker).
        //   HookUndraftToggle(ref result, found, draftedNPCs, isRejoinLordJob, beforeRejoin) -
        //       replaces the vanilla draft toggle's action to hand the pawn back. Closes over three
        //       delegates, which a sync delegate cannot carry (they arrive null).
        // So neither is synced as a delegate. A prefix on each toggle action sends the pawn and
        // which action it was; inside the command every peer rebuilds the pawn's gizmos (the
        // postfix derives them from synced state) and runs the matching toggle there.
        private static void PatchPawnDraftGizmos()
        {
            var type = AccessTools.TypeByName("FactionColonies.PawnDraftGizmos");
            if (type == null)
            {
                Log.Warning("MPCompat :: Empire - could not find type FactionColonies.PawnDraftGizmos, skipping");
                return;
            }

            if (AccessTools.DeclaredMethod(type, "MakeDraftToggle") == null)
            {
                // Pre-refactor builds: the toggles were lambdas 1 and 2 of both patch methods,
                // capturing only syncable locals.
                MpCompat.RegisterLambdaDelegate(type, "Postfix", 1, 2);
                MpCompat.RegisterLambdaDelegate(type, "TryAddOffenseDraftGizmo", 1, 2);
                return;
            }

            RegisterGizmoAction(VoidLambda(type, "MakeDraftToggle"), "pawn");
            RegisterGizmoAction(VoidLambda(type, "HookUndraftToggle"), "found");
        }

        // The single parameterless void lambda of a method - the toggle action; the others are
        // isActive getters and predicates.
        private static MethodInfo VoidLambda(Type type, string method)
        {
            var parentId = MpMethodUtil.GetMethodDebugId(AccessTools.DeclaredMethod(type, method));
            var candidates = type.GetNestedTypes(AccessTools.all)
                .Where(t => t.Name.StartsWith($"<>c__DisplayClass{parentId}_"))
                .SelectMany(AccessTools.GetDeclaredMethods)
                .Concat(AccessTools.GetDeclaredMethods(type))
                .Where(m => m.Name.StartsWith($"<{method}>b__") && m.ReturnType == typeof(void) && m.GetParameters().Length == 0)
                .ToArray();
            if (candidates.Length != 1)
                throw new Exception($"expected one void lambda in {type}::{method}, found {candidates.Length}");
            return candidates[0];
        }

        // Toggle/command actions synced by re-deriving the gizmo on every peer, keyed by the
        // lambda's declaring type (generic definition) and name.
        private static readonly List<MethodInfo> gizmoActions = [];
        private static readonly Dictionary<string, (int index, AccessTools.FieldRef<object, Thing> thing)> gizmoActionByKey = [];
        private static bool gizmoActionSyncRegistered;

        private static string ActionKey(MethodInfo m)
        {
            var declaring = m.DeclaringType!;
            if (declaring.IsGenericType)
                declaring = declaring.GetGenericTypeDefinition();
            return declaring.FullName + "::" + m.Name;
        }

        // thingField: the captured field holding the gizmo's owner, null when the lambda is an
        // instance method of the owner itself.
        private static void RegisterGizmoAction(MethodInfo lambda, string thingField)
        {
            if (!gizmoActionSyncRegistered)
            {
                MP.RegisterSyncMethod(typeof(Empire), nameof(SyncedGizmoAction)).CancelIfAnyArgNull();
                gizmoActionSyncRegistered = true;
            }

            var key = ActionKey(lambda);
            if (!gizmoActionByKey.ContainsKey(key))
            {
                gizmoActions.Add(lambda);
                gizmoActionByKey[key] = (gizmoActions.Count - 1,
                    thingField == null ? null : AccessTools.FieldRefAccess<Thing>(lambda.DeclaringType, thingField));
            }

            MpCompat.harmony.Patch(lambda, prefix: new HarmonyMethod(typeof(Empire), nameof(PreGizmoAction)));
        }

        private static bool PreGizmoAction(object __instance, MethodBase __originalMethod)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (!gizmoActionByKey.TryGetValue(ActionKey((MethodInfo)__originalMethod), out var action))
                return true;

            var thing = action.thing == null ? __instance as Thing : action.thing(__instance);
            if (thing == null)
                return true;

            SyncedGizmoAction(thing, action.index);
            return false;
        }

        private static void SyncedGizmoAction(Thing thing, int index)
        {
            if (index < 0 || index >= gizmoActions.Count)
                return;

            var key = ActionKey(gizmoActions[index]);
            foreach (var gizmo in thing.GetGizmos())
            {
                var del = gizmo switch
                {
                    Command_Toggle toggle => (Delegate)toggle.toggleAction,
                    Command_Action command => command.action,
                    _ => null,
                };
                if (del?.Method is not { } method || ActionKey(method) != key)
                    continue;

                del.DynamicInvoke();
                return;
            }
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
        // bf.endingBattle and calls bf.EndOffense via a queued long event (Multiplayer holds the
        // tick while a long event is queued, so it runs at the same tick on every peer). Both
        // lambdas close over captured locals (bf/caravan, and bf) - unsynced. ("Watch Battle" in
        // the same GetGizmos is a camera jump only - not registered.)
        // BattlefieldContext is a plain IExposable with no sync worker, so the delegates could not
        // be sent (#52); it is synced as its tile, the key of
        // FindFC.MilitaryManager.battlefields (one context per battle tile).
        private static void PatchOffenseControls()
        {
            var type = AccessTools.TypeByName("FactionColonies.WorldObjectComp_OffenseControls");
            var bfType = AccessTools.TypeByName("FactionColonies.BattlefieldContext");
            var managerGetter = AccessTools.PropertyGetter("FactionColonies.FindFC:MilitaryManager");
            if (type == null || bfType == null || managerGetter == null)
            {
                Log.Warning("MPCompat :: Empire - could not find WorldObjectComp_OffenseControls, BattlefieldContext or FindFC.MilitaryManager, skipping");
                return;
            }

            getMilitaryManager = AccessTools.MethodDelegate<Func<object>>(managerGetter);
            getBattlefield = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(managerGetter.ReturnType, "GetBattlefield", [typeof(PlanetTile)]));
            battlefieldTile = AccessTools.FieldRefAccess<PlanetTile>(bfType, "tile");
            MP.RegisterSyncWorker<object>(SyncBattlefieldContext, bfType);

            MpCompat.RegisterLambdaDelegate(type, "GetCaravanGizmos", 0)[0].CancelIfAnyFieldNull();
            MpCompat.RegisterLambdaDelegate(type, "GetGizmos", 0)[0].CancelIfAnyFieldNull();
        }

        private static Func<object> getMilitaryManager;
        private static FastInvokeHandler getBattlefield;
        private static AccessTools.FieldRef<object, PlanetTile> battlefieldTile;

        private static void SyncBattlefieldContext(SyncWorker sync, ref object bf)
        {
            if (sync.isWriting)
            {
                sync.Write(bf == null ? PlanetTile.Invalid : battlefieldTile(bf));
                return;
            }

            var tile = sync.Read<PlanetTile>();
            var manager = tile.Valid ? getMilitaryManager() : null;
            bf = manager == null ? null : getBattlefield(manager, tile);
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

        // Building_TaxSpot / Building_CapitalSpot toggles set isActive (and deactivate the other
        // spots; the capital one also writes FactionFC.capitalLocation) directly - unsynced. Since
        // the 1.7 refactor the toggle lives in their generic base Building_ExclusiveSpot<TSelf>
        // (GetGizmos lambda 1, after the isActive getter). Its code is shared between both
        // instantiations, so it is synced through the gizmo-action prefix (keyed per generic
        // definition) rather than MP.RegisterSyncMethod on one closed method.
        private static void PatchExclusiveSpots()
        {
            foreach (var spotName in new[] { "FactionColonies.Building_TaxSpot", "FactionColonies.Building_CapitalSpot" })
            {
                var spot = AccessTools.TypeByName(spotName);
                if (spot == null)
                {
                    Log.Warning($"MPCompat :: Empire - could not find type {spotName}, skipping");
                    continue;
                }

                var owner = spot.BaseType is { IsGenericType: true } baseType &&
                            baseType.GetGenericTypeDefinition().Name.StartsWith("Building_ExclusiveSpot")
                    ? baseType
                    : spot; // pre-refactor: the toggle was the spot's own GetGizmos lambda 1
                RegisterGizmoAction(MpMethodUtil.GetLambda(owner, "GetGizmos", lambdaOrdinal: 1), null);
            }
        }
    }
}
