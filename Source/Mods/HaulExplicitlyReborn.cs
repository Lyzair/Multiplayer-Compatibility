using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using HarmonyLib;
using Multiplayer.API;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Haul Explicitly Reborn by likeafox, Keahuy</summary>
/// <see href="https://github.com/Keahuy/HaulExplicitlyReborn"/>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3556245703"/>
[MpCompatFor("likeafox.haulexplicitly")]
public class HaulExplicitlyReborn
{
    private static FieldInfo designatorDataField;
    private static ConstructorInfo dataConstructor;
    private static FieldInfo dataCursorField;
    private static FieldInfo dataInventoryField;
    private static MethodInfo dataItemsGetter;
    private static AccessTools.FieldRef<object, int> recordPlayerSetQuantityField;

    private static Type cancelCommandType;
    private static AccessTools.FieldRef<object, Thing> cancelCommandThingField;
    private static Type autoForbidCommandType;
    private static AccessTools.FieldRef<object, Thing> autoForbidCommandThingField;

    public HaulExplicitlyReborn(ModContentPack mod)
    {
        var designatorType = AccessTools.TypeByName("HaulExplicitly.Gizmo.Designator_HaulExplicitly");
        var dataType = AccessTools.TypeByName("HaulExplicitly.Data_DesignatorHaulExplicitly");
        var recordType = AccessTools.TypeByName("HaulExplicitly.InventoryRecord_DesignatorHaulExplicitly");

        if (designatorType == null || dataType == null || recordType == null)
        {
            Log.Warning("MPCompat :: Haul Explicitly Reborn - could not find the designator/payload types, skipping");
            return;
        }

        designatorDataField = AccessTools.DeclaredField(designatorType, "data");
        dataConstructor = AccessTools.DeclaredConstructor(dataType, new[] { typeof(IEnumerable<object>) });
        dataCursorField = AccessTools.DeclaredField(dataType, "cursor");
        dataInventoryField = AccessTools.DeclaredField(dataType, "inventory");
        dataItemsGetter = AccessTools.DeclaredPropertyGetter(dataType, "Items");
        recordPlayerSetQuantityField = AccessTools.FieldRefAccess<object, int>(AccessTools.DeclaredField(recordType, "_playerSetQuantity"));

        MP.RegisterSyncWorker<Designator>(SyncHaulExplicitlyDesignator, designatorType, shouldConstruct: true);

        MpCompat.harmony.Patch(AccessTools.DeclaredMethod(dataType, "TryMakeDestinations"),
            prefix: new HarmonyMethod(typeof(HaulExplicitlyReborn), nameof(PreTryMakeDestinations)));

        cancelCommandType = AccessTools.TypeByName("HaulExplicitly.Gizmo.Command_Cancel_HaulExplicitly");
        if (cancelCommandType != null)
        {
            cancelCommandThingField = AccessTools.FieldRefAccess<Thing>(cancelCommandType, "thing");
            MP.RegisterSyncMethod(AccessTools.DeclaredMethod(cancelCommandType, nameof(Command.ProcessInput)));
            MP.RegisterSyncWorker<Command>(SyncCancelCommand, cancelCommandType);
        }

        autoForbidCommandType = AccessTools.TypeByName("HaulExplicitly.Gizmo.Command_AutoForbiddenAfterHaulExplicitly");
        if (autoForbidCommandType != null)
        {
            autoForbidCommandThingField = AccessTools.FieldRefAccess<Thing>(autoForbidCommandType, "thing");
            MP.RegisterSyncMethod(AccessTools.DeclaredMethod(autoForbidCommandType, nameof(Command.ProcessInput)));
            MP.RegisterSyncWorker<Command>(SyncAutoForbidCommand, autoForbidCommandType);
        }
    }

    private static void SyncHaulExplicitlyDesignator(SyncWorker sync, ref Designator designator)
    {
        if (sync.isWriting)
        {
            var data = designatorDataField.GetValue(null);
            sync.Write(data != null);
            if (data == null)
                return;

            sync.Write(((IEnumerable)dataItemsGetter.Invoke(data, Array.Empty<object>())).Cast<Thing>().ToList());

            var cursor = (Vector3)dataCursorField.GetValue(data);
            sync.Write(cursor.x);
            sync.Write(cursor.y);
            sync.Write(cursor.z);

            var inventory = (IList)dataInventoryField.GetValue(data);
            sync.Write(inventory.Count);
            foreach (var record in inventory)
                sync.Write(recordPlayerSetQuantityField(record));
        }
        else
        {
            if (!sync.Read<bool>())
            {
                designatorDataField.SetValue(null, null);
                return;
            }

            var items = sync.Read<List<Thing>>();
            var cursor = new Vector3(sync.Read<float>(), sync.Read<float>(), sync.Read<float>());

            var quantities = new int[sync.Read<int>()];
            for (var i = 0; i < quantities.Length; i++)
                quantities[i] = sync.Read<int>();

            var data = dataConstructor.Invoke(new object[] { items });
            dataCursorField.SetValue(data, cursor);

            var inventory = (IList)dataInventoryField.GetValue(data);
            for (var i = 0; i < inventory.Count && i < quantities.Length; i++)
                recordPlayerSetQuantityField(inventory[i]) = quantities[i];

            designatorDataField.SetValue(null, data);
        }
    }

    private static void PreTryMakeDestinations(object __instance, ref Vector3 __0)
    {
        if (MP.IsInMultiplayer && MP.IsExecutingSyncCommand)
            __0 = (Vector3)dataCursorField.GetValue(__instance);
    }

    private static void SyncCancelCommand(SyncWorker sync, ref Command command)
    {
        if (sync.isWriting)
        {
            sync.Write(cancelCommandThingField(command));
        }
        else
        {
            command = (Command)FormatterServices.GetUninitializedObject(cancelCommandType);
            cancelCommandThingField(command) = sync.Read<Thing>();
        }
    }

    private static void SyncAutoForbidCommand(SyncWorker sync, ref Command command)
    {
        if (sync.isWriting)
        {
            sync.Write(autoForbidCommandThingField(command));
        }
        else
        {
            command = (Command)FormatterServices.GetUninitializedObject(autoForbidCommandType);
            autoForbidCommandThingField(command) = sync.Read<Thing>();
        }
    }
}
