using System;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Quality Builder by Hatti</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=754637870"/>
    [MpCompatFor("hatti.qualitybuilder")]
    class QualityBuilder
    {
        static Type designatorType;
        static FieldInfo curQualityCatField;
        static Func<Map, int> getBestConstructorSkill;

        public QualityBuilder(ModContentPack mod)
        {
            Type builderCompType = AccessTools.TypeByName("QualityBuilder.CompQualityBuilder");
            Type toggleCommandType = AccessTools.TypeByName("QualityBuilder.CompQualityBuilder+ToggleCommand");
            designatorType = AccessTools.TypeByName("QualityBuilder._Designator_SkilledBuilder");
            curQualityCatField = AccessTools.Field(designatorType, "curQualityCat");

            MP.RegisterSyncMethod(builderCompType, "ToggleSkilled");

            // ToggleCommand.RightClickFloatMenuOptions declares two lambdas, and the one to
            // sync is ordinal 1, not 0. Ordinal 0 is the predicate passed to
            // SelectedObjects.FindAll(o => typeof(ThingWithComps).IsAssignableFrom(o.GetType())):
            // it captures nothing, so the compiler puts it on the shared <>c cache, and
            // syncing it threw a NullReferenceException on o.GetType() as soon as a command
            // was replayed. Ordinal 1 is the action handed to getFloatingOptions, which closes
            // over the "selected" local, so the compiler emits it into a numbered
            // <>c__DisplayClassN and RegisterLambdaDelegate serializes that captured selection
            // instead of losing it when the target is reconstructed on other clients.
            MpCompat.RegisterLambdaDelegate(toggleCommandType, "RightClickFloatMenuOptions", MethodType.Getter, 1)[0]
                .SetContext(SyncContext.MapSelected)
                .CancelIfNoSelectedMapObjects();

            // _Designator_SkilledBuilder.RightClickFloatMenuOptions's lambda only assigns
            // the instance field curQualityCat (captures `this`, no locals), so the
            // compiler emits it as a plain instance method directly on the designator type
            // rather than a closure class - hence no "+<>c" nesting to look up either.
            // Sync it as a normal method against a reconstructed designator instance
            // carrying that field (see SyncDesignator).
            MP.RegisterSyncWorker<Designator>(SyncDesignator, designatorType);
            MpCompat.RegisterLambdaMethod(designatorType, "RightClickFloatMenuOptions", MethodType.Getter, 0);

            // QualityBuilderModSettings.getBestConstructionSkillCached caches the colony's best
            // Construction skill behind a Stopwatch (refresh after 10 s of wall-clock time). The
            // cached value decides in the FinishFrame work giver postfix
            // (_WorkGiver_ConstructFinishFrames.isPawnGoodEnoughToBuild) whether a pawn may build
            // a quality-designated frame and whether the current builder gets kicked off it, so
            // peers refreshing at different ticks hand out different jobs. In MP the cache is
            // bypassed and the value computed from the map each call (a loop over the faction's
            // pawns); outside MP the original keeps its cache.
            var settingsType = AccessTools.TypeByName("QualityBuilder.QualityBuilderModSettings");
            var bestSkill = AccessTools.DeclaredMethod("QualityBuilder.QualityBuilder:getBestConstructorSkill", new[] { typeof(Map) });
            var cached = AccessTools.DeclaredMethod(settingsType, "getBestConstructionSkillCached", new[] { typeof(Map) });
            if (bestSkill == null || cached == null)
            {
                Log.Warning("MPCompat :: QualityBuilder - could not find getBestConstructorSkill/getBestConstructionSkillCached, the best-builder cache stays wall-clock driven");
                return;
            }

            getBestConstructorSkill = AccessTools.MethodDelegate<Func<Map, int>>(bestSkill);
            MpCompat.harmony.Patch(cached, prefix: new HarmonyMethod(typeof(QualityBuilder), nameof(PreGetBestConstructionSkillCached)));
        }

        static bool PreGetBestConstructionSkillCached(Map map, ref int __result)
        {
            if (!MP.IsInMultiplayer || map == null)
                return true;

            __result = getBestConstructorSkill(map);
            return false;
        }

        static void SyncDesignator(SyncWorker sync, ref Designator designator)
        {
            if (sync.isWriting)
            {
                var cat = (QualityCategory?) curQualityCatField.GetValue(designator);
                sync.Write(cat.HasValue);
                if (cat.HasValue)
                    sync.Write((byte) cat.Value);
            }
            else
            {
                designator = (Designator) Activator.CreateInstance(designatorType);
                if (sync.Read<bool>())
                    curQualityCatField.SetValue(designator, (QualityCategory) sync.Read<byte>());
            }
        }
    }
}
