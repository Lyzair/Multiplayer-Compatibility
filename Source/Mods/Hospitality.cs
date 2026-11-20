using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Hospitality by Orion</summary>
    /// <see href="https://github.com/OrionFive/Hospitality"/>
    /// <see href="https://steamcommunity.com/workshop/filedetails/?id=753498552"/>
    [MpCompatFor("Orion.Hospitality")]
    public class Hospitality
    {
        // Static caches cleared on game load/resync: CompUtility.guestComps, RelationUtility.relationCache,
        // GenericUtility.travelDaysCache (1.6) / travelTicksCache (1.7), GuestUtility.relatedCache.
        // Hospitality's 1.7 build (1.1.9) made guestComps and relationCache ConditionalWeakTables, which are
        // no IDictionary; the caches are read as object and cleared through their own Clear().
        private static readonly List<FieldInfo> cacheFields = new();
        private static AccessTools.FieldRef<int> relatedCacheNextClearTickField;

        // CompUtility
        private static FastInvokeHandler compGuestMethod;
        // Multiplayer
        private static AccessTools.FieldRef<ISyncField[]> syncFields;

        public Hospitality(ModContentPack mod)
        {
            // TODO: Check Hospitality.Patches.MinifiedThing_Patch.DrawAt:Prefix, specifically the HospitalityModBase.RegisterTickAction call

            LongEventHandler.ExecuteWhenFinished(LatePatch);

            // Alerts
            {
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod("Hospitality.Alert_Guest:GetReport"),
                    prefix: new HarmonyMethod(typeof(Hospitality), nameof(NoAlertInMp)));
            }

            // Gizmos
            {
                MP.RegisterSyncMethod(AccessTools.DeclaredMethod("Hospitality.CompVendingMachine:SetEmptyThreshold"));
            }

            // Guest join request letter (IncidentWorker_HappyGuestJoins). Option_Accept's lambda
            // (<get_Option_Accept>b__7_0, ordinal 0, captures only the letter) recruits the guest via
            // GuestUtility.Adopt and removes the letter; Multiplayer does not sync mod letter types,
            // so the guest joined on the clicking peer only. The whole lambda is synced so the
            // letter goes away everywhere; its CameraJumper.TryJump stays with the issuing player.
            // Reject is vanilla's ChoiceLetter.Option_Reject, which Multiplayer already syncs.
            {
                var type = AccessTools.TypeByName("Hospitality.ChoiceLetter_GuestJoinRequest");
                var accept = MpMethodUtil.GetLambda(type, "Option_Accept", MethodType.Getter, null, 0);
                ChoiceLetterSync.RegisterOptionMethod(accept);
                MpCompat.harmony.Patch(accept, transpiler: new HarmonyMethod(typeof(Hospitality), nameof(JumpOnlyForIssuerTranspiler)));
            }

            // Visitor arrival "may we come" dialog. ShowAskMayComeDialog runs inside the visitor
            // incident on every peer and opens a Dialog_NodeTree whose options (allow, refuse,
            // refuse until guest beds exist, don't ask again) spawn the group, reschedule the visit
            // or write the map component - and nothing synced the button press, so only the clicking
            // peer's colony got the visitors. Registering the opener makes Multiplayer send the
            // pressed option's index and press it on every peer's copy of the dialog.
            MP.RegisterSyncDialogNodeTree(AccessTools.DeclaredMethod("Hospitality.IncidentWorker_VisitorGroup:ShowAskMayComeDialog"));
        }

        private static IEnumerable<CodeInstruction> JumpOnlyForIssuerTranspiler(IEnumerable<CodeInstruction> instr, MethodBase baseMethod)
            => instr.ReplaceMethod(
                AccessTools.DeclaredMethod(typeof(CameraJumper), nameof(CameraJumper.TryJump), new[] { typeof(IntVec3), typeof(Map), typeof(CameraJumper.MovementMode) }),
                AccessTools.DeclaredMethod(typeof(Hospitality), nameof(TryJumpForIssuer)),
                baseMethod,
                expectedReplacements: 1);

        private static void TryJumpForIssuer(IntVec3 cell, Map map, CameraJumper.MovementMode mode)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand || MP.IsExecutingSyncCommandIssuedBySelf)
                CameraJumper.TryJump(cell, map, mode);
        }

        private static void LatePatch()
        {
            // Cache
            {
                AddCacheField("Hospitality.Utilities.CompUtility", "guestComps");
                AddCacheField("Hospitality.Utilities.RelationUtility", "relationCache");
                AddCacheField("Hospitality.Utilities.GenericUtility", "travelDaysCache", "travelTicksCache");
                AddCacheField("Hospitality.Utilities.GuestUtility", "relatedCache");

                var type = AccessTools.TypeByName("Hospitality.Utilities.GuestUtility");
                relatedCacheNextClearTickField = AccessTools.StaticFieldRefAccess<int>(AccessTools.DeclaredField(type, "relatedCacheNextClearTick"));

                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(GameComponentUtility), nameof(GameComponentUtility.FinalizeInit)),
                    postfix: new HarmonyMethod(typeof(Hospitality), nameof(ClearCache)));
            }

            // ThoughtResultCache: the ThoughtWorkerCached results (HasNoFood keeps its state for
            // TickLongInterval, the bed thoughts for the tick they were computed in) were also stamped by the
            // interface - the needs tab, mood tooltips and alerts evaluate thoughts - so one peer served a
            // result up to 2000 ticks old to the mood update while another recomputed. In Multiplayer only
            // simulation stores a result; the interface still gets a fresh, unstored value.
            {
                var cacheType = AccessTools.TypeByName("Hospitality.Utilities.ThoughtResultCache");
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(cacheType, "CacheThoughtResult"),
                    prefix: new HarmonyMethod(typeof(Hospitality), nameof(PreCacheThoughtResult)));
            }

            // Sync fields
            {
                // Hospitality starts watching the fields way too late (inside of PawnColumnWorker_Relationship.DoCell),
                // causing it to fail syncing in some situations. For example, shift-clicking on the header of make friends/entertain guests checkboxes.
                syncFields = AccessTools.StaticFieldRefAccess<ISyncField[]>(AccessTools.DeclaredField("Hospitality.Multiplayer:guestFields"));

                // Basically an extension method to pawn.GetComp<CompGuest>, but with extra caching and null.
                compGuestMethod = MethodInvoker.GetHandler(AccessTools.DeclaredMethod("Hospitality.Utilities.CompUtility:CompGuest"));

                // Hospitality starts watching in this DoHeader is called before DoCell, so it should be good enough of a place to put it in.
                var type = AccessTools.TypeByName("Hospitality.MainTab.PawnColumnWorker_Relationship");

                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, nameof(PawnColumnWorker.DoHeader)),
                    prefix: new HarmonyMethod(typeof(Hospitality), nameof(PreHeader)));
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, nameof(PawnColumnWorker.DoCell)),
                    prefix: new HarmonyMethod(typeof(Hospitality), nameof(PreCell)),
                    finalizer: new HarmonyMethod(typeof(Hospitality), nameof(PostCell)));
            }
        }

        private static bool PreCacheThoughtResult() => !MP.IsInMultiplayer || !MP.InInterface;

        private static bool NoAlertInMp(ref AlertReport __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            __result = AlertReport.Inactive;
            return false;
        }

        private static void AddCacheField(string typeName, params string[] fieldNames)
        {
            var type = AccessTools.TypeByName(typeName);
            foreach (var name in fieldNames)
            {
                var field = type == null ? null : AccessTools.DeclaredField(type, name);
                if (field is not { IsStatic: true })
                    continue;
                if (AccessTools.Method(field.FieldType, "Clear", Type.EmptyTypes) == null)
                {
                    Log.Warning($"MPCompat :: Hospitality - cache {typeName}.{name} ({field.FieldType}) has no Clear(), not cleared on load");
                    return;
                }
                cacheFields.Add(field);
                return;
            }
            Log.Warning($"MPCompat :: Hospitality - could not find cache {typeName}.{string.Join("/", fieldNames)}, not cleared on load");
        }

        private static void ClearCache()
        {
            // travelDays/travelTicks cache probably doesn't need clearing, but it will just keep on filling up
            // with more data each time someone desyncs, or a game is loaded, etc.
            foreach (var field in cacheFields)
            {
                var cache = field.GetValue(null);
                if (cache == null)
                    continue;
                if (cache is IDictionary dict)
                    dict.Clear();
                else
                    AccessTools.Method(cache.GetType(), "Clear", Type.EmptyTypes).Invoke(cache, null);
            }

            // GuestUtility
            relatedCacheNextClearTickField() = 0;

            // Hospitality.Patches.ThingFilter_Patch.Allows:bedNameToThing doesn't look like it needs clearing
            // Hospitality.Utilities.ThoughtResultCache clears the caches on load (but not when hosting new game).
        }

        // When making the PR to Hospitality, put it after MP WatchBegin in Hospitality.MainTab.MainTabWindow_Hospitality:DoWindowContents.
        // Also remember to remove the sync field watch from Hospitality.MainTab.PawnColumnWorker_Relationship:DoCell.
        private static void PreHeader(PawnTable table)
        {
            if (!MP.IsInMultiplayer)
                return;
            ref var fields = ref syncFields();
            if (fields == null)
                return;

            foreach (var pawn in table.PawnsListForReading)
            {
                var comp = compGuestMethod(null, pawn);

                if (comp != null)
                {
                    foreach (var field in fields)
                        field.Watch(comp);
                }
            }
        }

        // Stop watching sync fields for the second time, as it breaks syncing area syncing.
        private static void PreCell(ref ISyncField[] __state)
        {
            if (MP.IsInMultiplayer)
            {
                // Hospitality doesn't sync those if the field is null, so temporarily change it to null
                __state = syncFields();
                syncFields() = null;
            }
        }

        private static void PostCell(ISyncField[] __state)
        {
            // Restore data to the state it was beforehand
            if (__state != null)
                syncFields() = __state;
        }
    }
}