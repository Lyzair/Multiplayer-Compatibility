using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat;

/// <summary>In Memoriam by Astryl</summary>
/// <remarks>
/// A memorial tab that records every colonist, slave, prisoner and bonded animal that dies. The
/// records themselves are written from <c>Pawn.Kill</c>, which is simulation and needs nothing, but
/// the tab lets the player edit those saved records - pin them, move them between role tabs and
/// delete them - straight out of the window's draw code with no sync layer, so only the clicking
/// client's save changes.
/// <para>
/// Two of the mod's optional integrations are also gated on client-local mod settings while running
/// inside <c>Pawn.Kill</c>; see the "Settings read during Pawn.Kill" region below.
/// </para>
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3745745819"/>
[MpCompatFor("astryl.inmemoriam")]
public class InMemoriam
{
    // InMemoriam.MemoriamRecord. Records live in a list on the InMemoriamGameComp singleton and are
    // keyed by the dead pawn's thingIDNumber, so the sync worker sends that int and the reader looks
    // the record up again rather than serialising the whole record (which carries a PNG portrait).
    private static Type memoriamRecordType;
    private static AccessTools.FieldRef<object, int> pawnIdField;

    // MemoriamRecord.Pinned, watched around the card draw - see PreDrawMemoriamCard.
    private static ISyncField pinnedField;

    public InMemoriam(ModContentPack mod)
    {
        memoriamRecordType = AccessTools.TypeByName("InMemoriam.MemoriamRecord");
        var windowType = AccessTools.TypeByName("InMemoriam.MainTabWindow_InMemoriam");

        if (memoriamRecordType == null || windowType == null)
        {
            Log.Warning("MPCompat :: In Memoriam - could not find MemoriamRecord or MainTabWindow_InMemoriam, skipping the memorial tab patches");
            return;
        }

        var pawnIdFieldInfo = AccessTools.Field(memoriamRecordType, "PawnId");

        if (pawnIdFieldInfo == null)
        {
            Log.Warning("MPCompat :: In Memoriam - could not find MemoriamRecord:PawnId, skipping the memorial tab patches");
            return;
        }

        pawnIdField = AccessTools.FieldRefAccess<int>(memoriamRecordType, pawnIdFieldInfo.Name);
        MP.RegisterSyncWorker<IExposable>(SyncMemoriamRecord, memoriamRecordType);

        #region Record edits made from the tab

        // Both of these are Actions handed to another API from inside the tab's draw code, so they
        // run a frame or more after the click and cannot be reached any other way than by ordinal.
        //
        // DrawMemoriamCard ordinal 0 = the Dialog_MessageBox.CreateConfirmation callback behind the
        // trash badge; it removes the record from the game component's list and drops the matching
        // Days Matter remembrance day. It is the only lambda the method has.
        //
        // ShowMoveToMenu ordinal 0 = the FloatMenuOption action that reassigns MemoriamRecord.Role
        // (colonist / slave / prisoner / animal). Also the only lambda in its method, and it is
        // reached from both the card's right-click menu and the detail dialog's role chip, so
        // syncing it covers both entry points.
        var drawCardMethod = AccessTools.Method(windowType, "DrawMemoriamCard");
        var moveToMenuMethod = AccessTools.Method(windowType, "ShowMoveToMenu");

        if (drawCardMethod != null)
            MpCompat.RegisterLambdaDelegate(windowType, "DrawMemoriamCard", 0);
        else
            Log.Warning("MPCompat :: In Memoriam - could not find MainTabWindow_InMemoriam:DrawMemoriamCard, skipping the record deletion and the pin toggle");

        if (moveToMenuMethod != null)
            MpCompat.RegisterLambdaDelegate(windowType, "ShowMoveToMenu", 0);
        else
            Log.Warning("MPCompat :: In Memoriam - could not find MainTabWindow_InMemoriam:ShowMoveToMenu, skipping the role reassignment");

        // The pin badge flips MemoriamRecord.Pinned inline in DrawMemoriamCard - there is no method
        // to sync, so it is watched as a field instead. Pinned is saved and it is the primary sort
        // key of the tab, so an unsynced toggle leaves the clients' saves disagreeing.
        pinnedField = MP.RegisterSyncField(memoriamRecordType, "Pinned");

        #endregion

        LongEventHandler.ExecuteWhenFinished(() => LatePatch(drawCardMethod));
    }

    private static void LatePatch(MethodInfo drawCardMethod)
    {
        if (drawCardMethod != null)
        {
            MpCompat.harmony.Patch(drawCardMethod,
                prefix: new HarmonyMethod(typeof(InMemoriam), nameof(PreDrawMemoriamCard)),
                // A finalizer rather than a postfix: the card draw touches a lot of optional record
                // data, and a watch left open by an exception would swallow the next card's writes.
                finalizer: new HarmonyMethod(typeof(InMemoriam), nameof(PostDrawMemoriamCard)));
        }

        #region Settings read during Pawn.Kill

        // InMemoriamGameComp.RecordDeath runs from a Pawn.Kill postfix and calls into the mod's
        // partner-mod shims while it builds the record. Those shims read InMemoriamMod.Settings -
        // client-local mod settings, not part of the save - to decide whether to act, so two players
        // with different settings produce different results on the same tick. The settings live in a
        // public static field with no accessor to patch, so the two shims whose result reaches game
        // state are neutralised at their own entry points instead.

        // EpitaphCompat.GenerateInscription invokes Epitaph's own InscriptionTextGenerator. That is
        // a third-party text generator called from inside Pawn.Kill: if it touches Rand at all, a
        // client that has the toggle off consumes a different amount of RNG on that tick than one
        // that has it on, which desyncs everything that follows. Returning null in multiplayer makes
        // every client take the same path; the eulogy simply does not close on an Epitaph line.
        PatchToReturnNullInMp("InMemoriam.EpitaphCompat:GenerateInscription");

        // DaysMatterCompat.AddMemorialDay appends a recurring remembrance day to Days Matter's own
        // WorldComponent, which is saved world state that Days Matter then drives colony events
        // from. Enabled is the private gate the add and remove paths share, so forcing it false in
        // multiplayer keeps that foreign world state identical everywhere. Remove works off its own
        // presence flag, so deleting a memorial still cleans up a day created in singleplayer.
        var daysMatterEnabled = AccessTools.PropertyGetter(
            AccessTools.TypeByName("InMemoriam.DaysMatterCompat"), "Enabled");

        if (daysMatterEnabled != null)
        {
            MpCompat.harmony.Patch(daysMatterEnabled,
                prefix: new HarmonyMethod(typeof(InMemoriam), nameof(DisableInMpPrefix)));
        }
        else
        {
            Log.Warning("MPCompat :: In Memoriam - could not find DaysMatterCompat:Enabled, skipping the remembrance day patch");
        }

        // KarmaCompat.GetTier and ChroniclesCompat.GetEpithet are gated on settings the same way,
        // but both are pure reads that only colour the eulogy text. They are deliberately left
        // alone: the worst they cause is a saved eulogy string that reads differently per client,
        // and disabling them would cost the feature for no determinism gain.

        // Portrait capture is likewise left alone. MemoriamRecord.PortraitPng is saved and it is
        // written from UIRoot.UIRootOnGUI (Patch_UIRoot_OnGUI -> ProcessPendingPortraits /
        // RefreshLivePortraits, the latter paced off Time.realtimeSinceStartup), so the bytes differ
        // per client. Nothing in the simulation ever reads them back - only the tab's texture
        // decode does - so this cannot desync, and suppressing it would remove the mod's portraits
        // from multiplayer entirely.

        #endregion
    }

    /// <summary>
    /// Harmony-patches a string-returning method to return null in multiplayer.
    /// </summary>
    private static void PatchToReturnNullInMp(string methodName)
    {
        var method = AccessTools.Method(methodName);

        if (method == null)
        {
            Log.Warning($"MPCompat :: In Memoriam - could not find {methodName}, skipping");
            return;
        }

        MpCompat.harmony.Patch(method,
            prefix: new HarmonyMethod(typeof(InMemoriam), nameof(ReturnNullInMpPrefix)));
    }

    private static bool ReturnNullInMpPrefix(ref string __result)
    {
        if (!MP.IsInMultiplayer)
            return true;

        __result = null;
        return false;
    }

    private static bool DisableInMpPrefix(ref bool __result)
    {
        if (!MP.IsInMultiplayer)
            return true;

        __result = false;
        return false;
    }

    // DrawMemoriamCard(Rect card, MemoriamRecord rec) - the record type cannot be named at compile
    // time, so the arguments are taken boxed.
    private static void PreDrawMemoriamCard(object[] __args)
    {
        if (!MP.IsInMultiplayer)
            return;

        MP.WatchBegin();
        pinnedField.Watch(__args[1]);
    }

    private static void PostDrawMemoriamCard()
    {
        if (!MP.IsInMultiplayer)
            return;

        MP.WatchEnd();
    }

    private static void SyncMemoriamRecord(SyncWorker sync, ref IExposable record)
    {
        if (sync.isWriting)
        {
            sync.Write(pawnIdField(record));
        }
        else
        {
            var pawnId = sync.Read<int>();
            var memoriam = MemoriamList();

            if (memoriam != null)
                record = memoriam.FirstOrDefault(r => pawnIdField(r) == pawnId);
        }
    }

    // InMemoriamGameComp is a singleton GameComponent holding the record list; both are resolved by
    // reflection so the mod never has to be referenced.
    private static IExposable[] MemoriamList()
    {
        var gameComp = Current.Game?.components?
            .FirstOrDefault(c => c.GetType().Name == "InMemoriamGameComp");

        if (gameComp == null)
            return null;

        var list = AccessTools.Field(gameComp.GetType(), "Memoriam")?.GetValue(gameComp);

        return list is System.Collections.IEnumerable records
            ? records.Cast<IExposable>().ToArray()
            : null;
    }
}
