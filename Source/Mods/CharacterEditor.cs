using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Xml;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Character Editor by void</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1874644848"/>
    // The editor window (CEditor.EditorUI) writes straight into the edited pawn - hundreds of tool methods
    // (traits, skills, genes, hediffs, apparel, weapons, needs, records, appearance, age...), all on the
    // peer that has the window open. Syncing each tool is not workable, so the edit is synced as a whole:
    //
    // - The window never edits the real pawn in multiplayer. CEditor.set_Pawn (the one place the window's
    //   pawn changes: opening, picking another pawn, closing) hands it a throw-away clone instead - a Scribe
    //   round trip of the real pawn, made in the interface. The real pawn stays untouched while the game keeps
    //   ticking (Multiplayer cannot pause for one player, so editing the real pawn and restoring it later
    //   would leak into the ticks of the editing peer).
    // - When the window leaves the clone (another pawn picked, window closed), the clone's trackers are
    //   compared with their state at clone time; the changed ones (plus name, gender, faction, ideoligion) are
    //   Scribe-saved, gzipped and sent as one synced call, ApplyEdit, which loads them into the real pawn on
    //   every peer - the sender included - from the same bytes.
    // - Things, hediffs, genes, abilities and bills the editor created in the interface carry Multiplayer's
    //   negative local ids; ApplyEdit gives them real ids inside the synced call, in payload order.
    // - The clone's own registrations are repaired: loading or editing the clone's containers would overwrite
    //   the real things' entries in Multiplayer's ThingsById / shared cross-refs (same thing ids).
    // - Calls on the clone that reach game-wide state act locally (faction, ideoligion, downed) or are refused
    //   (death); features that create, delete, move or spawn pawns and things, change race or mutant state,
    //   load presets, edit relations, ideoligions, mental states or inspirations are refused in multiplayer.
    // - Character Editor's grave / cryptosleep casket open the editor from TryAcceptThing, a job toil that
    //   runs on every peer: the window is not opened outside the interface any more (select the casket and
    //   open the editor), and the grave's EjectContents override, called from the window's Close, is synced.
    // - Edit lock + pause: taking a pawn sends a synced BeginEdit (pawn id, player name); while a pawn is locked
    //   a Multiplayer pause lock holds its map (every map and the world for a pawn on no map), so nothing the
    //   simulation does to the pawn is overwritten by the apply, and other players are refused that pawn. The
    //   ApplyEdit that leaves the pawn applies and releases in one command (pause -> apply -> resume, the time
    //   speed itself is never changed). The host releases the locks of a player who left; locks are not saved
    //   and are cleared on every game load (a peer that still edits re-sends its BeginEdit after the load).
    [MpCompatFor("void.charactereditor")]
    public class CharacterEditor
    {
        // Pawn trackers the editor changes and ApplyEdit replaces as a whole when they differ.
        internal static readonly string[] TrackerFields =
        {
            "story", "ageTracker", "skills", "genes", "health", "apparel", "equipment", "inventory",
            "abilities", "needs", "records", "workSettings", "royalty", "psychicEntropy", "style",
        };

        // Removed from the clone's XML: their loading registers the pawn with buildings / other pawns
        // (Pawn_Ownership claims beds, Pawn_RelationsTracker adds itself to the other pawns), or holds
        // live job / path state. CreateInitialComponents gives the clone fresh ones.
        private static readonly string[] StripFromClone =
        {
            "ownership", "social", "jobs", "pather", "connections", "mechanitor", "roping",
        };

        private class CloneState
        {
            public Pawn real;
            public Dictionary<string, byte[]> baseline;
            public byte[] name;
            public Gender gender;
            public Faction faction;
            public Ideo ideo;
            public Dictionary<int, Thing> realThings;
        }

        private static readonly Dictionary<Pawn, CloneState> clones = new(ReferenceEqualityComparer.Instance);

        // Synced state (changed only by BeginEdit / ApplyEdit / ReleaseOwner): pawn id -> (pawn, editing player).
        private static readonly Dictionary<int, (Pawn pawn, string owner)> editLocks = new();
        // Local: owners the host already asked to release; locks to re-send after a load.
        private static readonly HashSet<string> releaseSent = new();
        private static bool resendLocks;
        private static Type editorUIType;

        private static Type ceditorType;
        private static FastInvokeHandler apiGetter;
        private static AccessTools.FieldRef<object, object> ceditorDataField;
        private static AccessTools.FieldRef<object, Pawn> modDataPawnField;

        // Multiplayer internals
        private static MethodInfo writeExposableMethod;
        private static MethodInfo readExposableMethod;
        private static MethodInfo loadDocumentMethod;
        private static MethodInfo xmlToByteArrayMethod;
        private static PropertyInfo sharedCrossRefsProperty;
        private static PropertyInfo thingsByIdProperty;
        private static FastInvokeHandler thingsByIdRegister;
        private static FastInvokeHandler thingsByIdUnregister;
        private static FastInvokeHandler thingsByIdGetValueSafe;
        private static AccessTools.FieldRef<LoadedObjectDirectory, Dictionary<string, ILoadReferenceable>> allObjectsByLoadID;

        private static AccessTools.FieldRef<Pawn_HealthTracker, PawnHealthState> healthStateField;
        private static AccessTools.FieldRef<Pawn_IdeoTracker, Ideo> ideoField;
        private static AccessTools.FieldRef<Pawn, Faction> deadlifeDustFactionField;
        private static AccessTools.FieldRef<Pawn, int> deadlifeDustFactionTickField;
        private static AccessTools.FieldRef<OutfitForcedHandler, List<Apparel>> forcedApsField;
        private static AccessTools.FieldRef<Bill, int> billLoadIdField;
        private static AccessTools.FieldRef<Pawn_AgeTracker, int> cachedLifeStageIndexField;

        private static bool ready;

        // Multiplayer.dontSync: true while Character Editor windows (and windows they open) run their GUI / key
        // handlers, so nothing done to the editor copy goes out as a synced vanilla call (live 0.8.33: swapping the
        // copy's apparel sent OutfitForcedHandler.SetForced with a null target, client "Thing ... is inaccessible").
        // Only this class's own commands (BeginEdit / ApplyEdit / ReleaseOwner) and the window's Close (casket eject)
        // are sent from there, with the flag lifted.
        private static FieldInfo dontSyncField;
        private static Assembly ceAssembly;
        private static readonly HashSet<Window> suppressedWindows = new();
        private static int suppressDepth;
        private static string lastMessage;
        private static float lastMessageTime;

        public CharacterEditor(ModContentPack mod)
        {
            MP.RegisterSyncMethod(typeof(CharacterEditor), nameof(ApplyEdit));
            MP.RegisterSyncMethod(typeof(CharacterEditor), nameof(BeginEdit));
            MP.RegisterSyncMethod(typeof(CharacterEditor), nameof(ReleaseOwner));
            // Must be registered before a game loads (Multiplayer adds the pause-lock session at load).
#pragma warning disable CS0618 // Type or member is obsolete
            MP.RegisterPauseLock(IsEditPausing);
#pragma warning restore CS0618

            // The grave overrides EjectContents (Multiplayer syncs the Building_Casket / CryptosleepCasket ones,
            // which an override bypasses); the casket uses the base one.
            MP.RegisterSyncMethod(AccessTools.DeclaredMethod("CharacterEditor.CharacterEditorGrave:EjectContents"));

            // Patching CE types runs their static constructors (Label, PlacingTool...): wait for defs.
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            ceditorType = AccessTools.TypeByName("CharacterEditor.CEditor");
            var modDataType = AccessTools.Inner(ceditorType, "ModData");
            apiGetter = MethodInvoker.GetHandler(AccessTools.PropertyGetter(ceditorType, "API"));
            ceditorDataField = AccessTools.FieldRefAccess<object, object>(AccessTools.Field(ceditorType, "data"));
            modDataPawnField = AccessTools.FieldRefAccess<object, Pawn>(AccessTools.Field(modDataType, "p"));

            var scribeUtil = AccessTools.TypeByName("Multiplayer.Client.ScribeUtil");
            writeExposableMethod = AccessTools.Method(scribeUtil, "WriteExposable");
            readExposableMethod = AccessTools.Method(scribeUtil, "ReadExposable");
            loadDocumentMethod = AccessTools.Method(scribeUtil, "LoadDocument");
            xmlToByteArrayMethod = AccessTools.Method(scribeUtil, "XmlToByteArray");
            sharedCrossRefsProperty = AccessTools.Property(scribeUtil, "sharedCrossRefs");
            thingsByIdProperty = AccessTools.Property(AccessTools.TypeByName("Multiplayer.Client.Multiplayer"), "ThingsById");
            var thingsByIdType = thingsByIdProperty?.PropertyType;
            if (thingsByIdType != null)
            {
                thingsByIdRegister = MethodInvoker.GetHandler(AccessTools.Method(thingsByIdType, "Register"));
                thingsByIdUnregister = MethodInvoker.GetHandler(AccessTools.Method(thingsByIdType, "Unregister"));
                thingsByIdGetValueSafe = MethodInvoker.GetHandler(AccessTools.Method(thingsByIdType, "GetValueSafe"));
            }
            allObjectsByLoadID = AccessTools.FieldRefAccess<LoadedObjectDirectory, Dictionary<string, ILoadReferenceable>>("allObjectsByLoadID");
            healthStateField = AccessTools.FieldRefAccess<Pawn_HealthTracker, PawnHealthState>("healthState");
            ideoField = AccessTools.FieldRefAccess<Pawn_IdeoTracker, Ideo>("ideo");
            deadlifeDustFactionField = AccessTools.FieldRefAccess<Pawn, Faction>("deadlifeDustFaction");
            deadlifeDustFactionTickField = AccessTools.FieldRefAccess<Pawn, int>("deadlifeDustFactionTick");
            forcedApsField = AccessTools.FieldRefAccess<OutfitForcedHandler, List<Apparel>>("forcedAps");
            billLoadIdField = AccessTools.FieldRefAccess<Bill, int>("loadID");
            cachedLifeStageIndexField = AccessTools.FieldRefAccess<Pawn_AgeTracker, int>("cachedLifeStageIndex");

            ready = writeExposableMethod != null && readExposableMethod != null && loadDocumentMethod != null &&
                    xmlToByteArrayMethod != null && sharedCrossRefsProperty != null && thingsByIdRegister != null &&
                    thingsByIdUnregister != null && thingsByIdGetValueSafe != null && ceditorDataField != null &&
                    modDataPawnField != null;
            if (!ready)
                Log.Error("MPCompat :: Character Editor: could not resolve Multiplayer's ScribeUtil / ThingsById or CEditor.data; " +
                          "the editor is disabled in multiplayer.");

            var harmony = MpCompat.harmony;
            dontSyncField = AccessTools.Field(AccessTools.TypeByName("Multiplayer.Client.Multiplayer"), "dontSync");
            ceAssembly = ceditorType.Assembly;
            if (dontSyncField == null)
            {
                ready = false;
                Log.Error("MPCompat :: Character Editor: could not find Multiplayer.dontSync; the editor is disabled in multiplayer.");
            }
            else
            {
                var suppressPrefix = new HarmonyMethod(typeof(CharacterEditor), nameof(PreSuppress));
                var suppressFinalizer = new HarmonyMethod(typeof(CharacterEditor), nameof(FinalizeSuppress));
                harmony.Patch(AccessTools.DeclaredMethod(typeof(Window), "InnerWindowOnGUI"), prefix: suppressPrefix, finalizer: suppressFinalizer);
                var keyMethods = new List<MethodInfo>
                {
                    AccessTools.DeclaredMethod(typeof(Window), nameof(Window.OnAcceptKeyPressed)),
                    AccessTools.DeclaredMethod(typeof(Window), nameof(Window.OnCancelKeyPressed)),
                };
                foreach (var type in AccessTools.GetTypesFromAssembly(ceAssembly).Where(t => typeof(Window).IsAssignableFrom(t)))
                {
                    keyMethods.Add(AccessTools.DeclaredMethod(type, nameof(Window.OnAcceptKeyPressed)));
                    keyMethods.Add(AccessTools.DeclaredMethod(type, nameof(Window.OnCancelKeyPressed)));
                }
                foreach (var method in keyMethods.Where(m => m != null && !m.IsAbstract).Distinct())
                    harmony.Patch(method, prefix: suppressPrefix, finalizer: suppressFinalizer);
                harmony.Patch(AccessTools.DeclaredMethod(typeof(WindowStack), nameof(WindowStack.Add)),
                    postfix: new HarmonyMethod(typeof(CharacterEditor), nameof(PostWindowAdd)));
                // EditorUI.Close ejects the casket (a synced call): not suppressed.
                harmony.Patch(AccessTools.DeclaredMethod(AccessTools.Inner(ceditorType, "EditorUI"), "Close"),
                    prefix: new HarmonyMethod(typeof(CharacterEditor), nameof(PreUnsuppress)),
                    finalizer: new HarmonyMethod(typeof(CharacterEditor), nameof(FinalizeUnsuppress)));
            }
            harmony.Patch(AccessTools.Method(typeof(Log), nameof(Log.Warning), new[] { typeof(string) }),
                prefix: new HarmonyMethod(typeof(CharacterEditor), nameof(PreLogWarning)));
            editorUIType = AccessTools.Inner(ceditorType, "EditorUI");
            // The window closed by any path (Close sets the pawn to null itself; WindowStack.TryRemove does not).
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Window), nameof(Window.PostClose)),
                postfix: new HarmonyMethod(typeof(CharacterEditor), nameof(PostWindowClose)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameComponentUtility), nameof(GameComponentUtility.FinalizeInit)),
                postfix: new HarmonyMethod(typeof(CharacterEditor), nameof(PostGameLoad)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Root_Play), nameof(Root_Play.Update)),
                postfix: new HarmonyMethod(typeof(CharacterEditor), nameof(PostRootUpdate)));
            var setPawn = AccessTools.PropertySetter(ceditorType, "Pawn");
            harmony.Patch(setPawn,
                prefix: new HarmonyMethod(typeof(CharacterEditor), nameof(PreSetPawn)),
                postfix: new HarmonyMethod(typeof(CharacterEditor), nameof(PostSetPawn)));

            // Opened from simulation (grave / casket TryAcceptThing): not outside the interface.
            harmony.Patch(AccessTools.DeclaredMethod(ceditorType, "StartEditor"),
                prefix: new HarmonyMethod(typeof(CharacterEditor), nameof(PreStartEditor)));

            // Refused in multiplayer: creates, deletes, moves or spawns pawns / things outside the edited pawn.
            var refused = new (string type, string[] methods)[]
            {
                ("CharacterEditor.PawnxTool", new[]
                {
                    "Delete", "DeleteAllPawns", "AddOrCreateNewPawn", "AddOrCreateExistingPawn", "ClonePawn", "CreateNewPawn",
                    "ReplacePawnWithPawnOfSameRace", "TeleportPawn", "RecruitPawn", "EnslavePawn", "SpawnPawn",
                    "SpawnOrPassPawn", "PassToWorld", "SetUnsetMutant", "MakeSpecialMutant",
                }),
                ("CharacterEditor.PresetPawn", new[] { "LoadPawn", "GeneratePawn" }),
                ("CharacterEditor.RaceTool", new[] { "ChangeRace" }),
                ("CharacterEditor.ThingTool", new[] { "Spawn", "BeginBuyItem" }),
                ("CharacterEditor.PlacingTool", new[]
                {
                    "DropThingWithPod", "DropAllSelectedWithPod", "DropSelectedWithPod", "DropPawnWithPod", "PlaceInCustomPosition",
                    "PlaceMultiplePawnsInCustomPosition", "DoPlaceMultiplePawns", "PlaceNearPawn", "JustPlace", "PlaceInPosition",
                    "TryCloneOrAbort", "DeletePawnFromCustomPosition", "BeginTeleportCustomPawn", "BeginTeleportPawn", "Destroy",
                    "ClearCell",
                }),
                ("CharacterEditor.CEditor+EditorUI+BlockSocial", new[]
                {
                    "AAddIndirectRelation", "AAddRelation", "AChangeInspiration", "AChangeMentalState",
                }),
                // Def editing: ThingDef / GeneDef / verb / projectile / stat parameters are game-wide and would change on one peer only.
                ("CharacterEditor.ThingTool", new[] { "UpdateStat" }),
                ("CharacterEditor.WeaponTool", new[] { "SetTargetParams" }),
                ("CharacterEditor.DefTool", new[] { "SetStatModifier" }),
                ("CharacterEditor.PresetObject", new[] { "ResetToDefault", "ResetAllToDefaults", "SaveModification" }),
                ("CharacterEditor.PresetGene", new[] { "ResetToDefault", "ResetAllToDefaults", "SaveModification" }),
                ("CharacterEditor.DialogObjects", new[] { "DrawParameter", "AReset", "AResetAll", "ASave" }),
                ("CharacterEditor.DialogGenery", new[] { "DrawParameter", "AReset", "AResetAll", "ASave" }),
                // Custom xenotypes live in the game-wide CustomXenotypeDatabase (per peer).
                ("CharacterEditor.DialogXenoType", new[] { "AcceptInner" }),
            };
            var refusePrefix = new HarmonyMethod(typeof(CharacterEditor), nameof(RefuseInInterface));
            foreach (var (typeName, methods) in refused)
            {
                var type = AccessTools.TypeByName(typeName);
                if (type == null)
                {
                    Log.Warning($"MPCompat :: Character Editor: could not find type {typeName}");
                    continue;
                }
                foreach (var name in methods)
                {
                    var found = AccessTools.GetDeclaredMethods(type).Where(m => m.Name == name && !m.IsAbstract).ToList();
                    if (found.Count == 0)
                        Log.Warning($"MPCompat :: Character Editor: could not find {typeName}.{name}");
                    foreach (var method in found)
                        harmony.Patch(method, prefix: refusePrefix);
                }
            }

            // SetPawnXenotype(CustomXenotype, bool) adds the xenotype to CustomXenotypeDatabase; the XenotypeDef overload stays.
            var customXenotypeSetter = AccessTools.Method("CharacterEditor.GeneTool:SetPawnXenotype", new[] { typeof(Pawn), typeof(CustomXenotype), typeof(bool) });
            if (customXenotypeSetter != null)
                harmony.Patch(customXenotypeSetter, prefix: refusePrefix);
            else
                Log.Warning("MPCompat :: Character Editor: could not find GeneTool.SetPawnXenotype(CustomXenotype)");

            // Settings toggled mid-session add / remove defs (body size genes, Zombrella buildings) on the toggling peer only;
            // loads pass updateKeyCode = true and run on every peer.
            var onSettingsChanged = AccessTools.Method(AccessTools.Inner(ceditorType, "ModData"), "OnSettingsChanged");
            if (onSettingsChanged != null)
                harmony.Patch(onSettingsChanged, prefix: new HarmonyMethod(typeof(CharacterEditor), nameof(PreSettingsChanged)));

            harmony.Patch(AccessTools.DeclaredMethod("CharacterEditor.WindowTool:Open"),
                prefix: new HarmonyMethod(typeof(CharacterEditor), nameof(PreWindowOpen)));

            // Relations always touch the other pawn too: refused from the interface while the editor is open.
            var refuseRelation = new HarmonyMethod(typeof(CharacterEditor), nameof(RefuseRelationInEditor));
            foreach (var method in AccessTools.GetDeclaredMethods(typeof(Pawn_RelationsTracker))
                         .Where(m => m.Name is "AddDirectRelation" or "RemoveDirectRelation" or "TryRemoveDirectRelation"))
                harmony.Patch(method, prefix: refuseRelation);

            // The clone reaching game-wide state.
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.Kill)),
                prefix: new HarmonyMethod(typeof(CharacterEditor), nameof(PreCloneKill)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.SetFaction)),
                prefix: new HarmonyMethod(typeof(CharacterEditor), nameof(PreCloneSetFaction)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Pawn_IdeoTracker), nameof(Pawn_IdeoTracker.SetIdeo)),
                prefix: new HarmonyMethod(typeof(CharacterEditor), nameof(PreCloneSetIdeo)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), "MakeDowned"),
                prefix: new HarmonyMethod(typeof(CharacterEditor), nameof(PreCloneMakeDowned)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), "MakeUndowned"),
                prefix: new HarmonyMethod(typeof(CharacterEditor), nameof(PreCloneMakeUndowned)));

            // Multiplayer registers container items by thing id when added / removed; for the clone's
            // containers those ids are the real pawn's things.
            var repair = new HarmonyMethod(typeof(CharacterEditor), nameof(PostCloneContainerChanged)) { priority = Priority.Last };
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ThingOwner), "NotifyAdded"), postfix: repair);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ThingOwner), "NotifyRemoved"), postfix: repair);

            PatchModCaches(harmony);
            PatchCloneStaticCollections(harmony);

            // Making an item colourable adds CompColorable (and a colour generator) to its ThingDef: game-wide, and the generator
            // draws Rand for every later thing of that def - on the editing peer only. Colourability comes from the setting that
            // applies it to all apparel at load; a def without it cannot be coloured in the editor in multiplayer.
            foreach (var colorable in new[] { "CharacterEditor.ThingTool:AddCompColorable", "CharacterEditor.ApparelTool:MakeThingColorable" })
            {
                var method = AccessTools.Method(colorable);
                if (method != null)
                    harmony.Patch(method, prefix: new HarmonyMethod(typeof(CharacterEditor), nameof(PreMakeColorable)));
                else
                    Log.Warning($"MPCompat :: Character Editor: could not find {colorable}");
            }
        }

        #region Mod caches keyed by pawn identity

        // Vanilla Expanded Framework (and the race mods built on it) keep static Dictionary<Thing, ...> / HashSet<Pawn> collections
        // of the pawns whose genes, hediffs or apparel change meat, blood, skill loss, movement speed on terrain... Pawn equality is
        // def + id, so the editor copy is the real pawn in those keys: genes added to or removed from the copy registered / removed
        // entries of the real pawn on the editing peer only. The copy leaves those collections alone (the apply replaces the
        // real pawn's genes on every peer from the same bytes).
        private static void PatchCloneStaticCollections(Harmony harmony)
        {
            try
            {
                var skip = new HarmonyMethod(typeof(CharacterEditor), nameof(PreSkipForClone));
                foreach (var type in GenTypes.AllTypes.Where(t => t.Name == "StaticCollectionsClass" && t.IsAbstract && t.IsSealed))
                {
                    foreach (var method in AccessTools.GetDeclaredMethods(type))
                    {
                        if (!method.IsStatic || !method.IsPublic || !(method.Name.StartsWith("Add") || method.Name.StartsWith("Remove")))
                            continue;
                        var parameters = method.GetParameters();
                        if (parameters.Length == 0 || !typeof(Thing).IsAssignableFrom(parameters[0].ParameterType))
                            continue;
                        harmony.Patch(method, prefix: skip);
                    }
                }
            }
            catch (Exception e)
            {
                Log.Warning($"MPCompat :: Character Editor: could not patch the static pawn collections of Vanilla Expanded Framework: {e}");
            }
        }

        private static bool PreSkipForClone(object[] __args) => !(__args[0] is Pawn pawn && IsClone(pawn));


        // Big and Small's HumanoidPawnScaler.Cache (ConcurrentDictionary<Pawn, BSCache>), its scribed-entry lookup by ThingID and
        // Rimpsyche's PsycheCacheManager (by thingIDNumber) treat the editor copy and the real pawn as one pawn: the copy's lookups
        // returned, rewrote (BSCache.pawn) or replaced the real pawn's entry on the editing peer only. The copy gets its own entries.
        private static Type bsScalerType, bsCacheType, psycheCompType;
        private static MethodInfo bsGetCache, bsRegenerate;
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pawn, object> cloneBsCaches = new();
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pawn, object> cloneBsGenerated = new();

        private static void PatchModCaches(Harmony harmony)
        {
            try
            {
                bsScalerType = AccessTools.TypeByName("BigAndSmall.HumanoidPawnScaler");
                bsCacheType = AccessTools.TypeByName("BigAndSmall.BSCache");
                bsGetCache = AccessTools.Method(bsScalerType, "GetCache");
                bsRegenerate = AccessTools.Method(bsCacheType, "RegenerateCache");
                if (bsGetCache != null && bsRegenerate != null)
                    harmony.Patch(bsGetCache, prefix: new HarmonyMethod(typeof(CharacterEditor), nameof(PreBsGetCache)));
                else if (bsScalerType != null)
                    Log.Warning("MPCompat :: Character Editor: could not find Big and Small's GetCache / RegenerateCache");

                psycheCompType = AccessTools.TypeByName("Maux36.RimPsyche.CompPsyche");
                var psycheManager = AccessTools.TypeByName("Maux36.RimPsyche.PsycheCacheManager");
                if (psycheManager != null && psycheCompType != null)
                {
                    harmony.Patch(AccessTools.Method(psycheManager, "GetCompPsycheCached"),
                        prefix: new HarmonyMethod(typeof(CharacterEditor), nameof(PrePsycheGet)));
                    harmony.Patch(AccessTools.Method(psycheManager, "ClearCacheForPawn"),
                        prefix: new HarmonyMethod(typeof(CharacterEditor), nameof(PrePsycheClear)));
                }
            }
            catch (Exception e)
            {
                Log.Warning($"MPCompat :: Character Editor: could not patch the pawn caches of Big and Small / Rimpsyche: {e}");
            }
        }

        private static bool PreBsGetCache(Pawn pawn, bool forceRefresh, bool canRegenerate, ref object __result)
        {
            if (!IsClone(pawn))
                return true;
            if (!cloneBsCaches.TryGetValue(pawn, out var cache))
            {
                cache = Activator.CreateInstance(bsCacheType, pawn);
                cloneBsCaches.Add(pawn, cache);
            }
            if ((canRegenerate || forceRefresh) && (forceRefresh || !cloneBsGenerated.TryGetValue(pawn, out _)))
            {
                cloneBsGenerated.Remove(pawn);
                cloneBsGenerated.Add(pawn, cache);
                Rand.PushState(pawn.thingIDNumber);
                try { bsRegenerate.Invoke(cache, null); }
                catch (Exception e) { Log.Warning($"MPCompat :: Character Editor: Big and Small cache of the copy of {pawn}: {e.InnerException ?? e}"); }
                finally { Rand.PopState(); }
            }
            __result = cache;
            return false;
        }

        private static bool PrePsycheGet(Pawn pawn, ref object __result)
        {
            if (!IsClone(pawn))
                return true;
            __result = pawn.AllComps.FirstOrDefault(c => psycheCompType.IsInstanceOfType(c));
            return false;
        }

        private static bool PrePsycheClear(Pawn pawn) => !IsClone(pawn);

        // The edit changed the real pawn on every peer: bring its cache entries up to date from the post-apply state
        // (graphics paths are drawn from Rand: seeded push, the world stream is not advanced).
        private static void RefreshModCaches(Pawn real)
        {
            if (bsGetCache != null && bsScalerType != null)
            {
                Rand.PushState(real.thingIDNumber);
                try { bsGetCache.Invoke(null, new object[] { real, true, true, -1, false }); }
                finally { Rand.PopState(); }
            }
            if (psycheCompType != null)
                AccessTools.Method("Maux36.RimPsyche.PsycheCacheManager:ClearCacheForPawn")?.Invoke(null, new object[] { real });
        }

        #endregion

        #region Sync suppression for the editor copy

        private static bool DontSync
        {
            get => dontSyncField != null && (bool)dontSyncField.GetValue(null);
            set => dontSyncField?.SetValue(null, value);
        }

        private static void PreSuppress(Window __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null ||
                (__instance.GetType().Assembly != ceAssembly && !suppressedWindows.Contains(__instance)))
                return;
            __state = true;
            suppressDepth++;
            if (suppressDepth == 1)
                DontSync = true;
        }

        private static Exception FinalizeSuppress(Exception __exception, bool __state)
        {
            if (__state && --suppressDepth == 0)
                DontSync = false;
            return __exception;
        }

        // A window opened while a Character Editor window is suppressed (float menu, color picker, info card...)
        // acts on the copy too.
        private static void PostWindowAdd(Window window)
        {
            if (suppressDepth > 0 && window != null)
                suppressedWindows.Add(window);
        }

        private static void PreUnsuppress(out bool __state)
        {
            __state = DontSync;
            DontSync = false;
        }

        private static Exception FinalizeUnsuppress(Exception __exception, bool __state)
        {
            DontSync = __state;
            return __exception;
        }

        // Sends one of this class's synced calls from inside a suppressed editor window.
        private static void Send(Action call)
        {
            var previous = DontSync;
            DontSync = false;
            try { call(); }
            finally { DontSync = previous; }
        }

        #endregion

        #region Messages and refusals

        private static void Message(string text)
        {
            if (text == lastMessage && UnityEngine.Time.realtimeSinceStartup - lastMessageTime < 5f)
                return;
            lastMessage = text;
            lastMessageTime = UnityEngine.Time.realtimeSinceStartup;
            Messages.Message("Character Editor (multiplayer): " + text, MessageTypeDefOf.RejectInput, false);
        }

        private static bool RefuseInInterface(MethodBase __originalMethod)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            Message($"{__originalMethod.Name} is not available in multiplayer.");
            return false;
        }

        private static bool PreSettingsChanged(bool updateRenderOnly, bool updateKeyCode)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || updateRenderOnly || updateKeyCode)
                return true;
            Message("this setting changes game definitions and applies after the next load in multiplayer.");
            return false;
        }

        private static bool RefuseRelationInEditor(MethodBase __originalMethod)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || !ready || CurrentEditorPawn() == null)
                return true;
            Message("relations cannot be edited in multiplayer.");
            return false;
        }

        private static readonly HashSet<string> RefusedWindows = new()
        {
            "CharacterEditor.DialogCapsuleUI", "CharacterEditor.DialogChangeRace", "CharacterEditor.DialogChangeMutant",
            "RimWorld.Dialog_ConfigureIdeo",
        };

        private static bool PreWindowOpen(Window w)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || w == null || !RefusedWindows.Contains(w.GetType().FullName))
                return true;
            Message($"{w.GetType().Name} is not available in multiplayer.");
            return false;
        }

        private static bool PreMakeColorable(ThingDef t)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;
            if (t != null && t.HasComp(typeof(CompColorable)))
                return true;
            Message("this item cannot be coloured in multiplayer (enable \"allow apparel to be colorable\" in the editor settings, applied at the next load).");
            return false;
        }

        private static bool PreStartEditor() => !MP.IsInMultiplayer || MP.InInterface;

        #endregion

        #region Clone hooks

        internal static bool IsClone(Pawn pawn) => pawn != null && clones.ContainsKey(pawn);

        private static bool PreCloneKill(Pawn __instance)
        {
            if (!IsClone(__instance))
                return true;
            Message("killing a pawn is not available in multiplayer.");
            return false;
        }

        private static bool PreCloneSetFaction(Pawn __instance, Faction newFaction)
        {
            if (!IsClone(__instance))
                return true;
            __instance.SetFactionDirect(newFaction);
            return false;
        }

        private static bool PreCloneSetIdeo(Pawn_IdeoTracker __instance, Pawn ___pawn, Ideo ideo)
        {
            if (!IsClone(___pawn))
                return true;
            ideoField(__instance) = ideo;
            return false;
        }

        private static bool PreCloneMakeDowned(Pawn_HealthTracker __instance, Pawn ___pawn)
        {
            if (!IsClone(___pawn))
                return true;
            healthStateField(__instance) = PawnHealthState.Down;
            return false;
        }

        private static bool PreCloneMakeUndowned(Pawn_HealthTracker __instance, Pawn ___pawn)
        {
            if (!IsClone(___pawn))
                return true;
            healthStateField(__instance) = PawnHealthState.Mobile;
            return false;
        }

        private static void PostCloneContainerChanged(ThingOwner __instance, Thing item)
        {
            if (clones.Count == 0 || item == null)
                return;
            var state = CloneStateOf(__instance);
            if (state == null)
                return;
            RepairThingRegistration(item, state);
        }

        private static CloneState CloneStateOf(ThingOwner owner)
        {
            IThingHolder holder = owner.Owner;
            for (var depth = 0; holder != null && depth < 16; depth++)
            {
                if (holder is Pawn pawn)
                    return clones.TryGetValue(pawn, out var state) ? state : null;
                holder = holder.ParentHolder;
            }
            return null;
        }

        // A clone thing shares its id with the real one: put the real thing back into Multiplayer's lookups.
        private static void RepairThingRegistration(Thing cloneThing, CloneState state)
        {
            if (cloneThing.thingIDNumber < 0)
                return;
            var thingsById = thingsByIdProperty.GetValue(null);
            var dict = SharedCrossRefsDict();
            var key = cloneThing.GetUniqueLoadID();
            if (state.realThings.TryGetValue(cloneThing.thingIDNumber, out var real))
            {
                thingsByIdRegister(thingsById, real);
                if (dict != null)
                    dict[key] = real;
            }
            else
            {
                if (thingsByIdGetValueSafe(thingsById, cloneThing.thingIDNumber) == cloneThing)
                    thingsByIdUnregister(thingsById, cloneThing);
                if (dict != null && dict.TryGetValue(key, out var registered) && registered == cloneThing)
                    dict.Remove(key);
            }
        }

        #endregion

        #region Editor pawn: clone on select, commit on leave

        private static Pawn CurrentEditorPawn()
        {
            var api = apiGetter(null);
            if (api == null)
                return null;
            var data = ceditorDataField(api);
            return data == null ? null : modDataPawnField(data);
        }

        private static bool PreSetPawn(ref Pawn value, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return true;

            if (!ready)
            {
                if (value != null)
                    Message("the editor could not be set up for multiplayer (see log).");
                value = null;
                return true;
            }

            if (value != null && clones.ContainsKey(value))
                return true;

            var current = CurrentEditorPawn();
            if (current != null && value != null && clones.TryGetValue(current, out var currentState) && ReferenceEquals(currentState.real, value))
                return false; // already editing this pawn (e.g. re-selected from the map selector)

            if (current != null && clones.ContainsKey(current))
                Commit(current);

            if (value == null)
                return true;

            if (editLocks.TryGetValue(value.thingIDNumber, out var lockInfo) && lockInfo.owner != MP.PlayerName)
            {
                Message($"{value.LabelShortCap} is being edited by {lockInfo.owner}.");
                value = null;
                return true;
            }

            if (value.Dead || value.Destroyed)
            {
                Message($"{value.LabelShortCap}: dead pawns cannot be edited in multiplayer.");
                value = null;
                return true;
            }

            Pawn clone = null;
            try
            {
                clone = MakeClone(value);
            }
            catch (Exception e)
            {
                Log.Error($"MPCompat :: Character Editor: could not clone {value} for editing: {e}");
            }
            if (clone == null)
            {
                Message($"{value.LabelShortCap} cannot be edited in multiplayer (see log).");
                value = null;
                return true;
            }

            value = clone;
            __state = true;
            // Pause the pawn's map and lock the pawn for the other players while this window edits it.
            Send(() => BeginEdit(clones[clone].real.thingIDNumber, MP.PlayerName));
            return true;
        }

        private static void PostSetPawn(Pawn value, bool __state)
        {
            // Keep the real pawn selected on the map (the setter selected the unspawned clone, i.e. nothing).
            if (__state && value != null && clones.TryGetValue(value, out var state) && state.real.Spawned && Find.Selector != null)
            {
                Find.Selector.ClearSelection();
                Find.Selector.Select(state.real, false, false);
            }
        }

        private static Pawn MakeClone(Pawn real)
        {
            // Pawn.ExposeData clears a stale deadlife dust faction while saving: keep the real pawn as it was.
            var dustFaction = deadlifeDustFactionField(real);
            var dustTick = deadlifeDustFactionTickField(real);
            byte[] data;
            try
            {
                data = WriteExposable(real);
            }
            finally
            {
                deadlifeDustFactionField(real) = dustFaction;
                deadlifeDustFactionTickField(real) = dustTick;
            }

            var doc = (XmlDocument)loadDocumentMethod.Invoke(null, new object[] { data });
            var pawnNode = doc.DocumentElement?.FirstChild;
            if (pawnNode == null)
                return null;
            foreach (var name in StripFromClone)
            {
                var node = pawnNode[name];
                if (node != null)
                    pawnNode.RemoveChild(node);
            }
            var stripped = (byte[])xmlToByteArrayMethod.Invoke(null, new object[] { doc.DocumentElement, null, false });

            var realThings = new Dictionary<int, Thing>();
            foreach (var thing in AllThings(real))
                if (thing.thingIDNumber >= 0)
                    realThings[thing.thingIDNumber] = thing;

            var state = new CloneState { real = real, realThings = realThings };
            Pawn clone;
            try
            {
                clone = ReadExposable<Pawn>(stripped);
                if (lastUnresolved.Count > 0)
                    Log.Warning("MPCompat :: Character Editor: the editor copy of " + real + " has unresolved references:\n" +
                                string.Join("\n", lastUnresolved));
            }
            finally
            {
                // Loading the clone's containers registered its things under the real things' ids.
                var thingsById = thingsByIdProperty.GetValue(null);
                var dict = SharedCrossRefsDict();
                foreach (var thing in realThings.Values)
                {
                    thingsByIdRegister(thingsById, thing);
                    if (dict != null)
                        dict[thing.GetUniqueLoadID()] = thing;
                }
            }
            if (clone == null)
                return null;

            // Gene.pawn is saved as a reference: it resolved to the real pawn (same load id, already registered), so
            // gene code run by the editor on the copy (PostRemove, Notify_GenesChanged...) would change the real pawn.
            PointGenesAt(clone);
            // A loaded age tracker has no life stage cached; the first read outside a load "starts" the current stage
            // with previousLifeStage = null (LifeStageWorker_HumanlikeAdult NREs for colonists). Same stage as the real pawn.
            if (clone.ageTracker != null && real.ageTracker != null)
                cachedLifeStageIndexField(clone.ageTracker) = cachedLifeStageIndexField(real.ageTracker);

            PawnComponentsUtility.CreateInitialComponents(clone);
            clones[clone] = state;

            state.baseline = SerializeTrackers(clone);
            state.name = clone.Name == null ? null : WriteExposable(clone.Name);
            state.gender = clone.gender;
            state.faction = clone.Faction;
            state.ideo = clone.ideo?.Ideo;
            return clone;
        }

        private static void Commit(Pawn clone)
        {
            if (!clones.TryGetValue(clone, out var state))
                return;
            clones.Remove(clone);

            try
            {
                var edit = new CharacterEditorPawnEdit();
                var changed = false;
                SettleClone(clone);
                var current = SerializeTrackers(clone);
                foreach (var field in TrackerFields)
                {
                    current.TryGetValue(field, out var now);
                    state.baseline.TryGetValue(field, out var before);
                    if (now == null || (before != null && now.SequenceEqual(before)))
                        continue;
                    edit.trackers[field] = (IExposable)AccessTools.Field(typeof(Pawn), field).GetValue(clone);
                    changed = true;
                }
                // The life stage the editor showed: applied as the new age tracker's cache (see ApplyPayload).
                if (edit.trackers.ContainsKey("ageTracker") && clone.ageTracker != null)
                    edit.lifeStageIndex = cachedLifeStageIndexField(clone.ageTracker);

                var name = clone.Name == null ? null : WriteExposable(clone.Name);
                if (name != null && (state.name == null || !name.SequenceEqual(state.name)))
                {
                    edit.name = clone.Name;
                    changed = true;
                }
                if (clone.gender != state.gender)
                {
                    edit.gender = (int)clone.gender;
                    changed = true;
                }
                if (clone.Faction != state.faction)
                {
                    edit.factionChanged = true;
                    edit.faction = clone.Faction;
                    edit.factionLoadId = clone.Faction?.GetUniqueLoadID();
                    changed = true;
                }
                if (clone.ideo != null && clone.ideo.Ideo != state.ideo)
                {
                    edit.ideoChanged = true;
                    edit.ideo = clone.ideo.Ideo;
                    edit.ideoLoadId = clone.ideo.Ideo?.GetUniqueLoadID();
                    changed = true;
                }

                // Unchanged: still sent, without payload, to release the lock and the pause.
                byte[] bytes = null;
                if (changed)
                {
                    var raw = WriteExposable(edit);
                    // The payload must not turn a reference of the real pawn into null on the other peers: load it
                    // here first (nothing applied) and refuse the edit when a reference does not resolve.
                    var unresolved = DryRunUnresolved(state.real, raw);
                    if (unresolved.Count > 0)
                    {
                        Log.Error($"MPCompat :: Character Editor: edit of {state.real} not synced, unresolved references:\n" +
                                  string.Join("\n", unresolved));
                        Message($"the edit of {state.real.LabelShortCap} could not be synced (see log) and was discarded.");
                    }
                    else
                        bytes = Gzip(raw);
                }
                Send(() => ApplyEdit(state.real.thingIDNumber, bytes));
            }
            catch (Exception e)
            {
                Log.Error($"MPCompat :: Character Editor: could not send the edit of {state.real}: {e}");
                Send(() => ApplyEdit(state.real.thingIDNumber, null));
            }
        }

        // What loading or a life stage change would otherwise compute while the edit is applied - on every peer, from
        // Rand - is settled here on the copy and travels in the payload: the stage index, growth points (a loaded
        // juvenile age tracker with growthPoints -1 simulates them from Rand) and the body type for the stage (vanilla
        // only re-picks it on a baby -> child / child -> adult start; a load turns a child's adult body into Child).
        private static void SettleClone(Pawn clone)
        {
            var age = clone.ageTracker;
            if (age == null)
                return;
            Rand.PushState();
            try
            {
                _ = age.CurLifeStageIndex;
                if (age.growthPoints < 0f)
                    age.TrySimulateGrowthPoints();
                var story = clone.story;
                if (ModsConfig.BiotechActive && story != null && clone.RaceProps.Humanlike)
                {
                    var stage = clone.DevelopmentalStage;
                    var wrongBody = stage.Juvenile()
                        ? story.bodyType != (stage == DevelopmentalStage.Baby ? BodyTypeDefOf.Baby : BodyTypeDefOf.Child)
                        : story.bodyType == BodyTypeDefOf.Child || story.bodyType == BodyTypeDefOf.Baby;
                    if (wrongBody)
                        story.bodyType = PawnGenerator.GetBodyTypeFor(clone);
                }
            }
            catch (Exception e)
            {
                Log.Warning($"MPCompat :: Character Editor: could not settle the editor copy {clone}: {e}");
            }
            finally
            {
                Rand.PopState();
            }
        }

        private static List<string> DryRunUnresolved(Pawn real, byte[] raw)
        {
            var realThings = AllThings(real).Where(t => t.thingIDNumber >= 0).ToList();
            try
            {
                CharacterEditorPawnEdit.loadTarget = real;
                ReadExposable<CharacterEditorPawnEdit>(raw);
                return lastUnresolved;
            }
            catch (Exception e)
            {
                return new List<string> { "load failed: " + e.Message };
            }
            finally
            {
                CharacterEditorPawnEdit.loadTarget = null;
                // The test load registered its container items under the real things' ids.
                var thingsById = thingsByIdProperty.GetValue(null);
                var dict = SharedCrossRefsDict();
                foreach (var thing in realThings)
                {
                    thingsByIdRegister(thingsById, thing);
                    if (dict != null)
                        dict[thing.GetUniqueLoadID()] = thing;
                }
            }
        }

        private static Dictionary<string, byte[]> SerializeTrackers(Pawn pawn)
        {
            var result = new Dictionary<string, byte[]>();
            foreach (var field in TrackerFields)
            {
                if (AccessTools.Field(typeof(Pawn), field).GetValue(pawn) is IExposable tracker)
                    result[field] = WriteExposable(tracker);
            }
            return result;
        }

        #endregion

        #region Synced apply

        // Synced. Runs on every peer, the sender included, from the same bytes. Applies (payload may be null when
        // nothing changed), then releases the edit lock - and with it the pause - in the same command.
        private static void ApplyEdit(int targetId, byte[] payload)
        {
            try
            {
                if (payload == null)
                    return;
                var target = ResolvePawn(targetId);
                if (target == null || target.Destroyed || target.Dead)
                {
                    Log.Warning($"MPCompat :: Character Editor: edit of pawn {targetId} dropped (pawn gone or dead).");
                    return;
                }
                ApplyPayload(target, payload);
            }
            finally
            {
                editLocks.Remove(targetId);
            }
        }

        // Synced. Locks the pawn for its editor; the pause lock holds its map while locked.
        private static void BeginEdit(int targetId, string owner)
        {
            if (editLocks.TryGetValue(targetId, out var current) && current.owner != owner)
                return; // two players took it at once: the first keeps it (the other's apply still lands, last wins)
            var pawn = ResolvePawn(targetId);
            if (pawn != null)
                editLocks[targetId] = (pawn, owner);
        }

        // Synced, sent by the host: the player left (or never was there when the lock arrived).
        private static void ReleaseOwner(string owner)
        {
            foreach (var id in editLocks.Where(kv => kv.Value.owner == owner).Select(kv => kv.Key).ToList())
                editLocks.Remove(id);
        }

        private static bool IsEditPausing(Map map)
        {
            if (editLocks.Count == 0)
                return false;
            foreach (var (pawn, _) in editLocks.Values)
            {
                if (pawn == null || pawn.Destroyed)
                    continue;
                var pawnMap = pawn.MapHeld;
                if (pawnMap == null || pawnMap == map)
                    return true;
            }
            return false;
        }

        private static Pawn ResolvePawn(int id)
        {
            if (MP.TryGetThingById(id, out var thing) && thing is Pawn pawn)
                return pawn;
            return Find.WorldPawns?.AllPawnsAliveOrDead.FirstOrDefault(p => p.thingIDNumber == id);
        }

        private static void PostWindowClose(Window __instance)
        {
            suppressedWindows.Remove(__instance);
            if (editorUIType == null || __instance.GetType() != editorUIType || !MP.IsInMultiplayer || !ready)
                return;
            var current = CurrentEditorPawn();
            if (current != null && clones.ContainsKey(current))
                AccessTools.PropertySetter(ceditorType, "Pawn").Invoke(apiGetter(null), new object[] { null });
        }

        private static void PostGameLoad()
        {
            // Not saved: every peer starts a loaded game (join point included) without locks.
            editLocks.Clear();
            suppressedWindows.Clear();
            releaseSent.Clear();
            resendLocks = clones.Count > 0;
        }

        private static void PostRootUpdate()
        {
            if (!MP.IsInMultiplayer || !MP.InInterface)
                return;
            if (resendLocks)
            {
                resendLocks = false;
                // The load made new objects: point the open clone at the reloaded pawn and things, or drop it.
                foreach (var pair in clones.ToList())
                {
                    var real = ResolvePawn(pair.Value.real.thingIDNumber);
                    if (real == null)
                    {
                        clones.Remove(pair.Key);
                        continue;
                    }
                    pair.Value.real = real;
                    pair.Value.realThings = AllThings(real).Where(t => t.thingIDNumber >= 0)
                        .GroupBy(t => t.thingIDNumber).ToDictionary(g => g.Key, g => g.First());
                    Send(() => BeginEdit(real.thingIDNumber, MP.PlayerName));
                }
            }
            if (!MP.IsHosting || editLocks.Count == 0 || UnityEngine.Time.frameCount % 60 != 0)
                return;
            var present = new HashSet<string>(MP.GetPlayers().Select(p => p.Username));
            foreach (var owner in editLocks.Values.Select(v => v.owner).Distinct().ToList())
            {
                if (present.Contains(owner) || !releaseSent.Add(owner))
                    continue;
                Send(() => ReleaseOwner(owner));
            }
            releaseSent.RemoveWhere(o => editLocks.Values.All(v => v.owner != o));
        }

        private static void ApplyPayload(Pawn target, byte[] payload)
        {

            var xml = Gunzip(payload);
            var present = PresentTrackers(xml);

            // Objects of the trackers being replaced leave the shared registries before loading, so references
            // inside the payload resolve to the new copies instead of the old objects.
            var oldReferenceables = new List<ILoadReferenceable>();
            foreach (var field in present)
                if (AccessTools.Field(typeof(Pawn), field).GetValue(target) is { } oldTracker)
                    CollectReferenceables(oldTracker, oldReferenceables);
            var dict = SharedCrossRefsDict();
            var thingsById = thingsByIdProperty.GetValue(null);
            foreach (var obj in oldReferenceables)
            {
                var key = obj.GetUniqueLoadID();
                if (dict != null && dict.TryGetValue(key, out var registered) && registered == obj)
                    dict.Remove(key);
                if (obj is Thing thing && thingsByIdGetValueSafe(thingsById, thing.thingIDNumber) == thing)
                    thingsByIdUnregister(thingsById, thing);
            }

            // Loading constructs the trackers against the pawn as it is before the apply: Pawn_NeedsTracker's constructor
            // adds the needs the old pawn should have, each drawing its initial level from Rand, and the loaded list then
            // replaces them (live 0.8.36 desync: an adult -> child edit, Need_Joy drawn on the host only). Nothing the
            // load draws may reach the world Rand; the seed comes from the command's own data.
            CharacterEditorPawnEdit edit;
            Rand.PushState(Gen.HashCombineInt(target.thingIDNumber, payload.Length));
            try
            {
                CharacterEditorPawnEdit.loadTarget = target;
                edit = ReadExposable<CharacterEditorPawnEdit>(xml);
                if (lastUnresolved.Count > 0)
                    Log.Warning($"MPCompat :: Character Editor: applying the edit of {target}, unresolved references:\n" +
                                string.Join("\n", lastUnresolved));
            }
            finally
            {
                CharacterEditorPawnEdit.loadTarget = null;
                Rand.PopState();
            }
            if (edit == null)
            {
                Log.Error($"MPCompat :: Character Editor: could not load the edit of {target}.");
                foreach (var obj in oldReferenceables)
                {
                    if (dict != null)
                        dict[obj.GetUniqueLoadID()] = obj;
                    if (obj is Thing thing)
                        thingsByIdRegister(thingsById, thing);
                }
                return;
            }

            var oldHealthState = target.health?.State ?? PawnHealthState.Mobile;
            var oldApparel = target.apparel?.WornApparel?.ToList();
            var oldLifeStageIndex = target.ageTracker == null ? -1 : cachedLifeStageIndexField(target.ageTracker);

            foreach (var pair in edit.trackers)
            {
                if (pair.Value == null)
                    continue;
                AccessTools.Field(typeof(Pawn), pair.Key).SetValue(target, pair.Value);
            }

            // A loaded age tracker has cachedLifeStageIndex -1: the first DevelopmentalStage read (needs, stats) would
            // run RecalculateLifeStageIndex in Playing state and "start" the current life stage with
            // previousLifeStage = null - LifeStageWorker_HumanlikeAdult.Notify_LifeStageStarted dereferences it for
            // colonists (live 0.8.33/0.8.35 NRE "should have Need Chemical_Alcohol"), and a real stage change would
            // re-run backstory replacement (vanilla, ZCB) over what the editor set. The editor copy already went
            // through any stage change: take its stage (payload), else keep the pawn's own.
            if (edit.trackers.TryGetValue("ageTracker", out var age) && age is Pawn_AgeTracker newAge)
            {
                var index = edit.lifeStageIndex >= 0 ? edit.lifeStageIndex : oldLifeStageIndex;
                var stages = target.RaceProps?.lifeStageAges;
                if (index >= 0 && stages != null && index < stages.Count)
                    cachedLifeStageIndexField(newAge) = index;
            }
            if (edit.trackers.ContainsKey("genes"))
                PointGenesAt(target);

            // New objects made in the editor carry interface (negative) ids: real ids now, in payload order.
            var newReferenceables = new List<ILoadReferenceable>();
            foreach (var pair in edit.trackers)
                if (pair.Value != null)
                    CollectReferenceables(pair.Value, newReferenceables);
            foreach (var obj in newReferenceables)
                AssignRealId(obj);
            foreach (var obj in newReferenceables)
            {
                if (dict != null)
                    dict[obj.GetUniqueLoadID()] = obj;
                if (obj is Thing thing && thing.def.HasThingIDNumber && thing.thingIDNumber >= 0)
                    thingsByIdRegister(thingsById, thing);
            }

            if (edit.name != null)
                target.Name = edit.name;
            if (edit.gender >= 0)
                target.gender = (Gender)edit.gender;

            // Forced apparel points at the old apparel objects: follow them by id.
            if (edit.trackers.ContainsKey("apparel") && target.outfits?.forcedHandler != null && oldApparel != null)
            {
                var forced = forcedApsField(target.outfits.forcedHandler);
                var forcedIds = new HashSet<int>(forced.Select(a => a.thingIDNumber));
                forced.Clear();
                foreach (var apparel in target.apparel.WornApparel)
                    if (forcedIds.Contains(apparel.thingIDNumber))
                        forced.Add(apparel);
            }

            if (edit.trackers.TryGetValue("health", out var health) && health is Pawn_HealthTracker newHealth)
                healthStateField(newHealth) = oldHealthState;

            // A reference that did not resolve stays as it was instead of becoming null.
            if (edit.factionChanged && (edit.faction != null || edit.factionLoadId == null) && target.Faction != edit.faction)
                target.SetFaction(edit.faction);
            if (edit.ideoChanged && target.ideo != null && edit.ideo != null && target.ideo.Ideo != edit.ideo)
                target.ideo.SetIdeo(edit.ideo);

            Notify(target, edit);
        }

        private static void PointGenesAt(Pawn pawn)
        {
            if (pawn.genes?.GenesListForReading == null)
                return;
            foreach (var gene in pawn.genes.GenesListForReading)
                gene.pawn = pawn;
        }

        private static void Notify(Pawn target, CharacterEditorPawnEdit edit)
        {
            void Try(Action action)
            {
                try { action(); }
                catch (Exception e) { Log.Warning($"MPCompat :: Character Editor: after applying the edit of {target}: {e}"); }
            }

            var touchesGear = edit.trackers.ContainsKey("apparel") || edit.trackers.ContainsKey("equipment") ||
                              edit.trackers.ContainsKey("inventory") || edit.trackers.ContainsKey("health");
            if (touchesGear && target.Spawned && target.jobs != null)
                Try(() => target.jobs.StopAll());
            if (touchesGear)
                Try(() => target.meleeVerbs?.Notify_PawnDespawned());
            // Not "did the stage change": the old stage is this peer's pre-apply state. Idempotent, post-apply state only.
            if (edit.trackers.ContainsKey("ageTracker") && target.SpawnedOrAnyParentSpawned)
                Try(() => PawnComponentsUtility.AddAndRemoveDynamicComponents(target));
            Try(() => target.health?.hediffSet?.DirtyCache());
            Try(() => target.health?.capacities?.Notify_CapacityLevelsDirty());
            Try(() => target.health?.summaryHealth?.Notify_HealthChanged());
            Try(() => target.skills?.Notify_SkillDisablesChanged());
            Try(() => target.Notify_DisabledWorkTypesChanged());
            Try(() => target.needs?.AddOrRemoveNeedsAsAppropriate());
            Try(() => target.apparel?.Notify_ApparelChanged());
            Try(() => target.health?.CheckForStateChange(null, null));
            Try(() => target.Drawer?.renderer?.SetAllGraphicsDirty());
            Try(() => PortraitsCache.SetDirty(target));
            Try(() => RefreshModCaches(target));
        }

        private static List<string> PresentTrackers(byte[] xml)
        {
            var result = new List<string>();
            var doc = (XmlDocument)loadDocumentMethod.Invoke(null, new object[] { xml });
            var holder = doc.DocumentElement?.FirstChild;
            if (holder == null)
                return result;
            foreach (var field in TrackerFields)
            {
                var node = holder[field];
                if (node != null && node.Attributes?["IsNull"] == null)
                    result.Add(field);
            }
            return result;
        }

        // Things (recursively through the tracker's containers), hediffs, genes, abilities and surgery bills.
        private static void CollectReferenceables(object tracker, List<ILoadReferenceable> into)
        {
            if (tracker is IThingHolder holder)
            {
                var things = new List<Thing>();
                ThingOwnerUtility.GetAllThingsRecursively(holder, things, true);
                into.AddRange(things.Where(t => t.def.HasThingIDNumber));
            }
            switch (tracker)
            {
                case Pawn_HealthTracker health:
                    if (health.hediffSet?.hediffs != null)
                        into.AddRange(health.hediffSet.hediffs);
                    if (health.surgeryBills?.Bills != null)
                        into.AddRange(health.surgeryBills.Bills);
                    break;
                case Pawn_GeneTracker genes:
                    if (genes.GenesListForReading != null)
                        into.AddRange(genes.GenesListForReading);
                    break;
                case Pawn_AbilityTracker abilities:
                    if (abilities.abilities != null)
                        into.AddRange(abilities.abilities);
                    break;
            }
        }

        private static void AssignRealId(ILoadReferenceable obj)
        {
            switch (obj)
            {
                case Thing thing when thing.thingIDNumber < 0:
                    thing.thingIDNumber = -1;
                    ThingIDMaker.GiveIDTo(thing);
                    break;
                case Hediff hediff when hediff.loadID < 0:
                    hediff.loadID = Find.UniqueIDsManager.GetNextHediffID();
                    break;
                case Gene gene when gene.loadID < 0:
                    gene.loadID = Find.UniqueIDsManager.GetNextGeneID();
                    break;
                case Ability ability when ability.Id < 0:
                    ability.Id = Find.UniqueIDsManager.GetNextAbilityID();
                    break;
                case Bill bill when billLoadIdField(bill) < 0:
                    billLoadIdField(bill) = Find.UniqueIDsManager.GetNextBillID();
                    break;
            }
        }

        #endregion

        #region Helpers

        private static IEnumerable<Thing> AllThings(Pawn pawn)
        {
            var things = new List<Thing>();
            ThingOwnerUtility.GetAllThingsRecursively(pawn, things, true);
            return things.Where(t => t.def.HasThingIDNumber);
        }

        private static Dictionary<string, ILoadReferenceable> SharedCrossRefsDict() =>
            sharedCrossRefsProperty.GetValue(null) is LoadedObjectDirectory dir ? allObjectsByLoadID(dir) : null;

        // Trackers and the payload reference live objects on purpose (the pawn itself via Gene.pawn, other pawns in
        // memories, ideo / precepts / policies): they resolve against the live game on load, and the sender's dry run
        // refuses a payload whose references do not. Scribe's "referenced but is not deep-saved" warning (with a full
        // stack each) is noise for these writes.
        private static bool writing;

        private static byte[] WriteExposable(IExposable obj)
        {
            writing = true;
            try
            {
                return (byte[])writeExposableMethod.Invoke(null, new object[] { obj, "root", false, null });
            }
            finally
            {
                writing = false;
            }
        }

        // Multiplayer's shared cross-ref table does not hold every live game object (live 0.8.33 on a joined client:
        // Ideo_21, ApparelPolicy / DrugPolicy / FoodPolicy unresolved, Pawn_IdeoTracker PostLoadInit NRE). Each load
        // registers the live ideoligions (and precepts), apparel / drug / food / reading policies, factions and pawns
        // the table is missing, for the duration of the load only - the same set on every peer - and collects the
        // references that still did not resolve.
        private static List<string> unresolvedReferences;
        private static List<string> lastUnresolved = new();

        private static T ReadExposable<T>(byte[] data) where T : IExposable
        {
            var dict = SharedCrossRefsDict();
            var added = new List<(string key, ILoadReferenceable obj)>();
            void Add(ILoadReferenceable obj)
            {
                if (obj == null || dict == null)
                    return;
                string key;
                try { key = obj.GetUniqueLoadID(); }
                catch { return; }
                if (key == null || dict.ContainsKey(key))
                    return;
                dict[key] = obj;
                added.Add((key, obj));
            }

            if (Find.IdeoManager != null)
                foreach (var ideo in Find.IdeoManager.IdeosListForReading)
                {
                    Add(ideo);
                    foreach (var precept in ideo.PreceptsListForReading)
                        Add(precept);
                }
            var game = Current.Game;
            if (game != null)
            {
                foreach (var policy in game.outfitDatabase?.AllOutfits ?? Enumerable.Empty<ApparelPolicy>()) Add(policy);
                foreach (var policy in game.drugPolicyDatabase?.AllPolicies ?? Enumerable.Empty<DrugPolicy>()) Add(policy);
                foreach (var policy in game.foodRestrictionDatabase?.AllFoodRestrictions ?? Enumerable.Empty<FoodPolicy>()) Add(policy);
                foreach (var policy in game.readingPolicyDatabase?.AllReadingPolicies ?? Enumerable.Empty<ReadingPolicy>()) Add(policy);
            }
            if (Find.FactionManager != null)
                foreach (var faction in Find.FactionManager.AllFactions)
                    Add(faction);
            foreach (var pawn in PawnsFinder.All_AliveOrDead)
                Add(pawn);

            unresolvedReferences = new List<string>();
            try
            {
                return (T)readExposableMethod.MakeGenericMethod(typeof(T)).Invoke(null, new object[] { data, null });
            }
            finally
            {
                lastUnresolved = unresolvedReferences;
                unresolvedReferences = null;
                if (dict != null)
                    foreach (var (key, obj) in added)
                        if (dict.TryGetValue(key, out var registered) && registered == obj)
                            dict.Remove(key);
            }
        }

        private static bool PreLogWarning(string text)
        {
            if (writing && text != null && text.Contains("but is not deep-saved"))
                return false;
            if (unresolvedReferences != null && text != null && text.StartsWith("Could not resolve reference") &&
                !text.Contains("by using thingIDNumber instead"))
                unresolvedReferences.Add(text);
            return true;
        }

        private static byte[] Gzip(byte[] data)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionMode.Compress))
                gzip.Write(data, 0, data.Length);
            return output.ToArray();
        }

        private static byte[] Gunzip(byte[] data)
        {
            using var input = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
            using var output = new MemoryStream();
            input.CopyTo(output);
            return output.ToArray();
        }

        #endregion
    }

    // The payload of one Character Editor edit: the changed pawn trackers plus name, gender, faction and
    // ideoligion. Trackers load with the edited pawn as constructor argument (loadTarget).
    public class CharacterEditorPawnEdit : IExposable
    {
        internal static Pawn loadTarget;

        public Dictionary<string, IExposable> trackers = new();
        public Name name;
        public int gender = -1;
        public bool factionChanged;
        public Faction faction;
        public bool ideoChanged;
        public Ideo ideo;
        public string factionLoadId;
        public string ideoLoadId;
        public int lifeStageIndex = -1;

        public void ExposeData()
        {
            foreach (var field in CharacterEditor.TrackerFields)
            {
                if (Scribe.mode == LoadSaveMode.Saving)
                {
                    if (!trackers.TryGetValue(field, out var tracker) || tracker == null)
                        continue;
                    Scribe_Deep.Look(ref tracker, field);
                }
                else
                {
                    trackers.TryGetValue(field, out var tracker);
                    Scribe_Deep.Look(ref tracker, field, loadTarget);
                    if (tracker != null)
                        trackers[field] = tracker;
                }
            }
            Scribe_Deep.Look(ref name, "name");
            Scribe_Values.Look(ref gender, "gender", -1);
            Scribe_Values.Look(ref factionChanged, "factionChanged");
            Scribe_References.Look(ref faction, "faction");
            Scribe_Values.Look(ref ideoChanged, "ideoChanged");
            Scribe_References.Look(ref ideo, "ideo");
            Scribe_Values.Look(ref factionLoadId, "factionLoadId");
            Scribe_Values.Look(ref ideoLoadId, "ideoLoadId");
            Scribe_Values.Look(ref lifeStageIndex, "lifeStageIndex", -1);
        }
    }
}
