using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Keeps interface reads from filling a mod's per-pawn simulation cache.
    /// </summary>
    /// <remarks>
    /// The shape (ISSUES #81): a static dictionary keyed by <c>thingIDNumber</c>, an entry stamped with
    /// <c>TicksGame</c> and trusted for N ticks, filled by whichever caller asks first. Simulation and
    /// interface (inspect panes, tooltips, pawn drawing) both ask, so on the peer whose player looked at
    /// the pawn the simulation later reads a value computed at an earlier tick than on the other peers -
    /// a stale body size, gender or scale, and every result derived from it, differs per peer.
    /// <para>
    /// <see cref="Guard"/> patches the filling method: while <c>MP.InInterface</c>, the dictionary entry
    /// for the pawn (and any extra static memo fields) is saved before the call and put back after it,
    /// so the interface still gets its computed answer but the cache timeline is written by simulation
    /// only and is the same on every peer. Nested guarded calls each restore their own entry. Outside
    /// Multiplayer and outside the interface nothing happens beyond two flag checks. Not restored: a
    /// whole-cache <c>Clear()</c> some mods do when the cache grows past a size limit.
    /// </para>
    /// </remarks>
    public static class InterfaceCacheGuard
    {
        private sealed class Target
        {
            public FieldInfo cache;
            public FieldInfo[] memos;
        }

        private sealed class Snapshot
        {
            public IDictionary cache;
            public object key;
            public bool had;
            public object value;
            public Target target;
            public object[] memoValues;
        }

        private static readonly Dictionary<MethodBase, Target> Targets = new();

        /// <summary>
        /// Guards <paramref name="method"/> (first parameter a <see cref="Pawn"/>, the cache keyed by its
        /// <c>thingIDNumber</c>) against interface writes to the static dictionary <paramref name="cache"/>
        /// and the static fields <paramref name="memos"/>.
        /// </summary>
        public static bool Guard(MethodBase method, FieldInfo cache, params FieldInfo[] memos)
        {
            if (method == null || cache == null || !cache.IsStatic || !typeof(IDictionary).IsAssignableFrom(cache.FieldType))
                return false;

            var parameters = method.GetParameters();
            if (parameters.Length == 0 || parameters[0].ParameterType != typeof(Pawn))
                return false;

            foreach (var memo in memos)
            {
                if (memo == null || !memo.IsStatic)
                    return false;
            }

            Targets[method] = new Target { cache = cache, memos = memos };
            MpCompat.harmony.Patch(method,
                prefix: new HarmonyMethod(typeof(InterfaceCacheGuard), nameof(Prefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(InterfaceCacheGuard), nameof(Finalizer)) { priority = Priority.Last });
            return true;
        }

        /// <summary><see cref="Guard(MethodBase,FieldInfo,FieldInfo[])"/> by name, warning when anything is missing.</summary>
        public static void Guard(string modName, string typeName, string methodName, string cacheField, params string[] memoFields)
        {
            var type = AccessTools.TypeByName(typeName);
            var method = type == null ? null : AccessTools.DeclaredMethod(type, methodName);
            var cache = type == null ? null : AccessTools.DeclaredField(type, cacheField);
            var memos = new FieldInfo[memoFields.Length];
            for (var i = 0; i < memoFields.Length; i++)
                memos[i] = type == null ? null : AccessTools.DeclaredField(type, memoFields[i]);

            if (!Guard(method, cache, memos))
                Log.Warning($"MPCompat :: {modName} - could not guard {typeName}:{methodName} ({cacheField}) against interface cache fills, " +
                            "simulation may read values the interface computed on one peer");
        }

        private static void Prefix(Pawn __0, MethodBase __originalMethod, out Snapshot __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || !MP.InInterface || __0 == null)
                return;
            if (!Targets.TryGetValue(__originalMethod, out var target))
                return;
            if (target.cache.GetValue(null) is not IDictionary cache)
                return;

            object key = __0.thingIDNumber;
            var snapshot = new Snapshot { cache = cache, key = key, target = target };
            if (cache.Contains(key))
            {
                snapshot.had = true;
                snapshot.value = cache[key];
            }

            if (target.memos.Length > 0)
            {
                snapshot.memoValues = new object[target.memos.Length];
                for (var i = 0; i < target.memos.Length; i++)
                    snapshot.memoValues[i] = target.memos[i].GetValue(null);
            }

            __state = snapshot;
        }

        private static Exception Finalizer(Exception __exception, Snapshot __state)
        {
            if (__state == null)
                return __exception;

            if (__state.had)
                __state.cache[__state.key] = __state.value;
            else if (__state.cache.Contains(__state.key))
                __state.cache.Remove(__state.key);

            if (__state.memoValues != null)
            {
                for (var i = 0; i < __state.target.memos.Length; i++)
                    __state.target.memos[i].SetValue(null, __state.memoValues[i]);
            }

            return __exception;
        }
    }
}
