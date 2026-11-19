using System;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Reunion by Kyrun</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1985186461"/>
    /// <see href="https://github.com/kyrun/rimworld-reunion"/>
    [MpCompatFor("Kyrun.Reunion")]
    public class Reunion
    {
        public Reunion(ModContentPack mod)
        {
            var methods = new[]
            {
                "Kyrun.Reunion.GameComponent:GetRandomAllyForSpawning",
                "Kyrun.Reunion.GameComponent:TryScheduleNextEvent",
                "Kyrun.Reunion.GameComponent:DecideAndDoEvent",
            };
            PatchingUtilities.PatchUnityRand(methods);

            // GameComponent.PostInit (from LoadedGame) moves every world pawn carrying the Ally trait into
            // ListAllyAvailable (tends it, rewinds its age, WorldPawns.RemovePawn) and strips the trait from
            // player pawns. Kidnapped or shuttled-away allies become plain world pawns during play and stay
            // that way on the host until it reloads - a joining client moved them at its load alone
            // (sync-lint load-counter). In MP the load-time call is skipped and PostInit runs from the
            // component's tick every 2500 ticks on every peer; it only acts on pawns still carrying the trait.
            var component = AccessTools.TypeByName("Kyrun.Reunion.GameComponent");
            var postInit = component == null ? null : AccessTools.DeclaredMethod(component, "PostInit");
            var tick = component == null ? null : AccessTools.DeclaredMethod(component, "GameComponentTick");
            if (postInit == null || tick == null)
            {
                Log.Warning("MPCompat :: Reunion - could not find Kyrun.Reunion.GameComponent:PostInit or :GameComponentTick, the load-time ally scan stays");
                return;
            }

            postInitMethod = MethodInvoker.GetHandler(postInit);
            MpCompat.harmony.Patch(postInit, prefix: new HarmonyMethod(typeof(Reunion), nameof(PrePostInit)));
            MpCompat.harmony.Patch(tick, postfix: new HarmonyMethod(typeof(Reunion), nameof(PostGameComponentTick)));
        }

        private static FastInvokeHandler postInitMethod;
        private static bool tickPass;

        private static bool PrePostInit() => !MP.IsInMultiplayer || tickPass;

        private static void PostGameComponentTick(GameComponent __instance)
        {
            if (!MP.IsInMultiplayer || MP.InInterface || Find.TickManager.TicksGame % 2500 != 0)
                return;

            tickPass = true;
            try
            {
                postInitMethod(__instance);
            }
            finally
            {
                tickPass = false;
            }
        }
    }
}