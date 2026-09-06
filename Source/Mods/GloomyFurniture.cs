using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    // Gloomylynx's Furniture (Solaris.FurnitureBase)
    //
    // Building_GloomyWardrobe.GetGizmos (1.6/Source/GloomyWardrobe.cs) yields an
    // "Auto-wear from wardrobe" Command_Toggle whose toggleAction flips
    // `allowAutoWearFromWardrobe` directly (Scribe-saved) and calls
    // `MapHeld.listerHaulables.RecalculateAllInHaulSource(this)`. The field backs
    // `IApparelSource.ApparelSourceEnabled`, which the mod's auto-wear job logic reads to
    // decide whether pawns can pull apparel from this wardrobe - gameplay-affecting, not
    // cosmetic. No MP.RegisterSyncMethod anywhere in the mod.
    //
    // The toggleAction lambda references only instance state (this.allowAutoWearFromWardrobe,
    // this.MapHeld) - no captured locals - compiles as a private instance method with no
    // display class. The object initializer's non-mutating `isActive` lambda is ordinal 0;
    // toggleAction is ordinal 1.
    [MpCompatFor("Solaris.FurnitureBase")]
    public class GloomyFurniture
    {
        public GloomyFurniture(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("Gloomylynx.Building_GloomyWardrobe");
            if (type == null)
            {
                Log.Warning("MPCompat :: GloomyFurniture - could not find type Gloomylynx.Building_GloomyWardrobe, skipping");
                return;
            }

            MpCompat.RegisterLambdaMethod(type, "GetGizmos", 1);
        }
    }
}
