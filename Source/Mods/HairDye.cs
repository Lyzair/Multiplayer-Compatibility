using System;
using System.Linq;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace Multiplayer.Compat
{
    /// <summary>Hair Dye by AUTOMATIC1111</summary>
    /// <see href="https://github.com/AUTOMATIC1111/HairDye"/>
    /// Root cause: WindowChooseHairColor.DoWindowContents (Source/WindowChooseHairColor.cs) sets
    /// `comp.hairData` with a plain field write - un-synced - the instant "Apply" is clicked, then
    /// queues a JobDriver_ChangeHairColor job via Pawn_JobTracker.TryTakeOrderedJob (which MP's core
    /// does sync generically). Result: comp.hairData only ever gets the new colors on the clicking
    /// player's own client; when the (correctly synced) job later runs on everyone, its finish toil
    /// reads comp.hairData and writes stale/null colors on every other client.
    ///
    /// Fix: read the colors the local player just picked (still valid at this exact moment, right
    /// before TryTakeOrderedJob runs) and broadcast them via our own synced method, issued
    /// immediately before the job's own (separately synced) command in the same interface tick - MP
    /// replays queued commands in issue order, so SyncHairDyeData always lands before the job it
    /// precedes, on every client.
    [MpCompatFor("automatic.hairdye")]
    public class HairDye
    {
        private static Type compType;
        private static Type hairDataType;
        private static JobDef hairDyeJobDef;

        private static AccessTools.FieldRef<object, object> compHairDataField;
        private static AccessTools.FieldRef<object, Color> hairDataColorAField;
        private static AccessTools.FieldRef<object, Color> hairDataColorBField;
        private static AccessTools.FieldRef<object, bool> hairDataGradientField;

        public HairDye(ModContentPack mod)
        {
            // HairDyeChangeHairColor is registered via DefOfHelper.EnsureInitializedInCtor in
            // HairDye's own JobDefOf static ctor, which - like DefDatabase itself - isn't
            // guaranteed populated yet at this point: [MpCompatFor] constructors run from
            // Multiplayer-Compatibility's own Mod-subclass constructor, which can run before
            // other mods' defs finish loading depending on modlist order. Defer to after the
            // startup long event, same fix as AdaptiveStorageFramework.cs.
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            compType = AccessTools.TypeByName("HairDye.ThingCompHairDye");
            hairDataType = AccessTools.TypeByName("HairDye.PawnHairData");
            hairDyeJobDef = DefDatabase<JobDef>.GetNamedSilentFail("HairDyeChangeHairColor");

            if (compType == null || hairDataType == null || hairDyeJobDef == null)
            {
                Log.Warning("MPCompat :: HairDye - could not resolve required types/defs, skipping patch");
                return;
            }

            compHairDataField = AccessTools.FieldRefAccess<object>(compType, "hairData");
            hairDataColorAField = AccessTools.FieldRefAccess<Color>(hairDataType, "colorA");
            hairDataColorBField = AccessTools.FieldRefAccess<Color>(hairDataType, "colorB");
            hairDataGradientField = AccessTools.FieldRefAccess<bool>(hairDataType, "gradientHairEnabled");

            var tryTakeOrderedJob = AccessTools.DeclaredMethod(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryTakeOrderedJob));
            MpCompat.harmony.Patch(tryTakeOrderedJob,
                prefix: new HarmonyMethod(typeof(HairDye), nameof(PreTryTakeOrderedJob)));

            // UnityEngine.Color isn't a natively-syncable type in MP (only bool/numerics/string
            // are), so colors cross the wire as hex strings.
            MP.RegisterSyncMethod(typeof(HairDye), nameof(SyncHairDyeData));
        }

        private static void PreTryTakeOrderedJob(Job job)
        {
            if (job?.def != hairDyeJobDef || !MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return;

            var dye = job.GetTarget(TargetIndex.A).Thing as ThingWithComps;
            var comp = dye?.AllComps.FirstOrDefault(c => compType.IsInstanceOfType(c));
            if (comp == null)
                return;

            var hairData = compHairDataField(comp);
            if (hairData == null)
                return;

            var colorAHex = ColorUtility.ToHtmlStringRGBA(hairDataColorAField(hairData));
            var colorBHex = ColorUtility.ToHtmlStringRGBA(hairDataColorBField(hairData));
            var gradientEnabled = hairDataGradientField(hairData);

            SyncHairDyeData(dye, colorAHex, colorBHex, gradientEnabled);
        }

        // Synced: applies the chosen colors identically on every client. Always issued (via the
        // prefix above) right before TryTakeOrderedJob's own sync command for the same job, so
        // replay order guarantees this runs first.
        private static void SyncHairDyeData(Thing dye, string colorAHex, string colorBHex, bool gradientEnabled)
        {
            var comp = (dye as ThingWithComps)?.AllComps.FirstOrDefault(c => compType.IsInstanceOfType(c));
            if (comp == null)
                return;

            var hairData = Activator.CreateInstance(hairDataType);
            ColorUtility.TryParseHtmlString("#" + colorAHex, out var colorA);
            ColorUtility.TryParseHtmlString("#" + colorBHex, out var colorB);
            hairDataColorAField(hairData) = colorA;
            hairDataColorBField(hairData) = colorB;
            hairDataGradientField(hairData) = gradientEnabled;

            compHairDataField(comp) = hairData;
        }
    }
}
