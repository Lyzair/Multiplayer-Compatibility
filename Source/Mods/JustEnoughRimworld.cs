using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Just Enough Rimworld by Astryl</summary>
/// <remarks>
/// A searchable item browser in the style of Just Enough Items. Almost all of it is read-only - a
/// prebuilt def index, a query parser, favourites kept in mod settings - and the "build this" button
/// only arms the vanilla architect designator, which multiplayer already handles.
/// <para>
/// The one thing it mutates is the bill stack: the recipe panel's "Create bill" button finds a
/// workbench and queues a <see cref="Bill_Production"/> on it. See <see cref="PreTryCreateBill"/>.
/// </para>
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3741264227"/>
[MpCompatFor("astryl.justenoughrimworld")]
public class JustEnoughRimworld
{
    // Set while JustEnoughItems.BillCreator.TryCreateBill is on the stack - see PreTryCreateBill.
    private static bool creatingBill;

    public JustEnoughRimworld(ModContentPack mod)
    {
        var tryCreateBillMethod = AccessTools.Method("JustEnoughItems.BillCreator:TryCreateBill");

        if (tryCreateBillMethod == null)
        {
            Log.Warning("MPCompat :: Just Enough Rimworld - could not find BillCreator:TryCreateBill, skipping the bill creation patch");
            return;
        }

        MP.RegisterSyncMethod(typeof(JustEnoughRimworld), nameof(SyncedCreateBill));

        MpCompat.harmony.Patch(tryCreateBillMethod,
            prefix: new HarmonyMethod(typeof(JustEnoughRimworld), nameof(PreTryCreateBill)),
            // A finalizer rather than a postfix, so the flag is cleared even if the bill build throws.
            finalizer: new HarmonyMethod(typeof(JustEnoughRimworld), nameof(PostTryCreateBill)));

        MpCompat.harmony.Patch(AccessTools.Method(typeof(BillStack), nameof(BillStack.AddBill)),
            prefix: new HarmonyMethod(typeof(JustEnoughRimworld), nameof(PreAddBill)));
    }

    /// <summary>
    /// <c>BillCreator.TryCreateBill</c> is the browser's "Create bill" button. It picks its target
    /// workbench from <c>Find.CurrentMap</c>, the nearest bench to <c>Find.Selector.SelectedPawns</c>
    /// (falling back to <c>UI.MouseCell()</c>), then adds a <see cref="Bill_Production"/> to it and
    /// returns a result struct the window turns into a message.
    /// <para>
    /// Syncing the method itself would be wrong twice over: every client would re-resolve those
    /// three per-client values and could land on a different bench, and the issuing client would get
    /// <c>default</c> back and report a failure it did not have. Instead the method is left to run
    /// normally - all of its map scanning is read-only and the choice it makes is the choice the
    /// clicking player intended - and only the single mutating call inside it, the
    /// <c>billStack.AddBill</c>, is lifted out into a synced command carrying the bench it already
    /// picked. The local UI still gets its real result and its missing-ingredient message; the bill
    /// itself lands on every client on the next tick.
    /// </para>
    /// <para>
    /// The <see cref="Bill_Production"/> the mod constructs and we discard on the issuing client is
    /// harmless: multiplayer hands out negative throwaway ids while the interface is running, so it
    /// does not move the shared bill id counter.
    /// </para>
    /// </summary>
    private static void PreTryCreateBill() => creatingBill = true;

    private static void PostTryCreateBill() => creatingBill = false;

    private static bool PreAddBill(BillStack __instance, Bill bill)
    {
        // Narrowly scoped on purpose: this is a vanilla method, and the flag is only ever set for
        // the duration of the mod's own bill creation on the client that clicked.
        if (!MP.IsInMultiplayer || !creatingBill || MP.IsExecutingSyncCommand)
            return true;

        if (__instance?.billGiver is not Thing billGiver || bill?.recipe == null)
            return true;

        SyncedCreateBill(billGiver, bill.recipe);
        return false;
    }

    // Mirrors what BillCreator does, down to the Bill_Production it builds, so the bill everyone
    // ends up with is the bill the mod meant to create.
    private static void SyncedCreateBill(Thing billGiver, RecipeDef recipe)
    {
        if (billGiver is IBillGiver giver && recipe != null)
            giver.BillStack.AddBill(new Bill_Production(recipe));
    }
}
