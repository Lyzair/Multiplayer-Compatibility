using System.Linq;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    // Asimov (Neronix17.Asimov)
    //
    // Root cause 1: Building_ChargepackCharger.GetGizmos() (in
    // 1.6/Source/Asimov/Buildings/Building_ChargepackCharger.cs, around line
    // 223-230) yields a "Begin Processing Early" Command_Action whose action is an inline
    // `delegate { processManualStart = true; }`. `processManualStart` is a Scribe_Values-saved
    // field (line 129) read every tick by State_AwaitingInput() (line 177-183) to decide whether
    // to transition processState (also Scribe-saved) from AwaitingInput to Working - i.e. clicking
    // this button starts item processing. Only the clicking client's charger transitions state;
    // every other client's processState/processTick diverges from then on.
    //
    // The lambda captures nothing but `this` (processManualStart is an instance field) so it
    // compiles to a plain private instance method with no closure class - same shape as
    // Drawbridges.cs/OutlandGenetics.cs.
    //
    // Root cause 2: the automaton assembler's ITab_AutoCrafter (1.6/Source/Asimov/UI/ITab_AutoCrafter.cs)
    // writes Comp_AutoCrafter straight from the UI, and CompTick reads all of it:
    //  - the recipe float menu option sets curRecipe, repeatTarget and calls ResetWorkTick (line 50-58);
    //  - the delete button calls Comp_AutoCrafter.CancelRecipe (line 110), which also drops the ingredients;
    //  - Utility_AutoProducerCard.DoConfigInterface (Utilities/AutoCrafterUtil.cs line 72-120): the
    //    +/- buttons edit repeatMode/repeatCount/repeatTarget, and its repeat-mode button opens
    //    DrawRepeatModeConfig, whose four float menu lambdas set repeatMode (and repeatTarget).
    // (The commented-out repeat button in the tab is dead code.)
    [MpCompatFor("Neronix17.Asimov")]
    public class Asimov
    {
        private static AccessTools.FieldRef<object, Def> recipeLambdaRecipe;
        private static AccessTools.FieldRef<object, object> recipeLambdaOuter;
        private static AccessTools.FieldRef<object, ITab> recipeLambdaTab;
        private static System.Type autoCrafterCompType;
        private static System.Type recipeDefType;
        private static AccessTools.FieldRef<object, Def> curRecipeField;
        private static AccessTools.FieldRef<object, int> repeatTargetField;
        private static FastInvokeHandler resetWorkTick;
        private static ISyncField[] repeatFields;

        public Asimov(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(Init);
        }

        private static void Init()
        {
            var type = AccessTools.TypeByName("Asimov.Building_ChargepackCharger");
            if (type == null)
            {
                Log.Warning("MPCompat :: Asimov - could not find type Asimov.Building_ChargepackCharger, skipping");
            }
            else
            {
                // Sole action lambda in GetGizmos - not confirmed against the built DLL via monodis
                // (not attempted here, following the same reasoning-from-capture-rules fallback used
                // for Worldbuilder.cs), but there is only one lambda declared in this method so ordinal
                // 0 is unambiguous regardless of compiled shape.
                MpCompat.RegisterLambdaMethod(type, "GetGizmos", 0);
            }

            // Comp_Hibernation.CompGetGizmosExtra: the "auto hibernate" toggle flips the saved `autoHibernate`
            // that the hibernation think node reads in simulation, on the clicking peer only. The go-hibernate
            // button (0) only starts an ordered job (synced already), isActive (1) is a getter.
            if (AccessTools.TypeByName("Asimov.Comp_Hibernation") != null)
                MpCompat.RegisterLambdaMethod("Asimov.Comp_Hibernation", "CompGetGizmosExtra", 2);
            else
                Log.Warning("MPCompat :: Asimov - could not find type Asimov.Comp_Hibernation, the auto hibernate toggle stays unsynced");

            InitAutoCrafter();
            InitSkinColours();
        }

        // Comp_Automaton.skinFirst/skinSecond (saved) are rolled lazily by the automaton render nodes'
        // GraphicFor on the first draw (PawnRenderNode_Automaton{Head,Body,AnimalBody}: GetSkinColor is
        // skinColorPairs.RandomElementByWeight, then resolved = true). That draw is the interface of whichever
        // peer renders the pawn first, so every peer rolled its own colours from its own interface Rand (sync-lint
        // proof ui-state). In MP the roll is seeded by the pawn's id inside its own Rand state, so every peer gets
        // the same colours whichever side draws first.
        // The recolour gizmo's Popup_ColourPicker applies its colour through Comp_RecolourablePawn.SetSkinColor on
        // the clicking peer only; it is a synced call now (Color has a sync worker).
        private static void InitSkinColours()
        {
            foreach (var typeName in new[]
                     {
                         "Asimov.PawnRenderNode_AutomatonHead",
                         "Asimov.PawnRenderNode_AutomatonBody",
                         "Asimov.PawnRenderNode_AutomatonAnimalBody",
                     })
            {
                var method = AccessTools.DeclaredMethod(AccessTools.TypeByName(typeName), "GraphicFor", [typeof(Pawn)]);
                if (method == null)
                {
                    Log.Warning($"MPCompat :: Asimov - could not find {typeName}:GraphicFor, automaton skin colours are rolled per peer");
                    continue;
                }

                MpCompat.harmony.Patch(method,
                    prefix: new HarmonyMethod(typeof(Asimov), nameof(PreGraphicFor)),
                    finalizer: new HarmonyMethod(typeof(Asimov), nameof(FinalizeGraphicFor)));
            }

            var setSkinColor = AccessTools.DeclaredMethod("Asimov.Comp_RecolourablePawn:SetSkinColor");
            if (setSkinColor == null)
                Log.Warning("MPCompat :: Asimov - could not find Comp_RecolourablePawn:SetSkinColor, recolouring an automaton is not synced");
            else
                MP.RegisterSyncMethod(setSkinColor);
        }

        private static void PreGraphicFor(Pawn pawn, ref bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || pawn == null)
                return;
            Rand.PushState(Gen.HashCombineInt(pawn.thingIDNumber, 0x4153494D));
            __state = true;
        }

        private static void FinalizeGraphicFor(bool __state)
        {
            if (__state)
                Rand.PopState();
        }

        private static void InitAutoCrafter()
        {
            autoCrafterCompType = AccessTools.TypeByName("Asimov.Comp_AutoCrafter");
            var tabType = AccessTools.TypeByName("Asimov.ITab_AutoCrafter");
            var cardType = AccessTools.TypeByName("Asimov.Utility_AutoProducerCard");
            if (autoCrafterCompType == null || tabType == null || cardType == null)
            {
                Log.Warning("MPCompat :: Asimov - could not find Comp_AutoCrafter/ITab_AutoCrafter/Utility_AutoProducerCard, the auto crafter tab will not be synced");
                return;
            }

            recipeDefType = AccessTools.TypeByName("Asimov.AutomatonRecipeDef");
            curRecipeField = AccessTools.FieldRefAccess<Def>(autoCrafterCompType, "curRecipe");
            repeatTargetField = AccessTools.FieldRefAccess<int>(autoCrafterCompType, "repeatTarget");
            resetWorkTick = MethodInvoker.GetHandler(AccessTools.DeclaredMethod(autoCrafterCompType, "ResetWorkTick"));

            // Recipe option: <FillTab>b__2, in the display class holding `recipe` and the outer closure
            // (which holds the tab). The tab itself has no sync worker, so the option is redirected to a
            // synced method taking the comp and the recipe.
            MP.RegisterSyncMethod(typeof(Asimov), nameof(SyncedSetRecipe));
            var recipeLambda = MpMethodUtil.GetLambda(tabType, "FillTab", MethodType.Normal, null, 2);
            var closureType = recipeLambda.DeclaringType;
            recipeLambdaRecipe = AccessTools.FieldRefAccess<Def>(closureType, "recipe");
            var outerField = AccessTools.DeclaredField(closureType, "CS$<>8__locals1");
            recipeLambdaOuter = AccessTools.FieldRefAccess<object>(closureType, "CS$<>8__locals1");
            recipeLambdaTab = AccessTools.FieldRefAccess<ITab>(outerField.FieldType, "<>4__this");
            MpCompat.harmony.Patch(recipeLambda, prefix: new HarmonyMethod(typeof(Asimov), nameof(PreSetRecipeOption)));

            // Delete button.
            MP.RegisterSyncMethod(autoCrafterCompType, "CancelRecipe");

            // Repeat mode float menu: every lambda captures only the comp.
            MpCompat.RegisterLambdaDelegate(cardType, "DrawRepeatModeConfig", new[] { "comp" }, 0, 1, 2, 3);

            // +/- buttons.
            repeatFields = new[]
            {
                MP.RegisterSyncField(autoCrafterCompType, "repeatMode"),
                MP.RegisterSyncField(autoCrafterCompType, "repeatCount"),
                MP.RegisterSyncField(autoCrafterCompType, "repeatTarget"),
            };
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(cardType, "DoConfigInterface"),
                prefix: new HarmonyMethod(typeof(Asimov), nameof(PreDoConfigInterface)),
                finalizer: new HarmonyMethod(typeof(Asimov), nameof(FinalizeDoConfigInterface)));
        }

        private static bool PreSetRecipeOption(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            var tab = recipeLambdaTab(recipeLambdaOuter(__instance));
            var comp = (tab?.SelThing as ThingWithComps)?.AllComps.FirstOrDefault(c => autoCrafterCompType.IsInstanceOfType(c));
            if (comp != null)
                SyncedSetRecipe(comp, recipeLambdaRecipe(__instance)?.defName);
            return false;
        }

        // The recipe goes by defName: the parameter cannot be typed AutomatonRecipeDef here, and MP needs the
        // concrete def type to look a def up.
        private static void SyncedSetRecipe(ThingComp comp, string recipeDefName)
        {
            var recipe = recipeDefName == null ? null : GenDefDatabase.GetDefSilentFail(recipeDefType, recipeDefName, false);
            if (comp == null || recipe == null || curRecipeField(comp) == recipe)
                return;
            curRecipeField(comp) = recipe;
            repeatTargetField(comp) = 0;
            resetWorkTick(comp);
        }

        private static void PreDoConfigInterface(ThingComp comp, ref bool __state)
        {
            if (!MP.IsInMultiplayer || comp == null)
                return;

            MP.WatchBegin();
            __state = true;
            foreach (var field in repeatFields)
                field.Watch(comp);
        }

        private static void FinalizeDoConfigInterface(bool __state)
        {
            if (__state)
                MP.WatchEnd();
        }
    }
}
