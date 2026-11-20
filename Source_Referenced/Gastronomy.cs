using System;
using System.Collections.Generic;
using System.Linq;
using CashRegister;
using Gastronomy.Dining;
using Gastronomy.Restaurant;
using Gastronomy.Waiting;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Gastronomy by Orion</summary>
    /// <see href="https://github.com/OrionFive/Gastronomy"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2279786905"/>
    [MpCompatFor("Orion.Gastronomy")]
    internal class Gastronomy
    {
        #region Fields

        // RestaurantController
        private static ISyncField openForBusinessField;
        private static ISyncField allowGuestsField;
        private static ISyncField allowColonistsField;
        private static ISyncField allowPrisonersField;
        private static ISyncField allowSlavesField;
        private static ISyncField guestPricePercentageField;

        #endregion

        #region Main patch

        public Gastronomy(ModContentPack mod)
        {
            // Don't even ask why it needs to be execute late. If it isn't then it breaks other mods (VFE Security and VFE Mechanoids). That's all I know.
            LongEventHandler.ExecuteWhenFinished(LatePatch);
        }

        private static void LatePatch()
        {
            var type = typeof(RestaurantController);
            openForBusinessField = MP.RegisterSyncField(type, nameof(RestaurantController.openForBusiness));
            allowGuestsField = MP.RegisterSyncField(type, nameof(RestaurantController.allowGuests));
            allowColonistsField = MP.RegisterSyncField(type, nameof(RestaurantController.allowColonists));
            allowPrisonersField = MP.RegisterSyncField(type, nameof(RestaurantController.allowPrisoners));
            allowSlavesField = MP.RegisterSyncField(type, nameof(RestaurantController.allowSlaves));
            guestPricePercentageField = MP.RegisterSyncField(type, nameof(RestaurantController.guestPricePercentage));
            MP.RegisterSyncMethod(type, nameof(RestaurantController.Name));
            MP.RegisterSyncMethod(type, nameof(RestaurantController.LinkRegister));
            MP.RegisterSyncWorker<RestaurantController>(SyncRestaurantController, type);

            type = typeof(RestaurantsManager);
            MP.RegisterSyncMethod(type, nameof(RestaurantsManager.AddRestaurant)).SetContext(SyncContext.MapSelected);
            MP.RegisterSyncMethod(type, nameof(RestaurantsManager.DeleteRestaurant));
            MpCompat.harmony.Patch(AccessTools.Method(type, nameof(RestaurantsManager.AddRestaurant)),
                prefix: new HarmonyMethod(typeof(Gastronomy), nameof(PreAddRestaurant)),
                postfix: new HarmonyMethod(typeof(Gastronomy), nameof(PostAddRestaurant)));

            type = typeof(ITab_Register_Restaurant);
            MpCompat.harmony.Patch(AccessTools.Method(type, nameof(ITab_Register_Restaurant.FillTab)),
                prefix: new HarmonyMethod(typeof(Gastronomy), nameof(PreFillTab)),
                finalizer: new HarmonyMethod(typeof(Gastronomy), nameof(PostFillTab)));
            MpCompat.harmony.Patch(AccessTools.Method(type, nameof(ITab_Register_Restaurant.SetRestaurant)),
                prefix: new HarmonyMethod(typeof(Gastronomy), nameof(PreSetRestaurant)));
            // Forgive a patron's debt: clicking the silver icon in DrawDebts runs a closure that sets
            // debt.amount = 0 on the clicking peer only (sync-lint ui-write, ISSUES #298). Sync the closure;
            // the Debt it captures is written as (restaurant, patron).
            MP.RegisterSyncWorker<Debt>(SyncDebt, typeof(Debt));
            MpCompat.RegisterLambdaDelegate(type, "DrawDebts", 1)[0].CancelIfAnyFieldNull();

            type = typeof(CompCanDineAt);
            MP.RegisterSyncMethod(type, nameof(CompCanDineAt.ToggleDining));
            MP.RegisterSyncMethod(type, nameof(CompCanDineAt.ChangeDeco));

            // Serving probe from the interface (sync-lint ui-write, ISSUES #340): the right-click work-giver menu
            // (a waiter selected, a dining patron clicked) runs WorkGiver_Serve.HasJobOnThing, which stores the
            // picked stock item in the saved order ("order.consumable = consumable // Store for JobOnThing").
            // Order.consumable is read in simulation (RestaurantOrders.AvailableOrdersForCooking via CanBeOrdered,
            // IsBeingDelivered, Toils_Dining), so the probing peer's order pointed at a different item. In MP
            // interface the probe's choice is kept aside and the order restored; JobOnThing sees the probed item
            // only while it builds the job. The ordered job carries the item as its target and JobDriver_Serve
            // stores it into the order in simulation on every peer.
            type = typeof(WorkGiver_Serve);
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, nameof(WorkGiver_Serve.HasJobOnThing)),
                prefix: new HarmonyMethod(typeof(Gastronomy), nameof(PreServeHasJob)),
                finalizer: new HarmonyMethod(typeof(Gastronomy), nameof(FinalizeServeHasJob)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, nameof(WorkGiver_Serve.JobOnThing)),
                prefix: new HarmonyMethod(typeof(Gastronomy), nameof(PreServeJobOnThing)),
                finalizer: new HarmonyMethod(typeof(Gastronomy), nameof(FinalizeServeJobOnThing)));

            // RestaurantUtility.IsRegionDangerous caches (pawn, region) -> danger until the next rare tick and every
            // waiter/patron work giver reads it in simulation. The alerts readout (Alert_RoyalNoAcceptableFood ->
            // FindDiningSpotsFor) and float-menu probes fill it from the interface at their own moment, so a peer's
            // entry could hold a danger sampled ticks earlier than the entry the other peers compute in simulation.
            // In the interface the answer comes from the cache when simulation put it there, else is computed and not stored.
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(RestaurantUtility), nameof(RestaurantUtility.IsRegionDangerous)),
                prefix: new HarmonyMethod(typeof(Gastronomy), nameof(PreIsRegionDangerous)));

            // Ensure filters always initialized
            MpCompat.harmony.Patch(AccessTools.Constructor(typeof(RestaurantMenu)),
                postfix: new HarmonyMethod(typeof(Gastronomy), nameof(PostRestaurantMenuConstructor)));
        }

        #endregion

        #region Sync Workers

        private static void SyncRestaurantController(SyncWorker sync, ref RestaurantController controller)
        {
            if (sync.isWriting)
            {
                var comp = controller.Map?.GetComponent<RestaurantsManager>();
                var index = comp?.restaurants.IndexOf(controller) ?? -1;

                sync.Write(index);
                if (index >= 0)
                    sync.Write(comp);
            }
            else
            {
                var index = sync.Read<int>();
                if (index >= 0)
                {
                    var manager = sync.Read<RestaurantsManager>();
                    if (manager.restaurants.Count > index)
                        controller = manager.restaurants[index];
                    else
                        Log.Error($"Received out-of-range store index, received={index}, count={manager.restaurants.Count}");
                }
            }
        }

        private static void SyncDebt(SyncWorker sync, ref Debt debt)
        {
            if (sync.isWriting)
            {
                var target = debt;
                var restaurant = Find.Maps
                    .Select(map => map.GetComponent<RestaurantsManager>())
                    .Where(manager => manager != null)
                    .SelectMany(manager => manager.restaurants)
                    .FirstOrDefault(r => r.Debts.AllDebts.Contains(target));

                sync.Write(restaurant != null);
                if (restaurant != null)
                {
                    sync.Write(restaurant);
                    sync.Write(debt.patron);
                }
            }
            else
            {
                if (!sync.Read<bool>())
                    return;

                var restaurant = sync.Read<RestaurantController>();
                var patron = sync.Read<Pawn>();
                if (restaurant != null && patron != null)
                    debt = restaurant.Debts.GetDebt(patron);
            }
        }

        #endregion

        #region Patches

        private static void PreFillTab(ITab_Register_Restaurant __instance, out bool __state)
        {
            if (!MP.IsInMultiplayer)
            {
                __state = false;
                return;
            }

            // Set up restaurant, as it'll cause issues if it's incorrect/missing
            __instance.restaurant = __instance.Register.GetRestaurant();
            __instance.restaurant ??= __instance.Register.GetAllRestaurants().First();

            MP.SetThingFilterContext(new RestaurantWrapper(__instance.restaurant));

            MP.WatchBegin();
            openForBusinessField.Watch(__instance.restaurant);
            allowGuestsField.Watch(__instance.restaurant);
            allowColonistsField.Watch(__instance.restaurant);
            allowPrisonersField.Watch(__instance.restaurant);
            allowSlavesField.Watch(__instance.restaurant);
            guestPricePercentageField.Watch(__instance.restaurant);

            __state = true;
        }

        private static void PostFillTab(bool __state)
        {
            if (!__state)
                return;

            MP.SetThingFilterContext(null);
            MP.WatchEnd();
        }

        private static void PreAddRestaurant(RestaurantsManager __instance, ref bool __state)
            => __state = MP.IsInMultiplayer && __instance.restaurants.Any();

        private static void PostAddRestaurant(ref bool __state, RestaurantController __result)
        {
            if (!__state || __result == null)
                return;

            __result.LinkRegister((Building_CashRegister)Find.Selector.SingleSelectedThing);

            // If the player added a restaurant, in SP it would have opened up the new one.
            // Due to us syncing it, it doesn't happen by default so this should ensure it does.
            if (MP.IsExecutingSyncCommandIssuedBySelf && Find.MainTabsRoot.OpenTab == MainButtonDefOf.Inspect)
            {
                var mainTabWindow_Inspect = (MainTabWindow_Inspect)Find.MainTabsRoot.OpenTab.TabWindow;
                var tab = mainTabWindow_Inspect.CurTabs?.OfType<ITab_Register_Restaurant>().FirstOrDefault();
                if (tab != null)
                    tab.restaurant = __result;
            }
        }

        private readonly struct ServeProbe
        {
            public readonly Order Order;
            public readonly Thing Consumable;

            public ServeProbe(Order order, Thing consumable)
            {
                Order = order;
                Consumable = consumable;
            }
        }

        // The last interface probe's pick, consumed by the JobOnThing that follows it.
        private static Order probedOrder;
        private static Thing probedConsumable;

        private static bool InInterface => MP.IsInMultiplayer && MP.InInterface;

        private static void PreServeHasJob(Pawn pawn, Thing t, out ServeProbe __state)
        {
            __state = default;
            if (!InInterface || t is not Pawn patron || pawn == null)
                return;

            var order = RestaurantUtility.WaiterGetOrderFor(pawn, patron);
            if (order != null)
                __state = new ServeProbe(order, order.consumable);
        }

        private static Exception FinalizeServeHasJob(Exception __exception, ServeProbe __state)
        {
            var order = __state.Order;
            if (order == null)
                return __exception;

            if (order.consumable != __state.Consumable)
            {
                probedOrder = order;
                probedConsumable = order.consumable;
                order.consumable = __state.Consumable;
            }
            else if (probedOrder == order)
            {
                probedOrder = null;
                probedConsumable = null;
            }

            return __exception;
        }

        private static void PreServeJobOnThing(Pawn pawn, Thing t, out ServeProbe __state)
        {
            __state = default;
            if (!InInterface || probedOrder == null || t is not Pawn patron || pawn == null)
                return;

            var order = RestaurantUtility.WaiterGetOrderFor(pawn, patron);
            if (order == null || order != probedOrder)
                return;

            __state = new ServeProbe(order, order.consumable);
            order.consumable = probedConsumable;
        }

        private static Exception FinalizeServeJobOnThing(Exception __exception, ServeProbe __state)
        {
            if (__state.Order != null)
            {
                __state.Order.consumable = __state.Consumable;
                probedOrder = null;
                probedConsumable = null;
            }

            return __exception;
        }

        private static readonly AccessTools.FieldRef<Dictionary<Pair<Pawn, Region>, bool>> dangerousRegionsCache =
            AccessTools.StaticFieldRefAccess<Dictionary<Pair<Pawn, Region>, bool>>(AccessTools.DeclaredField(typeof(RestaurantUtility), "dangerousRegionsCache"));

        private static bool PreIsRegionDangerous(Pawn pawn, Danger maxDanger, Region region, ref bool __result)
        {
            if (!InInterface)
                return true;

            region ??= pawn.GetRegion();
            if (dangerousRegionsCache().TryGetValue(new Pair<Pawn, Region>(pawn, region), out var cached))
                __result = cached;
            else
                __result = region.DangerFor(pawn) > maxDanger;
            return false;
        }

        private static bool PreSetRestaurant(object newRestaurant)
            => newRestaurant != null;

        private static void PostRestaurantMenuConstructor(RestaurantMenu __instance)
            => __instance.GetMenuFilters(out _, out _);

        #endregion

        #region Thing Filter Context

        public record RestaurantWrapper(RestaurantController Controller) : ThingFilterContext
        {
            public override ThingFilter Filter => Controller.Menu.menuFilter;
            public override ThingFilter ParentFilter => Controller.Menu.menuGlobalFilter;

            public override IEnumerable<SpecialThingFilterDef> HiddenFilters
            {
                get { yield return SpecialThingFilterDefOf.AllowFresh; }
            }

            public RestaurantController Controller { get; } = Controller;
        }

        #endregion
    }
}
