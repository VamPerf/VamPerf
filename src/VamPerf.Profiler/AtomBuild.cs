using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Where the creation of atoms (above all Persons) spends its time during a scene load. v0.5 step 1: profile only,
    /// nothing is changed. Three tables per load (log + atombuild_*.csv):
    /// 1. per atom VaM creates: the wait for its asset bundle (LoadAtomFromBundleAsync until AddAtom starts), AddAtom
    ///    itself (Unity's Instantiate of the prefab + every component's Awake / OnEnable + VaM's InitAtom), and InitAtom alone;
    /// 2. per load step (VaM's loading text): seconds, frames, the longest frame: a few giant frames = blocking work on the
    ///    main thread, many short frames = waiting for something in the background;
    /// 3. with AtomBuildDetail: the own (exclusive) time of every MonoBehaviour's Awake / OnEnable / Start / Update /
    ///    LateUpdate / FixedUpdate and of every coroutine step (compiler-made MoveNext) of VaM's code, main thread only,
    ///    while the load runs; what AddAtom took beyond the Awake / OnEnable inside it is Unity's own Instantiate.
    /// Heavy with detail on (some thousand patches, slower start): diagnostic only.
    /// </summary>
    internal static class AtomBuild
    {
        public static bool On, Detail;
        private static ManualLogSource _log;
        private static int _mainThread, _load;
        private static bool _loading;

        // table 1
        private sealed class AtomRow { public string Type, Uid; public double BundleMs = -1, AddMs, InitMs, LifeMs; public bool FromPool; }
        private static readonly List<AtomRow> Atoms = new List<AtomRow>();
        private static long _bundleAsked; // the last bundle request that no AddAtom has taken yet (VaM creates atoms one after another)
        private static AtomRow _current;
        private static int _addDepth;
        private static long _lifeInAdd;

        // table 2
        private sealed class Step { public string Name; public long Start; public int Frames; public float Longest; }
        private static readonly List<Step> Steps = new List<Step>();
        private static long _loadStart;

        // table 3
        private sealed class Stat { public string Name; public long Calls, Excl; public bool Lifecycle; }
        private sealed class Frame { public long Start, Child; }
        private static readonly Dictionary<IntPtr, Stat> Stats = new Dictionary<IntPtr, Stat>();
        private static readonly Stack<Frame> Stack = new Stack<Frame>();

        public static void Apply(Harmony harmony, ManualLogSource log)
        {
            _log = log;
            _mainThread = Thread.CurrentThread.ManagedThreadId;
            const BindingFlags s = BindingFlags.Static | BindingFlags.NonPublic;
            Type me = typeof(AtomBuild), sc = typeof(SuperController);
            Patch(harmony, AccessTools.Method(sc, "LoadCo"), me.GetMethod(nameof(LoadStart), s), null, "LoadCo");
            Patch(harmony, AccessTools.Method(sc, "UpdateLoadingStatus"), null, me.GetMethod(nameof(StatusPost), s), "UpdateLoadingStatus");
            Patch(harmony, AccessTools.Method(sc, "LoadAtomFromBundleAsync"), me.GetMethod(nameof(BundlePre), s), null, "LoadAtomFromBundleAsync");
            Patch(harmony, AccessTools.Method(sc, "AddAtom", new[] { typeof(Atom), typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(bool) }),
                me.GetMethod(nameof(AddPre), s), me.GetMethod(nameof(AddPost), s), "AddAtom");
            Patch(harmony, AccessTools.Method(sc, "InitAtom"), me.GetMethod(nameof(InitPre), s), me.GetMethod(nameof(InitPost), s), "InitAtom");
            if (!Detail) return;
            var pre = new HarmonyMethod(me.GetMethod(nameof(Pre), s));
            var post = new HarmonyMethod(me.GetMethod(nameof(Post), s));
            var names = new HashSet<string> { "Awake", "OnEnable", "Start", "Update", "LateUpdate", "FixedUpdate" };
            int n = 0, failed = 0;
            var sw = Stopwatch.StartNew();
            Type[] types;
            try { types = sc.Assembly.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types; }
            foreach (Type t in types)
            {
                if (t == null || t.IsGenericTypeDefinition || t.ContainsGenericParameters || t.IsInterface) continue;
                bool mono = typeof(MonoBehaviour).IsAssignableFrom(t);
                bool iterator = t.IsNested && t.Name.IndexOf("Iterator", StringComparison.Ordinal) >= 0 && typeof(IEnumerator).IsAssignableFrom(t);
                if (!mono && !iterator) continue;
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m.IsAbstract || m.IsGenericMethodDefinition || m.GetParameters().Length != 0 || m.GetMethodBody() == null) continue;
                    bool life = mono && names.Contains(m.Name);
                    if (!life && !(iterator && m.Name == "MoveNext")) continue;
                    try
                    {
                        harmony.Patch(m, pre, post);
                        string owner = iterator && t.DeclaringType != null ? t.DeclaringType.Name + "." + t.Name : t.Name;
                        Stats[m.MethodHandle.Value] = new Stat { Name = owner + "." + m.Name, Lifecycle = life && (m.Name == "Awake" || m.Name == "OnEnable") };
                        n++;
                    }
                    catch { failed++; }
                }
            }
            log.LogInfo("[AtomBuild] detail: " + n + " methods timed (" + failed + " could not be patched) in " + sw.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) + " s");
        }

        private static void Patch(Harmony h, MethodBase m, MethodInfo pre, MethodInfo post, string what)
        {
            if (m == null) { _log.LogWarning("[AtomBuild] not found: SuperController." + what); return; }
            try { h.Patch(m, pre != null ? new HarmonyMethod(pre) : null, post != null ? new HarmonyMethod(post) : null); }
            catch (Exception e) { _log.LogWarning("[AtomBuild] could not patch " + what + ": " + e.Message); }
        }

        private static double Ms(long ticks) { return ticks * 1000.0 / Stopwatch.Frequency; }

        private static void LoadStart()
        {
            _addDepth = 0;   // an exception inside VaM's AddAtom skips our postfix: a new load starts from a clean count
            _loading = true;
            _loadStart = Stopwatch.GetTimestamp();
            Atoms.Clear(); Steps.Clear(); _bundleAsked = 0; Stack.Clear();
            foreach (Stat st in Stats.Values) { st.Calls = 0; st.Excl = 0; }
            Steps.Add(new Step { Name = "Start: old scene cleared, VaM's memory pass", Start = _loadStart });
        }

        private static void StatusPost(string txt)
        {
            if (!_loading || txt == null) return;
            if (Steps.Count > 0 && Steps[Steps.Count - 1].Name == txt) return;
            Steps.Add(new Step { Name = txt, Start = Stopwatch.GetTimestamp() });
        }

        /// <summary>Every frame (the plugin's Update): the frame that just ended belongs to the step that is current now.</summary>
        public static void OnFrame(float unscaledDelta)
        {
            if (!_loading || Steps.Count == 0) return;
            Step st = Steps[Steps.Count - 1];
            st.Frames++;
            if (unscaledDelta > st.Longest) st.Longest = unscaledDelta;
        }

        private static void BundlePre(SuperController.AtomAsset aa)
        {
            if (_loading) _bundleAsked = Stopwatch.GetTimestamp();
        }

        private static void AddPre(Atom atom, bool instantiate, out long __state)
        {
            __state = 0;
            if (!_loading || atom == null) return;
            __state = Stopwatch.GetTimestamp();
            if (_addDepth++ > 0) return; // an atom that adds sub-atoms: counted into the outer one
            _current = new AtomRow { Type = atom.type, FromPool = !instantiate };
            _lifeInAdd = 0;
            if (_bundleAsked != 0) { _current.BundleMs = Ms(__state - _bundleAsked); _bundleAsked = 0; } // the wait ends when AddAtom starts
        }

        private static void AddPost(long __state, Transform __result)
        {
            if (__state == 0) return;
            if (--_addDepth > 0 || _current == null) return;
            _current.AddMs = Ms(Stopwatch.GetTimestamp() - __state);
            _current.LifeMs = Ms(_lifeInAdd);
            Atom last = __result != null ? __result.GetComponent<Atom>() : null;
            _current.Uid = last != null ? last.uid : "?";
            Atoms.Add(_current);
            _current = null;
        }

        private static void InitPre(out long __state) { __state = _current != null ? Stopwatch.GetTimestamp() : 0; }
        private static void InitPost(long __state) { if (__state != 0 && _current != null) _current.InitMs += Ms(Stopwatch.GetTimestamp() - __state); }

        private static void Pre(out Frame __state)
        {
            __state = null;
            if (!_loading || Thread.CurrentThread.ManagedThreadId != _mainThread) return;
            __state = new Frame { Start = Stopwatch.GetTimestamp() };
            Stack.Push(__state);
        }

        private static void Post(Frame __state, MethodBase __originalMethod)
        {
            if (__state == null) return;
            long incl = Stopwatch.GetTimestamp() - __state.Start;
            // an exception in a timed method skips its postfix: drop what is above this frame
            while (Stack.Count > 0 && !ReferenceEquals(Stack.Peek(), __state)) Stack.Pop();
            if (Stack.Count > 0) Stack.Pop();
            if (Stack.Count > 0) Stack.Peek().Child += incl;
            long excl = incl - __state.Child;
            Stat st;
            if (!Stats.TryGetValue(__originalMethod.MethodHandle.Value, out st)) return;
            st.Calls++; st.Excl += excl;
            if (st.Lifecycle && _addDepth > 0) _lifeInAdd += excl;
        }

        public static void OnSceneLoaded()
        {
            if (!On || !_loading) return;
            _loading = false;
            _load++;
            long end = Stopwatch.GetTimestamp();
            var sb = new StringBuilder();
            sb.AppendLine("table,load,name,a,b,c,d,e");
            _log.LogInfo(string.Format(CultureInfo.InvariantCulture, "[AtomBuild] load {0}: {1:F1} s; atoms built: {2}", _load, Ms(end - _loadStart) / 1000.0, Atoms.Count));
            foreach (AtomRow a in Atoms)
            {
                if (a.AddMs < 20 && a.BundleMs < 20) { sb.AppendLine(Row("atom", a.Type + " " + a.Uid, a.BundleMs, a.AddMs, a.InitMs, a.LifeMs, a.FromPool ? 1 : 0)); continue; }
                _log.LogInfo(string.Format(CultureInfo.InvariantCulture, "[AtomBuild]   {0} '{1}'{2}: wait for its asset bundle {3}, AddAtom {4:F0} ms (of it VaM's InitAtom {5:F0} ms{6})",
                    a.Type, a.Uid, a.FromPool ? " (from VaM's pool)" : "", a.BundleMs < 0 ? "none" : a.BundleMs.ToString("F0", CultureInfo.InvariantCulture) + " ms", a.AddMs, a.InitMs,
                    Detail ? string.Format(CultureInfo.InvariantCulture, ", components' Awake + OnEnable {0:F0} ms, Unity's Instantiate and the rest {1:F0} ms", a.LifeMs, a.AddMs - a.InitMs - a.LifeMs) : ""));
                sb.AppendLine(Row("atom", a.Type + " " + a.Uid, a.BundleMs, a.AddMs, a.InitMs, a.LifeMs, a.FromPool ? 1 : 0));
            }
            for (int i = 0; i < Steps.Count; i++)
            {
                Step st = Steps[i];
                double ms = Ms((i + 1 < Steps.Count ? Steps[i + 1].Start : end) - st.Start);
                sb.AppendLine(Row("step", st.Name, ms, st.Frames, st.Longest * 1000f, 0, 0));
                if (ms >= 300)
                    _log.LogInfo(string.Format(CultureInfo.InvariantCulture, "[AtomBuild]   step '{0}': {1:F2} s in {2} frames, longest frame {3:F0} ms", st.Name.Length > 60 ? st.Name.Substring(0, 60) : st.Name, ms / 1000.0, st.Frames, st.Longest * 1000f));
            }
            if (Detail)
            {
                var list = new List<Stat>(Stats.Values);
                list.RemoveAll(x => x.Calls == 0);
                list.Sort((a, b) => b.Excl.CompareTo(a.Excl));
                long sum = 0;
                foreach (Stat st in list) sum += st.Excl;
                _log.LogInfo(string.Format(CultureInfo.InvariantCulture, "[AtomBuild]   timed methods (own time, main thread): {0:F1} s of the load's {1:F1} s; the 25 largest:", Ms(sum) / 1000.0, Ms(end - _loadStart) / 1000.0));
                for (int i = 0; i < list.Count; i++)
                {
                    Stat st = list[i];
                    sb.AppendLine(Row("method", st.Name, Ms(st.Excl), st.Calls, 0, 0, 0));
                    if (i < 25) _log.LogInfo(string.Format(CultureInfo.InvariantCulture, "[AtomBuild]     {0,8:F0} ms  {1,7} calls  {2}", Ms(st.Excl), st.Calls, st.Name));
                }
            }
            try { File.WriteAllText(Path.Combine(ProfilerPlugin.OutDir, "atombuild_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_load" + _load + ".csv"), sb.ToString()); }
            catch (Exception e) { _log.LogWarning("[AtomBuild] csv: " + e.Message); }
        }

        private static string Row(string table, string name, double a, double b, double c, double d, double e)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3:F1},{4:F1},{5:F1},{6:F1},{7:F1}", table, _load, name.Replace(',', ';'), a, b, c, d, e);
        }
    }
}
