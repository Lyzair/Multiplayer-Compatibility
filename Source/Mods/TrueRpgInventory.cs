using System;
using System.Linq;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>True RPG Inventory by astryl</summary>
/// <remarks>
/// A diablo-style paper doll + grid inventory tab. Almost every feature it adds mutates saved game
/// state directly out of <c>Event.current</c> mouse handling in the tab's draw code, with no sync
/// layer of its own, so the whole surface has to be routed through MP:
/// <list type="bullet">
/// <item>equip/wear/unequip/drop/sidearm handling (<c>GearCommands</c>),</item>
/// <item>the two saved components the tab writes (<c>GridStateComponent</c>, <c>StripMarkComponent</c>),</item>
/// <item>socketing, and the shims for Horadric Cube / Dual Wield / Scrolls and Potions.</item>
/// </list>
/// It also swaps the vanilla trade window out for its own, which cannot be made MP-correct - see
/// <see cref="DisableTradeRedirectPrefix"/>.
/// The gear tab and the trade window rewrite the mod's settings file during play (view toggles, stat/affix panels,
/// trade grid/list view, per-def icon size/rotation and slot pins). In multiplayer every setting is per-player:
/// the only simulation reader, GridCapacity.ShouldEnforce (mechanicalGrid, vanillaView, and through the footprint
/// sizes customIconRules), is forced off below, the trade redirect (useRpgTradeWindow) is disabled, and the rest
/// is drawing, gizmo visibility and hotkeys. The mod is added to Multiplayer's ignored-config list, so a client that
/// used the tab does not fail the next join's config comparison.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3744201621"/>
[MpCompatFor("astryl.truerpginventory")]
public class TrueRpgInventory
{
    // GridStateComponent is a singleton GameComponent, StripMarkComponent is one MapComponent per
    // map. Both are looked up again on the receiving side rather than serialised, so the sync
    // workers below need their runtime types.
    private static Type gridStateComponentType;
    private static Type stripMarkComponentType;

    // Set while TrueRPGInventory.GridLayoutEngine.Compute is on the stack. See ComputePrefix.
    private static bool inGridLayoutCompute;

    public TrueRpgInventory(ModContentPack mod)
    {
        IgnoreSettingsFile(mod.PackageIdPlayerFacing);

        #region Gear commands - the backbone

        // Every one of these moves Things between a pawn's inventory/equipment/apparel (or adds and
        // removes a Strip designation) and is called straight from the gear tab's mouse handling:
        // InventoryGrid.HandleInput, the PaperDoll slot drop handlers, the DollSlot float menus and
        // CursorOverlay.OnGUI. All of them take their operands as explicit arguments, so they sync
        // as-is with no context.
        //
        // DropNearby takes the target cell as an IntVec3 argument (the caller reads UI.MouseCell()
        // before calling), so the per-client cursor position is captured on the issuing client and
        // travels with the command - no SyncContext needed.
        //
        // CycleWeapon and MakeSidearm call the other entries in this list internally; that is fine,
        // MP only intercepts a synced method when it is invoked from the interface, so the nested
        // calls just execute normally while the outer command is being replayed.
        foreach (var methodName in new[]
                 {
                     "ToggleStripDesignation", // strip designation toggle on the tab header
                     "ToggleForced",           // force-wear toggle in the paper doll float menu
                     "Wear",
                     "Equip",
                     "UnequipToInventory",
                     "DropAtFeet",
                     "DropNearby",             // drag an item out of the tab and onto the map
                     "CycleWeapon",            // weapon-cycle button under the paper doll
                     "MakeSidearm",
                 })
            TrySyncMethod($"TrueRPGInventory.GearCommands:{methodName}");

        #endregion

        #region Disable-under-MP prefixes

        // The mod replaces the vanilla trade window: Patch_TradeRedirect is a prefix on
        // Dialog_Trade.PostOpen that removes the vanilla dialog from the window stack and opens its
        // own Dialog_RPGTrade against a raw TradeSession, whose confirm button calls
        // TradeDeal.TryExecute directly and whose rows write Tradeable.CountToTransfer in place.
        //
        // MP owns the vanilla trade flow end to end - it replaces it with a shared trade session
        // driven off Dialog_Trade's constructor, DoWindowContents, CacheTradeables and Close - so a
        // window that never goes through Dialog_Trade cannot participate in it, and there is no way
        // to re-implement a shared session for a third-party window from out here. Turning the
        // redirect off in multiplayer is the correct fix rather than a shortcut: players fall back
        // to MP's own synced trade window, which is fully functional, and lose only the cosmetic
        // restyling. Singleplayer is untouched.
        PatchToDisableInMp("TrueRPGInventory.Patch_TradeRedirect:Prefix",
            nameof(DisableTradeRedirectPrefix));

        // GridCapacity.ShouldEnforce gates the mod's postfixes on
        // MassUtility.WillBeOverEncumberedAfterPickingUp and CountToPickUpUntilOverEncumbered, and
        // it reads TrueRPGInventoryMod.Settings.mechanicalGrid / .vanillaView - per-client mod
        // settings - to decide. Those two MassUtility methods are simulation code (hauling work
        // givers, JobDriver_TakeInventory, Pick Up And Haul), so two players running different
        // settings get different pawn AI on the same tick.
        //
        // The settings are not part of the save and cannot be sensibly synced, so the grid capacity
        // limit is simply not enforced in multiplayer. This also makes the frame-keyed memo in
        // GridLayoutEngine (TryMemo/StoreMemo compare against Time.frameCount, and a variable
        // number of ticks share a frame depending on the client's framerate) unreachable from
        // simulation, so it needs no patch of its own.
        PatchToDisableInMp("TrueRPGInventory.GridCapacity:ShouldEnforce",
            nameof(DisableGridCapacityPrefix));

        #endregion

        #region Saved components written from the tab

        gridStateComponentType = AccessTools.TypeByName("TrueRPGInventory.GridStateComponent");
        if (gridStateComponentType != null)
        {
            MP.RegisterSyncWorker<GameComponent>(SyncGridStateComponent, gridStateComponentType);

            // Sidearm visibility. Saved in the game component, and read back by
            // GearCommands.SwapSidearms, which feeds CycleWeapon - so it is not purely cosmetic.
            // Toggled from InventoryGrid.HandleInput's drop handlers.
            TrySyncMethod("TrueRPGInventory.GridStateComponent:SetShownWeapon");

            // Grid slot positions, also saved in the game component. Only the deliberate
            // drag-and-drop writes are synced; the bulk auto-placement writes are suppressed
            // instead, see ComputePrefix below.
            TrySyncMethod("TrueRPGInventory.GridStateComponent:SetPos");

            // GridLayoutEngine.Compute(..., usePositions: true) auto-assigns a slot to every item
            // that has none and writes it back through SetPos. It runs from InventoryGrid's draw
            // path, i.e. every frame the tab is open, so it would both spam sync commands and (left
            // unsynced) write saved state on whichever client happens to be looking at the tab.
            //
            // Suppressing SetPos for the duration of Compute fixes both: auto-placement stays
            // client-local and is recomputed identically everywhere from the same inventory list
            // (FindFirstFit is deterministic), while an explicit drag still syncs.
            //
            // SetPos therefore carries both a sync registration and a guard prefix, which is only
            // safe because MP implements sync interception as a transpiler on the method body, not
            // as a prefix - so the guard below always gets to decide first, with no priority
            // juggling. Do not convert the guard to a postfix.
            var computeMethod = AccessTools.Method("TrueRPGInventory.GridLayoutEngine:Compute");
            var setPosMethod = AccessTools.Method("TrueRPGInventory.GridStateComponent:SetPos");
            if (computeMethod != null && setPosMethod != null)
            {
                MpCompat.harmony.Patch(computeMethod,
                    prefix: new HarmonyMethod(typeof(TrueRpgInventory), nameof(ComputePrefix)),
                    finalizer: new HarmonyMethod(typeof(TrueRpgInventory), nameof(ComputeFinalizer)));
                MpCompat.harmony.Patch(setPosMethod,
                    prefix: new HarmonyMethod(typeof(TrueRpgInventory), nameof(SetPosPrefix)));
            }
            else
            {
                Log.Warning("MPCompat :: True RPG Inventory - could not find GridLayoutEngine:Compute or GridStateComponent:SetPos, skipping the grid auto-placement suppression");
            }

            // Helmet/eyewear hiding badge. HeadgearHide.Toggle is static and resolves the game
            // component itself, so it is a cleaner sync target than SetHeadgearHidden (its only
            // caller) and covers the graphics-dirty call and the Publish() refresh too.
            TrySyncMethod("TrueRPGInventory.HeadgearHide:Toggle");
        }
        else
        {
            Log.Warning("MPCompat :: True RPG Inventory - could not find GridStateComponent, skipping its sync methods");
        }

        stripMarkComponentType = AccessTools.TypeByName("TrueRPGInventory.StripMarkComponent");
        if (stripMarkComponentType != null)
        {
            MP.RegisterSyncWorker<MapComponent>(SyncStripMarkComponent, stripMarkComponentType);

            // Per-item strip marks, saved in the map component and read by
            // WorkGiver_StripMarkedGear.ShouldSkip/PotentialWorkThingsGlobal - so one client
            // clicking the little strip badge while drawing the tab makes its colonists take a job
            // the other clients' colonists never take.
            TrySyncMethod("TrueRPGInventory.StripMarkComponent:Toggle");
        }
        else
        {
            Log.Warning("MPCompat :: True RPG Inventory - could not find StripMarkComponent, skipping its sync methods");
        }

        #endregion

        #region Custom pawn-to-pawn exchange window

        // Dialog_RPGExchange stages items in two client-local HashSets and its Commit button then
        // moves each of them with MoveItemTo. The staging is per-client UI state and stays
        // unsynced; MoveItemTo is static and takes (from, item, to), so syncing it turns each
        // staged item into its own command and leaves the window itself untouched.
        TrySyncMethod("TrueRPGInventory.Dialog_RPGExchange:MoveItemTo");

        #endregion

        #region Socketing

        // Dropping a socketable onto an item sockets it instantly. TryDropOnTarget is the method
        // the UI calls, but it reads InventoryGrid.CursorThing - per-client state - to find out
        // what is being dropped, so syncing it would just trade this desync for a subtler one.
        // TrySocketInstant(item, socketable) takes both Things explicitly and is the method that
        // actually mutates, so that is what gets synced.
        //
        // Consequence worth knowing: a synced method returns default(bool) on the issuing client,
        // so TryDropOnTarget sees false there and skips its Event.current.Use() and its reset of
        // InventoryGrid.CursorThing. The socketing itself happens on every client when the command
        // replays, which is what matters, but the issuing client keeps "holding" the socketable
        // until the tab next refreshes - so a fast second click can queue a second socket command.
        // Fixing that properly means clearing the cursor from out here, which cannot be done
        // without re-deciding whether the drop was legal, so it is left as a known rough edge.
        TrySyncMethod("TrueRPGInventory.Socketing:TrySocketInstant");

        #endregion

        #region Partner-mod shims

        // These live in the mod's own assembly and always resolve, whether or not the partner mod
        // is installed - they no-op internally when it is missing - so they only need a null check
        // on the method itself.

        // Horadric Cube: moves items in and out of the cube's storage from a float menu option and
        // from InventoryGrid.HandleInput. Both return bool and both callers branch on it, so on the
        // issuing client the follow-up work inside those branches is skipped: the grid slot and
        // sidearm-visibility assignment for a retrieved item, a click sound, and a tab refresh. The
        // move itself happens everywhere, the retrieved item is simply auto-placed instead of
        // placed under the cursor, and the tab corrects itself on its next periodic refresh.
        TrySyncMethod("TrueRPGInventory.CompatHoradric:TryMoveToCube");
        TrySyncMethod("TrueRPGInventory.CompatHoradric:TryTakeFromCube");

        // Dual Wield: fills the off-hand slot on a paper doll drop.
        TrySyncMethod("TrueRPGInventory.CompatDualWield:EquipOffHand");

        // Scrolls and Potions: reading a town portal scroll. Only the portal half is synced - the
        // identify half runs inside a Find.Targeter.BeginTargeting callback (a compiler-generated
        // closure whose lambda ordinal cannot be established from the mod's public surface), and
        // identifying plus consuming a charge is split across two calls with no single method
        // taking both operands, so syncing one of them alone would be worse than syncing neither.
        TrySyncMethod("TrueRPGInventory.CompatScrollsAndPotions:ActivateTownPortal");

        // Simple Sidearms needs nothing of its own: every write to its pawn memory comp
        // (EquipFromInventory, Unarm, NotifyWeaponRemoved, SetWeaponAsForced) is reached only
        // through GearCommands.Equip/UnequipToInventory/MakeSidearm/CycleWeapon, which are synced
        // above, so it comes along inside those commands.

        #endregion
    }

    private static void IgnoreSettingsFile(string packageId)
    {
        var field = AccessTools.Field("Multiplayer.Client.Util.SyncConfigs:ignoredConfigsModIds")
                    ?? AccessTools.Field("Multiplayer.Client.JoinData:ignoredConfigsModIds");
        if (field?.GetValue(null) is not string[] ignored)
        {
            Log.Warning("MPCompat :: True RPG Inventory - could not find Multiplayer's ignoredConfigsModIds, its per-player settings count as a config mismatch on join");
            return;
        }

        var id = packageId.ToLowerInvariant();
        if (!ignored.Contains(id))
            field.SetValue(null, ignored.Append(id).ToArray());
    }

    /// <summary>
    /// Registers a sync method by its full <c>Type:Method</c> name, warning instead of throwing if
    /// it is missing - a wrong AccessTools string would otherwise be a startup exception in every
    /// session.
    /// </summary>
    private static void TrySyncMethod(string methodName)
    {
        var method = AccessTools.Method(methodName);

        if (method == null)
        {
            Log.Warning($"MPCompat :: True RPG Inventory - could not find {methodName}, skipping");
            return;
        }

        MP.RegisterSyncMethod(method);
    }

    /// <summary>
    /// Harmony-patches a bool-returning method with one of the "return a fixed result in
    /// multiplayer" prefixes below.
    /// </summary>
    private static void PatchToDisableInMp(string methodName, string prefixName)
    {
        var method = AccessTools.Method(methodName);

        if (method == null)
        {
            Log.Warning($"MPCompat :: True RPG Inventory - could not find {methodName}, skipping");
            return;
        }

        MpCompat.harmony.Patch(method,
            prefix: new HarmonyMethod(typeof(TrueRpgInventory), prefixName));
    }

    // Patch_TradeRedirect.Prefix is itself a Harmony prefix on Dialog_Trade.PostOpen: returning
    // true from it lets the vanilla window open normally, which is exactly what MP's trade session
    // needs.
    private static bool DisableTradeRedirectPrefix(ref bool __result)
    {
        if (!MP.IsInMultiplayer)
            return true;

        __result = true;
        return false;
    }

    private static bool DisableGridCapacityPrefix(ref bool __result)
    {
        if (!MP.IsInMultiplayer)
            return true;

        __result = false;
        return false;
    }

    private static void ComputePrefix() => inGridLayoutCompute = true;

    // A finalizer rather than a postfix, so the flag is cleared even if the layout pass throws.
    private static void ComputeFinalizer() => inGridLayoutCompute = false;

    private static bool SetPosPrefix() => !MP.IsInMultiplayer || !inGridLayoutCompute;

    private static void SyncGridStateComponent(SyncWorker sync, ref GameComponent comp)
    {
        // Singleton, so there is nothing to write - the reader looks it up again.
        if (!sync.isWriting)
            comp = Current.Game?.components?.FirstOrDefault(c => c.GetType() == gridStateComponentType);
    }

    private static void SyncStripMarkComponent(SyncWorker sync, ref MapComponent comp)
    {
        if (sync.isWriting)
        {
            sync.Write(comp.map);
        }
        else
        {
            var map = sync.Read<Map>();
            comp = map?.components?.FirstOrDefault(c => c.GetType() == stripMarkComponentType);
        }
    }
}
