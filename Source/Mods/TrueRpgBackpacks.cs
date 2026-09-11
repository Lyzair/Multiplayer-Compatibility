using System;
using System.Linq;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>True RPG Backpacks by astryl</summary>
/// <remarks>
/// An add-on for True RPG Inventory: wearing a backpack adds a second inventory grid, and which of
/// the two grids an item lives in is kept in <c>BackpackGridState</c>, a saved game component.
/// That component is written from the gear tab's draw path, which is the only sync problem the mod
/// has - everything else it adds is either read-only simulation (the carry capacity postfix, the
/// grid capacity prefixes) or client-local UI plumbing.
///
/// The sealed-pack loot roll is a separate, unsyncable hazard - see the note at the end of the
/// constructor.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3744208438"/>
[MpCompatFor("astryl.truerpgbackpacks")]
public class TrueRpgBackpacks
{
    // Singleton GameComponent, looked up again on the receiving side rather than serialised.
    private static Type backpackGridStateType;

    public TrueRpgBackpacks(ModContentPack mod)
    {
        #region Saved grid membership written from the tab

        backpackGridStateType = AccessTools.TypeByName("RPGBackpack.BackpackGridState");
        if (backpackGridStateType != null)
        {
            MP.RegisterSyncWorker<GameComponent>(SyncBackpackGridState, backpackGridStateType);

            // BackpackGridState holds the set of thing IDs that belong to the backpack grid instead
            // of the main one, and it is part of the save (ExposeData writes "rpgBackpackMembers").
            //
            // Both writers are the mod's prefixes on InventoryGrid.Draw and InventoryGrid.DrawList:
            // they note which grid the tab's cursor item was dropped into and call Add or Remove
            // accordingly, straight out of OnGUI. Left alone, one client's drag silently rewrites
            // saved state the other clients never see.
            //
            // Both take the Thing as an explicit argument - the caller reads InventoryGrid.CursorThing
            // before calling - so they sync as-is, with the per-client cursor resolved on the issuing
            // client and only the resulting Thing travelling with the command.
            //
            // These are also called from simulation: CompBackpackContents.Notify_Equipped adds every
            // item it tips out of a sealed pack into the backpack grid. That is fine - MP only
            // intercepts a synced method when it is invoked from the interface, so the call inside
            // the (already synced) equip command executes normally instead of queueing a second one.
            TrySyncMethod("RPGBackpack.BackpackGridState:Add");
            TrySyncMethod("RPGBackpack.BackpackGridState:Remove");
        }
        else
        {
            Log.Warning("MPCompat :: True RPG Backpacks - could not find BackpackGridState, skipping its sync methods");
        }

        #endregion

        // Nothing else here needs syncing:
        //
        // - Capacity_Patch (MassUtility.Capacity) and BackpackManager.CapacityBonus/HasPack read
        //   worn apparel and a DefModExtension only, so they are deterministic simulation.
        // - The GridLayoutEngine.CanFitNew / MaxCountFor prefixes only replace the results of the
        //   parent mod's grid capacity check, which True RPG Inventory's own compat patch already
        //   turns off in multiplayer.
        // - BackpackPatches.Reentrant/CurrentGrid, InventoryGrid.LastGridRect and TrueGearTab.Dirty
        //   are per-client draw state that never reaches simulation.
        // - Dialog_BackpackLoot and RPGBackpackSettings edit mod settings, which are per-client by
        //   definition and not part of the save.
        //
        // Not handled here, because it cannot be fixed by syncing: CompBackpackContents.PostPostMake
        // rolls the contents of a sealed pack from ThingMaker.MakeThing - that is simulation - and
        // every input to that roll comes from the mod's settings (lootEnabled, fillChance, minItems,
        // maxItems, maxItemValue and the denied-loot list). Players therefore have to run this mod
        // with identical settings. A mismatch is not a cosmetic difference: the Rand.Chance call is
        // inside the lootEnabled test, so a client with loot disabled draws no Rand value where the
        // others draw one, and the generated items consume thing IDs from the shared counter, so
        // both the rand stream and every later thingIDNumber drift apart. Multiplayer's join
        // handshake does not compare mod settings, so nothing catches this.
        //
        // The alternative would be to suppress pack generation entirely in multiplayer, which is
        // deterministic regardless of settings but removes one of the mod's advertised features from
        // every multiplayer game, including correctly configured ones. That trade-off is left to the
        // player rather than made here.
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
            Log.Warning($"MPCompat :: True RPG Backpacks - could not find {methodName}, skipping");
            return;
        }

        MP.RegisterSyncMethod(method);
    }

    private static void SyncBackpackGridState(SyncWorker sync, ref GameComponent comp)
    {
        // Singleton, so there is nothing to write - the reader looks it up again.
        if (!sync.isWriting)
            comp = Current.Game?.components?.FirstOrDefault(c => c.GetType() == backpackGridStateType);
    }
}
