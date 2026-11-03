using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Syncs the options of a mod's own <see cref="ChoiceLetter"/> subclass. Multiplayer only syncs the
    /// letter types it registers itself, so a mod letter's <c>DiaOption.action</c> otherwise runs on the
    /// clicking peer only - including the <c>Find.LetterStack.RemoveLetter(this)</c> most of them end with,
    /// which leaves the letter clickable for everyone else.
    /// </summary>
    /// <remarks>
    /// Each registered option also gets a prefix that drops a synced replay once its letter has left the
    /// letter stack. Two players can answer the same letter before either command arrives; the first
    /// command removes the letter on every peer, and the second must not apply a second (often
    /// contradictory) answer - accept then refuse, goodwill paid twice, and so on. The check runs only
    /// while a sync command executes, so the interface call that sends the command is untouched.
    /// </remarks>
    public static class ChoiceLetterSync
    {
        private static readonly Dictionary<Type, Func<object, Letter>> LetterGetters = new();

        /// <summary>
        /// An option whose action is an instance method of the letter itself: a lambda capturing only
        /// <c>this</c>, or a method group such as <c>action = ReturnRelic</c>.
        /// </summary>
        public static ISyncMethod RegisterOptionMethod(MethodInfo method)
        {
            var sync = MP.RegisterSyncMethod(method);
            PatchGuard(method);
            return sync;
        }

        /// <summary>
        /// An option whose action is a lambda in a display class (it captures locals besides <c>this</c>).
        /// Every captured field is synced unless <paramref name="fields"/> narrows it.
        /// </summary>
        public static ISyncDelegate RegisterOptionDelegate(Type letterType, MethodInfo lambda, string[] fields = null)
        {
            var sync = MP.RegisterSyncDelegate(letterType, lambda.DeclaringType!.Name, lambda.Name, fields);
            PatchGuard(lambda);
            return sync;
        }

        /// <summary>Lambdas of a letter's <c>Choices</c> getter, by ordinal, each registered the right way.</summary>
        public static void RegisterChoicesLambdas(Type letterType, params int[] ordinals)
        {
            foreach (var lambda in MpMethodUtil.GetLambda(letterType, nameof(ChoiceLetter.Choices), MethodType.Getter, null, ordinals))
                RegisterLambda(letterType, lambda);
        }

        public static void RegisterLambda(Type letterType, MethodInfo lambda)
        {
            if (typeof(Letter).IsAssignableFrom(lambda.DeclaringType))
                RegisterOptionMethod(lambda);
            else
                RegisterOptionDelegate(letterType, lambda);
        }

        private static void PatchGuard(MethodInfo method)
            => MpCompat.harmony.Patch(method, prefix: new HarmonyMethod(typeof(ChoiceLetterSync), nameof(SkipIfLetterGone)));

        private static bool SkipIfLetterGone(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand || __instance == null)
                return true;

            var letter = GetLetter(__instance);
            return letter == null || Find.LetterStack.LettersListForReading.Contains(letter);
        }

        private static Letter GetLetter(object target)
        {
            var type = target.GetType();
            if (!LetterGetters.TryGetValue(type, out var getter))
                LetterGetters[type] = getter = BuildGetter(type, 0);
            return getter?.Invoke(target);
        }

        // The letter itself, or a display class holding it in <>4__this, possibly one or two
        // CS$<>8__locals hops further out (a lambda inside a loop over a captured local).
        private static Func<object, Letter> BuildGetter(Type type, int depth)
        {
            if (typeof(Letter).IsAssignableFrom(type))
                return obj => (Letter)obj;
            if (depth > 3 || !type.IsCompilerGenerated())
                return null;

            foreach (var field in AccessTools.GetDeclaredFields(type))
            {
                if (field.IsStatic)
                    continue;
                if (typeof(Letter).IsAssignableFrom(field.FieldType))
                    return obj => (Letter)field.GetValue(obj);
            }

            foreach (var field in AccessTools.GetDeclaredFields(type))
            {
                if (field.IsStatic || !field.FieldType.IsCompilerGenerated())
                    continue;
                var inner = BuildGetter(field.FieldType, depth + 1);
                if (inner != null)
                    return obj => field.GetValue(obj) is { } value ? inner(value) : null;
            }

            return null;
        }

        private static bool IsCompilerGenerated(this Type type)
            => type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false);
    }
}
