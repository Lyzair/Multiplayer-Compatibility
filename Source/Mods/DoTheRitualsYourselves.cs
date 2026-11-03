using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Do The Rituals Yourselves by Woolyung</summary>
    /// <remarks>
    /// Per-ritual settings live in WorldComponent_AutoRituals (a RitualExtraData per ritual id: auto-start,
    /// policy id, ritual spot, role lists) and the ritual policies in WorldComponent_RitualPolicy. The auto-start
    /// tick reads all of it, and every window of the mod writes it straight from the UI:
    /// <list type="bullet">
    /// <item>MainTabWindow_AutoRituals: the auto-start checkbox, the policy float menu, the ritual spot
    /// assign/clear options and the Start button (RitualStarter.TryStart, which builds the lord). Its Cancel
    /// button calls LordJob_Ritual.Cancel, which MP already syncs.</item>
    /// <item>Dialog_AssignRole: drag and drop edits RitualExtraData.roles in place (the constructor also
    /// normalises the dictionary).</item>
    /// <item>Dialog_EditRitualPolicy: sliders/checkboxes write RitualPolicy fields, + inserts a policy, the
    /// delete confirmation removes one. Renaming goes through IRenameable.RenamableLabel, which MP syncs for
    /// every type it can serialise - the RitualPolicy sync worker below makes it serialisable.</item>
    /// </list>
    /// </remarks>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3511385838"/>
    /// <see href="https://github.com/Woolyung/DoTheRitualsYourselves"/>
    [MpCompatFor("Woolyung.DoTheRitualsYourselves")]
    public class DoTheRitualsYourselves
    {
        // RitualExtraData
        private static Type extraDataType;
        private static FieldInfo autoStartField;
        private static FieldInfo policyIdField;
        private static FieldInfo ritualSpotField;
        private static AccessTools.FieldRef<object, Dictionary<string, List<Pawn>>> rolesField;

        // WorldComponent_AutoRituals
        private static FastInvokeHandler autoRitualsInstance;
        private static AccessTools.FieldRef<object, IDictionary> extraDatasField;
        private static FastInvokeHandler getRitualExtraData;

        // WorldComponent_RitualPolicy / RitualPolicy
        private static FastInvokeHandler ritualPolicyInstance;
        private static AccessTools.FieldRef<object, IDictionary> policiesField;
        private static ConstructorInfo editablePolicyCtor;
        private static AccessTools.FieldRef<object, string> policyLabelField;
        private static FieldInfo selectedPolicyField;
        private static ISyncField[] policyFields;

        // Lister.Rituals.Ritual + RitualLister + RitualStarter
        private static FastInvokeHandler getRitualGroups;
        private static MethodInfo getAllRituals;
        private static FastInvokeHandler ritualPrecept;
        private static FastInvokeHandler ritualId;
        private static MethodInfo tryStartMethod;

        // Dialog_AssignRole
        private static AccessTools.FieldRef<object, object> assignRoleExtraField;
        private static AccessTools.FieldRef<object, object> assignRoleRitualField;
        private static Window trackedAssignRoleDialog;
        private static string trackedAssignRoleSignature;

        public DoTheRitualsYourselves(ModContentPack mod)
        {
            var methods = new[]
            {
                "DoTheRitualsYourselves.WorldComponents.WorldComponent_AutoRituals:WorldComponentTick",
                "DoTheRitualsYourselves.Extra.RitualExtraData:ExposeData",
            };
            PatchingUtilities.PatchUnityRand(methods);

            // Registered right away (not deferred): MP registers its IRenameable sync methods from a nested
            // ExecuteWhenFinished and only for types it can serialise by then.
            var policyType = AccessTools.TypeByName("DoTheRitualsYourselves.RitualPolicies.RitualPolicy");
            if (policyType != null)
                MP.RegisterSyncWorker<object>(SyncRitualPolicy, policyType, isImplicit: true);
            else
                Log.Warning("MPCompat :: Do The Rituals Yourselves - could not find type RitualPolicy, policy edits will not be synced");

            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            extraDataType = AccessTools.TypeByName("DoTheRitualsYourselves.Extra.RitualExtraData");
            var autoRitualsType = AccessTools.TypeByName("DoTheRitualsYourselves.WorldComponents.WorldComponent_AutoRituals");
            var policyCompType = AccessTools.TypeByName("DoTheRitualsYourselves.WorldComponents.WorldComponent_RitualPolicy");
            var policyType = AccessTools.TypeByName("DoTheRitualsYourselves.RitualPolicies.RitualPolicy");
            var editablePolicyType = AccessTools.TypeByName("DoTheRitualsYourselves.RitualPolicies.RitualPolicy_Editable");
            var ritualType = AccessTools.TypeByName("DoTheRitualsYourselves.Lister.Rituals.Ritual");
            var groupType = AccessTools.TypeByName("DoTheRitualsYourselves.Lister.Group.RitualGroup");
            var listerType = AccessTools.TypeByName("DoTheRitualsYourselves.RitualLister");
            var starterType = AccessTools.TypeByName("DoTheRitualsYourselves.Core.RitualStarter");
            var mainTabType = AccessTools.TypeByName("DoTheRitualsYourselves.Windows.MainTabWindow_AutoRituals");
            var assignRoleType = AccessTools.TypeByName("DoTheRitualsYourselves.Windows.Dialog_AssignRole");
            var editPolicyType = AccessTools.TypeByName("DoTheRitualsYourselves.Windows.Dialog_EditRitualPolicy");

            if (new[] { extraDataType, autoRitualsType, policyCompType, policyType, editablePolicyType, ritualType, groupType, listerType, starterType, mainTabType, assignRoleType, editPolicyType }.Any(t => t == null))
            {
                Log.Error("MPCompat :: Do The Rituals Yourselves - could not find one of the mod's types, its windows will not be synced");
                return;
            }

            autoStartField = AccessTools.DeclaredField(extraDataType, "autoStart");
            policyIdField = AccessTools.DeclaredField(extraDataType, "policyID");
            ritualSpotField = AccessTools.DeclaredField(extraDataType, "ritualSpot");
            rolesField = AccessTools.FieldRefAccess<Dictionary<string, List<Pawn>>>(extraDataType, "roles");

            autoRitualsInstance = MethodInvoker.GetHandler(AccessTools.PropertyGetter(autoRitualsType, "Instance"));
            extraDatasField = AccessTools.FieldRefAccess<IDictionary>(autoRitualsType, "extraDatas");
            getRitualExtraData = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(autoRitualsType, "GetRitualExtraData"));

            ritualPolicyInstance = MethodInvoker.GetHandler(AccessTools.PropertyGetter(policyCompType, "Instance"));
            policiesField = AccessTools.FieldRefAccess<IDictionary>(policyCompType, "policies");
            editablePolicyCtor = AccessTools.DeclaredConstructor(editablePolicyType, new[] { typeof(string) });
            policyLabelField = AccessTools.FieldRefAccess<string>(policyType, "label");

            getRitualGroups = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(listerType, "GetRitualGroups"));
            getAllRituals = AccessTools.DeclaredMethod(groupType, "GetAllRituals");
            ritualPrecept = MethodInvoker.GetHandler(AccessTools.PropertyGetter(ritualType, "Precept"));
            ritualId = MethodInvoker.GetHandler(AccessTools.PropertyGetter(ritualType, "Id"));
            tryStartMethod = AccessTools.DeclaredMethod(starterType, "TryStart",
                new[] { ritualType, typeof(string).MakeByRefType(), typeof(bool), typeof(bool), typeof(Map) });

            // Main tab: every write of the three RitualExtraData fields (in DoWindowContents, its float menu
            // lambdas, the targeter callback of AssignRitualSpot and ClearRitualSpot) and the Start button's
            // TryStart call are redirected to the helpers below.
            MP.RegisterSyncMethod(typeof(DoTheRitualsYourselves), nameof(SyncedSetAutoStart));
            MP.RegisterSyncMethod(typeof(DoTheRitualsYourselves), nameof(SyncedSetPolicy));
            MP.RegisterSyncMethod(typeof(DoTheRitualsYourselves), nameof(SyncedSetRitualSpot));
            MP.RegisterSyncMethod(typeof(DoTheRitualsYourselves), nameof(SyncedStartRitual));

            var mainTabTranspiler = new HarmonyMethod(typeof(DoTheRitualsYourselves), nameof(MainTabTranspiler));
            var patched = 0;
            foreach (var method in AllDeclaredMethodsWithNested(mainTabType))
            {
                if (method.IsAbstract || method.GetMethodBody() == null)
                    continue;
                var touches = PatchProcessor.ReadMethodBody(method).Any(x =>
                    (x.Key == OpCodes.Stfld && (Equals(x.Value, autoStartField) || Equals(x.Value, policyIdField) || Equals(x.Value, ritualSpotField))) ||
                    (x.Key == OpCodes.Call && Equals(x.Value, tryStartMethod)));
                if (!touches)
                    continue;
                MpCompat.harmony.Patch(method, transpiler: mainTabTranspiler);
                patched++;
            }
            if (patched == 0)
                Log.Error("MPCompat :: Do The Rituals Yourselves - found no RitualExtraData writes in MainTabWindow_AutoRituals, the main tab will not be synced");

            // Role assignment dialog: works on a private copy of the roles, the result is sent as a whole.
            MP.RegisterSyncMethod(typeof(DoTheRitualsYourselves), nameof(SyncedSetRoles));
            assignRoleExtraField = AccessTools.FieldRefAccess<object>(assignRoleType, "extra");
            assignRoleRitualField = AccessTools.FieldRefAccess<object>(assignRoleType, "ritual");
            MpCompat.harmony.Patch(AccessTools.DeclaredConstructor(assignRoleType, new[] { ritualType }),
                prefix: new HarmonyMethod(typeof(DoTheRitualsYourselves), nameof(PreAssignRoleCtor)),
                postfix: new HarmonyMethod(typeof(DoTheRitualsYourselves), nameof(PostAssignRoleCtor)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(assignRoleType, "DoWindowContents"),
                postfix: new HarmonyMethod(typeof(DoTheRitualsYourselves), nameof(PostAssignRoleDoWindowContents)));

            // Policy editor.
            selectedPolicyField = AccessTools.DeclaredField(editPolicyType, "selectedPolicy");
            policyFields = new[]
            {
                MP.RegisterSyncField(policyType, "minPawnCount").SetBufferChanges(),
                MP.RegisterSyncField(policyType, "maxNonRoleCount").SetBufferChanges(),
                MP.RegisterSyncField(policyType, "avgMood").SetBufferChanges(),
                MP.RegisterSyncField(policyType, "time").SetBufferChanges(),
                MP.RegisterSyncField(policyType, "invertTime"),
                MP.RegisterSyncField(policyType, "minQuality").SetBufferChanges(),
                MP.RegisterSyncField(policyType, "pawnHealth").SetBufferChanges(),
                MP.RegisterSyncField(policyType, "pawnMood").SetBufferChanges(),
                MP.RegisterSyncField(policyType, "exceptResting"),
                MP.RegisterSyncField(policyType, "respectAllowedArea"),
                MP.RegisterSyncField(policyType, "allowColonist"),
                MP.RegisterSyncField(policyType, "allowSlave"),
                MP.RegisterSyncField(policyType, "allowOtherIdeo"),
            };
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(editPolicyType, "DoWindowContents"),
                prefix: new HarmonyMethod(typeof(DoTheRitualsYourselves), nameof(PreEditPolicyDoWindowContents)),
                finalizer: new HarmonyMethod(typeof(DoTheRitualsYourselves), nameof(FinalizeEditPolicyDoWindowContents)));

            MP.RegisterSyncMethod(typeof(DoTheRitualsYourselves), nameof(SyncedAddPolicy));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(policyCompType, "InsertPolicy"),
                prefix: new HarmonyMethod(typeof(DoTheRitualsYourselves), nameof(PreInsertPolicy)));
            MP.RegisterSyncMethod(policyCompType, "RemovePolicy");
        }

        private static IEnumerable<MethodInfo> AllDeclaredMethodsWithNested(Type type)
        {
            foreach (var method in AccessTools.GetDeclaredMethods(type))
                yield return method;
            foreach (var nested in type.GetNestedTypes(AccessTools.all))
            foreach (var method in AllDeclaredMethodsWithNested(nested))
                yield return method;
        }

        #region Lookups

        private static object ExtraDatas() => extraDatasField(autoRitualsInstance(null));

        private static object GetExtra(int id) => getRitualExtraData(autoRitualsInstance(null), id);

        private static int? FindExtraId(object extra)
        {
            if (extra == null)
                return null;
            foreach (DictionaryEntry entry in (IDictionary)ExtraDatas())
            {
                if (ReferenceEquals(entry.Value, extra))
                    return (int)entry.Key;
            }
            return null;
        }

        private static object FindRitual(Precept_Ritual precept, int id)
        {
            foreach (var group in (IEnumerable)getRitualGroups(null))
            foreach (var ritual in (IEnumerable)getAllRituals.Invoke(group, Array.Empty<object>()))
            {
                if (ReferenceEquals(ritualPrecept(ritual), precept) && (int)ritualId(ritual) == id)
                    return ritual;
            }
            return null;
        }

        private static void SyncRitualPolicy(SyncWorker sync, ref object policy)
        {
            if (sync.isWriting)
            {
                var id = -1;
                if (policy != null)
                {
                    foreach (DictionaryEntry entry in policiesField(ritualPolicyInstance(null)))
                    {
                        if (ReferenceEquals(entry.Value, policy))
                        {
                            id = (int)entry.Key;
                            break;
                        }
                    }
                }
                sync.Write(id);
            }
            else
            {
                var id = sync.Read<int>();
                var policies = policiesField(ritualPolicyInstance(null));
                policy = id >= 0 && policies.Contains(id) ? policies[id] : null;
            }
        }

        #endregion

        #region Main tab

        private static IEnumerable<CodeInstruction> MainTabTranspiler(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            var setAutoStart = AccessTools.DeclaredMethod(typeof(DoTheRitualsYourselves), nameof(SetAutoStart));
            var setPolicy = AccessTools.DeclaredMethod(typeof(DoTheRitualsYourselves), nameof(SetPolicy));
            var setRitualSpot = AccessTools.DeclaredMethod(typeof(DoTheRitualsYourselves), nameof(SetRitualSpot));
            var tryStart = AccessTools.DeclaredMethod(typeof(DoTheRitualsYourselves), nameof(TryStartReplacement));
            var replaced = 0;

            foreach (var ci in instr)
            {
                if (ci.opcode == OpCodes.Stfld && ci.operand is FieldInfo field)
                {
                    MethodInfo target = null;
                    if (field == autoStartField)
                        target = setAutoStart;
                    else if (field == policyIdField)
                        target = setPolicy;
                    else if (field == ritualSpotField)
                        target = setRitualSpot;

                    if (target != null)
                    {
                        ci.opcode = OpCodes.Call;
                        ci.operand = target;
                        replaced++;
                    }
                }
                else if (ci.opcode == OpCodes.Call && ci.operand is MethodInfo method && method == tryStartMethod)
                {
                    ci.operand = tryStart;
                    replaced++;
                }

                yield return ci;
            }

            if (replaced == 0)
                Log.Warning($"MPCompat :: Do The Rituals Yourselves - patched {original.DeclaringType?.Name}:{original.Name} but replaced nothing");
        }

        private static bool WriteDirectly => !MP.IsInMultiplayer || MP.IsExecutingSyncCommand;

        private static void SetAutoStart(object extra, bool value)
        {
            if (WriteDirectly)
            {
                autoStartField.SetValue(extra, value);
                return;
            }
            if ((bool)autoStartField.GetValue(extra) == value)
                return;
            if (FindExtraId(extra) is { } id)
                SyncedSetAutoStart(id, value);
        }

        private static void SetPolicy(object extra, int value)
        {
            if (WriteDirectly)
            {
                policyIdField.SetValue(extra, value);
                return;
            }
            if ((int)policyIdField.GetValue(extra) == value)
                return;
            if (FindExtraId(extra) is { } id)
                SyncedSetPolicy(id, value);
        }

        private static void SetRitualSpot(object extra, Thing value)
        {
            if (WriteDirectly)
            {
                ritualSpotField.SetValue(extra, value);
                return;
            }
            var current = (Thing)ritualSpotField.GetValue(extra);
            if (current == value)
                return;
            // DoWindowContents clears a spot that is no longer spawned every frame it is drawn. The simulation
            // treats an unspawned spot as none (RitualStarter.TryStart clears it itself), so leave it alone
            // rather than sending a command per frame.
            if (value == null && current is { Spawned: false })
                return;
            if (FindExtraId(extra) is { } id)
                SyncedSetRitualSpot(id, value);
        }

        private static bool TryStartReplacement(object ritual, ref string reason, bool forced, bool simulated, Map map)
        {
            if (simulated || WriteDirectly)
            {
                var args = new object[] { ritual, reason, forced, simulated, map };
                var result = (bool)tryStartMethod.Invoke(null, args);
                reason = (string)args[1];
                return result;
            }

            SyncedStartRitual((Precept_Ritual)ritualPrecept(ritual), (int)ritualId(ritual), forced, map ?? Find.CurrentMap);
            return true;
        }

        private static void SyncedSetAutoStart(int id, bool value) => autoStartField.SetValue(GetExtra(id), value);

        private static void SyncedSetPolicy(int id, int value) => policyIdField.SetValue(GetExtra(id), value);

        private static void SyncedSetRitualSpot(int id, Thing value) => ritualSpotField.SetValue(GetExtra(id), value);

        private static void SyncedStartRitual(Precept_Ritual precept, int id, bool forced, Map map)
        {
            if (precept == null || map == null)
                return;
            var ritual = FindRitual(precept, id);
            if (ritual == null)
                return;

            var args = new object[] { ritual, "", forced, false, map };
            tryStartMethod.Invoke(null, args);
            var reason = (string)args[1];
            if (!reason.NullOrEmpty() && MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message(reason, MessageTypeDefOf.RejectInput, false);
        }

        #endregion

        #region Role assignment

        private static Dictionary<string, List<Pawn>> CloneRoles(Dictionary<string, List<Pawn>> roles)
        {
            var clone = new Dictionary<string, List<Pawn>>();
            foreach (var pair in roles)
                clone[pair.Key] = pair.Value == null ? new List<Pawn>() : new List<Pawn>(pair.Value);
            return clone;
        }

        private static string RolesSignature(Dictionary<string, List<Pawn>> roles)
        {
            var builder = new StringBuilder();
            foreach (var pair in roles)
            {
                builder.Append(pair.Key).Append(':');
                if (pair.Value != null)
                {
                    foreach (var pawn in pair.Value)
                        builder.Append(pawn?.thingIDNumber ?? -1).Append(',');
                }
                builder.Append(';');
            }
            return builder.ToString();
        }

        private static void PreAssignRoleCtor(object ritual, out Dictionary<string, List<Pawn>> __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || ritual == null)
                return;
            var extra = GetExtra((int)ritualId(ritual));
            __state = CloneRoles(rolesField(extra));
        }

        // The constructor normalises the shared roles dictionary (adds empty lists, drops unknown roles and
        // pawns no longer around) and the dialog edits it in place. Undo that on the real data, let the dialog
        // work on a copy, and send the copy whenever it differs from what was sent last.
        private static void PostAssignRoleCtor(Window __instance, Dictionary<string, List<Pawn>> __state)
        {
            if (__state == null)
                return;

            var realExtra = assignRoleExtraField(__instance);
            var realRoles = rolesField(realExtra);
            var working = Activator.CreateInstance(extraDataType);
            rolesField(working) = CloneRoles(realRoles);

            realRoles.Clear();
            foreach (var pair in __state)
                realRoles[pair.Key] = pair.Value;

            assignRoleExtraField(__instance) = working;
            trackedAssignRoleDialog = __instance;
            trackedAssignRoleSignature = RolesSignature(__state);
        }

        private static void PostAssignRoleDoWindowContents(Window __instance)
        {
            if (!MP.IsInMultiplayer || !ReferenceEquals(__instance, trackedAssignRoleDialog))
                return;

            var roles = rolesField(assignRoleExtraField(__instance));
            var signature = RolesSignature(roles);
            if (signature == trackedAssignRoleSignature)
                return;
            trackedAssignRoleSignature = signature;

            var keys = new string[roles.Count];
            var counts = new int[roles.Count];
            var pawns = new List<Pawn>();
            var index = 0;
            foreach (var pair in roles)
            {
                keys[index] = pair.Key;
                counts[index] = pair.Value?.Count ?? 0;
                if (pair.Value != null)
                    pawns.AddRange(pair.Value);
                index++;
            }

            SyncedSetRoles((int)ritualId(assignRoleRitualField(__instance)), keys, counts, pawns);
        }

        private static void SyncedSetRoles(int id, string[] keys, int[] counts, List<Pawn> pawns)
        {
            var roles = rolesField(GetExtra(id));
            roles.Clear();
            var pawnIndex = 0;
            for (var i = 0; i < keys.Length; i++)
            {
                var list = new List<Pawn>();
                for (var j = 0; j < counts[i] && pawnIndex < pawns.Count; j++, pawnIndex++)
                {
                    if (pawns[pawnIndex] != null)
                        list.Add(pawns[pawnIndex]);
                }
                roles[keys[i]] = list;
            }
        }

        #endregion

        #region Policy editor

        private static void PreEditPolicyDoWindowContents(Window __instance, ref bool __state)
        {
            if (!MP.IsInMultiplayer)
                return;
            var policy = selectedPolicyField.GetValue(__instance);
            if (policy == null)
                return;

            MP.WatchBegin();
            __state = true;
            foreach (var field in policyFields)
                field.Watch(policy);
        }

        private static void FinalizeEditPolicyDoWindowContents(bool __state)
        {
            if (__state)
                MP.WatchEnd();
        }

        private static bool PreInsertPolicy(object policy)
        {
            if (WriteDirectly)
                return true;
            SyncedAddPolicy(policy == null ? "" : policyLabelField(policy));
            return false;
        }

        private static void SyncedAddPolicy(string label)
        {
            var policy = editablePolicyCtor.Invoke(new object[] { label });
            AccessTools.DeclaredMethod(ritualPolicyInstance(null).GetType(), "InsertPolicy").Invoke(ritualPolicyInstance(null), new[] { policy });
        }

        #endregion
    }
}
