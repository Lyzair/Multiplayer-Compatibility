using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat;

/// <summary>Quartermaster by slim</summary>
/// <remarks>
/// The armor tab's "Create policy" button (MainTabWindow_BestArmor.CreateApparelPolicyFromSet) calls
/// OutfitDatabase.MakeNewOutfit, which Multiplayer syncs, then sets the new policy's label and filter on the returned
/// object. In MP the interface call is sent and returns null, so the button threw a NullReferenceException on the
/// clicking peer and every peer got an unnamed policy with the default filter. In MP the call returns a scratch
/// policy for the method to fill, and once it returns one synced call creates the policy with that label and the
/// allowed apparel on every peer.
/// </remarks>
/// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3737474260"/>
[MpCompatFor("slim.quartermaster")]
public class Quartermaster
{
    private static ApparelPolicy pendingPolicy;

    public Quartermaster(ModContentPack mod)
    {
        var method = AccessTools.DeclaredMethod("Quartermaster.MainTabWindow_BestArmor:CreateApparelPolicyFromSet");
        if (method == null)
        {
            Log.Warning("MPCompat :: Quartermaster - could not find MainTabWindow_BestArmor.CreateApparelPolicyFromSet, the create policy button stays broken in MP");
            return;
        }

        MP.RegisterSyncMethod(typeof(Quartermaster), nameof(SyncedCreatePolicy));
        MpCompat.harmony.Patch(method,
            prefix: new HarmonyMethod(typeof(Quartermaster), nameof(PreCreatePolicy)),
            transpiler: new HarmonyMethod(typeof(Quartermaster), nameof(ReplaceMakeNewOutfit)),
            finalizer: new HarmonyMethod(typeof(Quartermaster), nameof(SendCreatedPolicy)));
    }

    private static void PreCreatePolicy() => pendingPolicy = null;

    private static IEnumerable<CodeInstruction> ReplaceMakeNewOutfit(IEnumerable<CodeInstruction> instr, MethodBase original)
    {
        var makeNewOutfit = AccessTools.DeclaredMethod(typeof(OutfitDatabase), nameof(OutfitDatabase.MakeNewOutfit));
        var replacement = AccessTools.DeclaredMethod(typeof(Quartermaster), nameof(MakeNewOutfit));
        var replaced = 0;

        foreach (var ci in instr)
        {
            if (ci.Calls(makeNewOutfit))
            {
                ci.opcode = System.Reflection.Emit.OpCodes.Call;
                ci.operand = replacement;
                replaced++;
            }

            yield return ci;
        }

        if (replaced != 1)
            Log.Warning($"MPCompat :: Quartermaster - expected 1 MakeNewOutfit call in {original.FullDescription()}, replaced {replaced}");
    }

    private static ApparelPolicy MakeNewOutfit(OutfitDatabase database)
    {
        if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
            return database.MakeNewOutfit();

        pendingPolicy = new ApparelPolicy(-1, string.Empty);
        return pendingPolicy;
    }

    private static void SendCreatedPolicy(System.Exception __exception)
    {
        var policy = pendingPolicy;
        pendingPolicy = null;
        if (policy == null || __exception != null)
            return;

        SyncedCreatePolicy(policy.label, policy.filter.AllowedThingDefs.ToList());
    }

    private static void SyncedCreatePolicy(string label, List<ThingDef> allowed)
    {
        var policy = Current.Game?.outfitDatabase?.MakeNewOutfit();
        if (policy == null)
            return;

        policy.label = label;
        policy.filter.SetDisallowAll();
        foreach (var def in allowed ?? new List<ThingDef>())
            policy.filter.SetAllow(def, true);
    }
}
