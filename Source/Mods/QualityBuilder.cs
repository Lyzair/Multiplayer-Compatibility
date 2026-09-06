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

        public QualityBuilder(ModContentPack mod)
        {
            Type builderCompType = AccessTools.TypeByName("QualityBuilder.CompQualityBuilder");
            Type toggleCommandType = AccessTools.TypeByName("QualityBuilder.CompQualityBuilder+ToggleCommand");
            designatorType = AccessTools.TypeByName("QualityBuilder._Designator_SkilledBuilder");
            curQualityCatField = AccessTools.Field(designatorType, "curQualityCat");

            MP.RegisterSyncMethod(builderCompType, "ToggleSkilled");

            // ToggleCommand.RightClickFloatMenuOptions's lambda closes over a "selected"
            // local (List<object> built from Find.Selector.SelectedObjects), so the
            // compiler emits it into a numbered <>c__DisplayClassN, not the shared
            // non-capturing <>c cache the old TypeByName("...+<>c") lookup assumed.
            // MpMethodUtil finds it by ordinal (robust to that number shifting between
            // builds) and RegisterLambdaDelegate syncs it as a delegate, so the captured
            // selection is serialized instead of lost when the target is reconstructed on
            // other clients.
            MpCompat.RegisterLambdaDelegate(toggleCommandType, "RightClickFloatMenuOptions", MethodType.Getter, 0)[0]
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
