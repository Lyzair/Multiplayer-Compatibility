using System;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Last Wish by Funstab</summary>
/// <remarks>
/// When a colonist would die the mod holds the death with a hediff and offers a farewell ritual
/// through a choice letter. The ritual itself goes through vanilla's Precept_Ritual, which
/// Multiplayer already drives as a session, but the letter's "let them go" option and the
/// on-demand precept creation behind the "grant it" option both mutate saved state straight out of
/// the letter's draw call.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3783799395"/>
[MpCompatFor("funstab.lastwish")]
public class LastWish
{
    #region Fields

    private static Type gameComponentType;
    private static FastInvokeHandler gameComponentCurrentGetter;
    private static FastInvokeHandler eventForMethod;
    private static AccessTools.FieldRef<object, Pawn> eventPawnField;

    #endregion

    #region Main patch

    public LastWish(ModContentPack mod)
    {
        gameComponentType = AccessTools.TypeByName("LastWish.LastWishGameComponent");
        var eventType = AccessTools.TypeByName("LastWish.LastWishEvent");

        if (gameComponentType == null || eventType == null)
        {
            Log.Warning("MPCompat :: Last Wish - could not find type LastWish.LastWishGameComponent or LastWish.LastWishEvent, skipping");
            return;
        }

        var currentGetter = AccessTools.DeclaredPropertyGetter(gameComponentType, "Current");
        var eventFor = AccessTools.DeclaredMethod(gameComponentType, "EventFor", new[] { typeof(Pawn) });
        var pawnField = AccessTools.DeclaredField(eventType, "pawn");

        if (currentGetter == null || eventFor == null || pawnField == null)
        {
            Log.Warning("MPCompat :: Last Wish - could not find LastWishGameComponent:Current, :EventFor or LastWishEvent:pawn, skipping");
            return;
        }

        gameComponentCurrentGetter = MethodInvoker.GetHandler(currentGetter);
        eventForMethod = MethodInvoker.GetHandler(eventFor);
        eventPawnField = AccessTools.FieldRefAccess<Pawn>(eventType, "pawn");

        // LastWishEvent is IExposable and lives in the game component's saved list, but it is not
        // ILoadReferenceable, so MP cannot serialise a reference to one. It is keyed by the dying
        // pawn - the component's own EventFor(pawn) lookup is how every other caller finds it, and
        // there is at most one unresolved event per pawn - so the pawn is what goes over the wire.
        MP.RegisterSyncWorker<object>(SyncLastWishEvent, eventType);

        SyncDecline();
        BlockInterfacePreceptCreation();
    }

    #endregion

    #region Declining the wish

    // The "let them go" option on LastWishLetter calls LastWishGameComponent:Decline from the
    // letter's DiaOption action, which runs while the letter window is being drawn. Decline routes
    // into Resolve, which removes the hold hediff, kills the pawn, applies the memory thoughts to
    // everyone who took part and sends the result letter. Unsynced, the colonist dies on the
    // clicking player's client and keeps standing on everyone else's.
    //
    // Resolve itself is not registered: the game component's tick calls it for the grace-period and
    // hard-expiry timeouts, so syncing it would have every client send the same command.
    private static void SyncDecline()
    {
        var method = AccessTools.DeclaredMethod(gameComponentType, "Decline");
        if (method == null)
        {
            Log.Warning("MPCompat :: Last Wish - could not find method LastWish.LastWishGameComponent:Decline, skipping");
            return;
        }

        MP.RegisterSyncMethod(method);
    }

    private static void SyncLastWishEvent(SyncWorker sync, ref object lastWishEvent)
    {
        if (sync.isWriting)
        {
            sync.Write(lastWishEvent == null ? null : eventPawnField(lastWishEvent));
        }
        else
        {
            var pawn = sync.Read<Pawn>();
            if (pawn == null)
                return;

            var component = gameComponentCurrentGetter(null);
            if (component != null)
                lastWishEvent = eventForMethod(component, pawn);
        }
    }

    #endregion

    #region Precept creation

    // EnsurePrecepts walks every ideoligion and adds the mod's ritual precept to any that lacks it.
    // It is called once from the game component's FinalizeInit, which happens on every client during
    // load and is therefore consistent - but it is called a second time from OpenCeremonyWindow,
    // which is the "grant the wish" option on the letter. For an ideoligion that appeared after the
    // game was loaded that second call is the one that does the work, and it does it on the clicking
    // client alone: PreceptMaker.MakePrecept takes an id from Find.UniqueIDsManager and names the
    // ritual off Rand, so it desyncs the id counter and the world RNG on top of leaving the other
    // clients without the precept.
    //
    // Blocking the interface-side call rather than syncing it keeps the load-time pass - the only
    // one that is guaranteed to run identically everywhere - and costs nothing but a delay: a
    // brand-new ideoligion gets the precept on the next load, and until then the letter's grant
    // option reports the ritual as unavailable instead of silently diverging the save.
    private static void BlockInterfacePreceptCreation()
    {
        var method = AccessTools.DeclaredMethod(gameComponentType, "EnsurePrecepts");
        if (method == null)
        {
            Log.Warning("MPCompat :: Last Wish - could not find method LastWish.LastWishGameComponent:EnsurePrecepts, skipping");
            return;
        }

        MpCompat.harmony.Patch(method,
            prefix: new HarmonyMethod(typeof(LastWish), nameof(CancelPreceptCreationInInterface)));
    }

    private static bool CancelPreceptCreationInInterface() => !MP.IsInMultiplayer || !MP.InInterface;

    #endregion

    // Knowingly left alone:
    //
    // Mod settings. LastWishSettings is read during simulation, not only in the settings window:
    // graceHours and ceremonyHours set the event's deadline and expiry ticks in the LastWishEvent
    // constructor, minDaysBetween and the eligibility flags (requireBed, requireCalm, allowSlaves,
    // requireIntactBrain, requireHeart) gate LastWishGameComponent:TryStart, which runs from a
    // postfix on Pawn_HealthTracker.ShouldBeDead, and declineCountsAsFailure decides which outcome a
    // decline resolves to. Two players with different settings therefore hold different deaths and
    // draw a different number of Rand values from the wish picker. The settings are not part of the
    // save and there is no single entry point to sync, so they have to match on every client.
    //
    // SendOfferLetter calls Find.TickManager.Pause() directly when the pauseOnLetter setting is on.
    // Multiplayer routes vanilla's letter pause through its own time votes by transpiling
    // LetterStack.ReceiveLetter, and does not cover a mod calling Pause itself, so this pauses the
    // local client's view only. That is a per-client view effect rather than divergent game state,
    // and neutralising it would remove the feature under MP, so it is left as it is.
}
