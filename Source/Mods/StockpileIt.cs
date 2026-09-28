using HarmonyLib;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Stockpile It! by sk</summary>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3782632915"/>
[MpCompatFor("sk.stockpileit")]
public class StockpileIt
{
    public StockpileIt(ModContentPack mod)
    {
        var type = AccessTools.TypeByName("Stockpile_It_.StorageMenuUtility");
        if (type == null)
        {
            Log.Warning("MPCompat :: Stockpile It - could not find type Stockpile_It_.StorageMenuUtility, skipping");
            return;
        }

        // "Add to storage" float menu options write the chosen storage's filter directly.
        // CreateAddToStorageOption: ordinal 0 allows one def (display class fields settings, itemDef).
        MpCompat.RegisterLambdaDelegate(type, "CreateAddToStorageOption", ["settings", "CS$<>8__locals1/itemDef"], 0);
        // CreateAddSelectedItemsToStorageOption: ordinal 0 is the <>c def selector, 1 the pending-def
        // predicate, 2 the action allowing every pending def. parentSettings is left out: the defs were
        // already filtered against it, and the action treats a null parent as accepting.
        MpCompat.RegisterLambdaDelegate(type, "CreateAddSelectedItemsToStorageOption", ["settings", "pendingDefs"], 2);
    }
}
