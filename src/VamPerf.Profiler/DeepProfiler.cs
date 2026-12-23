using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using BepInEx.Logging;
using HarmonyLib;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Phase-1 tool for ParallelBuild: times every non-trivial method of the chosen Assembly-CSharp types during
    /// scene loads only. Per method: calls, inclusive ms, exclusive ms (own time without timed callees) and how much
    /// of the exclusive time ran on worker threads. Coroutine steps show up as their compiler-made MoveNext.
    /// Heavy (thousands of patches, slower startup and load): diagnostic only, off by default.
    /// </summary>
    internal static class DeepProfiler
    {
        private sealed class Stat { public string Name; public long Calls, Incl, Excl, WorkerExcl; }
        private sealed class Frame { public long Start, Child; }

        private static readonly Dictionary<IntPtr, Stat> Stats = new Dictionary<IntPtr, Stat>();
        [ThreadStatic] private static Stack<Frame> _stack;
        private static volatile bool _active;
        private static int _mainThread;
        private static StreamWriter _csv;
        private static ManualLogSource _log;

        public static void Apply(Harmony harmony, ManualLogSource log, string prefixList)
        {
            _log = log;
            _mainThread = Thread.CurrentThread.ManagedThreadId;
            // "Name" = type names starting with Name; "Name+" = every subclass of the type Name (e.g. JSONStorable+)
            var prefixes = new List<string>();
            var bases = new List<Type>();
            foreach (var raw in prefixList.Split(','))
            {
                var p = raw.Trim();
                if (p == "") continue;
                if (!p.EndsWith("+")) { prefixes.Add(p); continue; }
                var bt = AccessTools.TypeByName(p.TrimEnd('+'));
                if (bt != null) bases.Add(bt); else log.LogWarning("[Deep] base type not found: " + p);
            }
            var pre = new HarmonyMethod(typeof(DeepProfiler).GetMethod(nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic));
            var fin = new HarmonyMethod(typeof(DeepProfiler).GetMethod(nameof(Finalizer), BindingFlags.Static | BindingFlags.NonPublic));
            var sw = Stopwatch.StartNew();
            int patched = 0, failed = 0;
            foreach (var type in typeof(SuperController).Assembly.GetTypes())
            {
                if (type.ContainsGenericParameters || type.IsInterface) continue;
                var outer = type;
                while (outer.DeclaringType != null) outer = outer.DeclaringType; // nested iterator/closure classes count as their outer type
                if (!Matches(outer.FullName ?? outer.Name, prefixes) && !bases.Exists(b => b.IsAssignableFrom(outer))) continue;
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                var members = new List<MethodBase>(type.GetMethods(all));
                foreach (var c in type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) members.Add(c);
                foreach (var m in members)
                {
                    if (m.IsAbstract || m.IsGenericMethodDefinition || m.IsSpecialName && !m.IsConstructor) continue; // skips property getters/setters, operators
                    MethodBody body;
                    try { body = m.GetMethodBody(); } catch { continue; }
                    if (body == null || body.GetILAsByteArray().Length < 24) continue; // trivial: not worth the overhead
                    Stats[m.MethodHandle.Value] = new Stat { Name = LoadTimers.Describe(m) };
                    try { harmony.Patch(m, pre, finalizer: fin); patched++; }
                    catch { Stats.Remove(m.MethodHandle.Value); failed++; }
                }
            }
            var file = Path.Combine(ProfilerPlugin.OutDir, "deep_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
            _csv = new StreamWriter(file) { AutoFlush = true };
            log.LogInfo(string.Format("[Deep] {0} methods patched ({1} failed) in {2:F1} s for [{3}] -> {4}",
                patched, failed, sw.Elapsed.TotalSeconds, prefixList, file));
        }

        private static bool Matches(string name, List<string> prefixes)
        {
            foreach (var p in prefixes) if (name.StartsWith(p, StringComparison.Ordinal)) return true;
            return false;
        }

        public static void Start()
        {
            if (_csv == null) return;
            foreach (var s in Stats.Values) { s.Calls = s.Incl = s.Excl = s.WorkerExcl = 0; }
            _active = true;
        }

        public static void Stop()
        {
            if (_csv == null) return;
            _active = false;
            var list = new List<Stat>(Stats.Values);
            list.Sort((a, b) => b.Excl.CompareTo(a.Excl));
            _csv.WriteLine("method,calls,excl_ms,incl_ms,worker_excl_ms");
            double f = 1000.0 / Stopwatch.Frequency;
            foreach (var s in list)
            {
                if (s.Calls == 0) continue;
                _csv.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0},{1},{2:F1},{3:F1},{4:F1}",
                    s.Name.Replace(',', ';'), s.Calls, s.Excl * f, s.Incl * f, s.WorkerExcl * f));
            }
            _log.LogInfo("[Deep] scene-load profile written");
        }

        private static void Prefix(out Frame __state)
        {
            __state = null;
            if (!_active) return;
            var st = _stack ?? (_stack = new Stack<Frame>());
            __state = new Frame { Start = Stopwatch.GetTimestamp() };
            st.Push(__state);
        }

        private static void Finalizer(Frame __state, MethodBase __originalMethod)
        {
            if (__state == null) return;
            long incl = Stopwatch.GetTimestamp() - __state.Start;
            var st = _stack;
            if (st != null && st.Count > 0 && ReferenceEquals(st.Peek(), __state))
            {
                st.Pop();
                if (st.Count > 0) st.Peek().Child += incl;
            }
            if (!Stats.TryGetValue(__originalMethod.MethodHandle.Value, out var s)) return;
            long excl = incl - __state.Child;
            Interlocked.Increment(ref s.Calls);
            Interlocked.Add(ref s.Incl, incl);
            Interlocked.Add(ref s.Excl, excl);
            if (Thread.CurrentThread.ManagedThreadId != _mainThread) Interlocked.Add(ref s.WorkerExcl, excl);
        }
    }
}
