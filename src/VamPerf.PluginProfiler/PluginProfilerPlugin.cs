using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using VamPerf.Shared;

namespace VamPerf.PluginProfiler
{
    /// <summary>
    /// Plugin profiler + throttle (v0.2 task 9, off by default). Scene plugins are MVRScript components; every 2 s new plugin
    /// types are found and their own Update / FixedUpdate / LateUpdate are timed per instance (Harmony prefix + finalizer,
    /// like the profiler's frame phases). Every ReportSeconds the log gets a ranked list: ms per frame, ms per call, which atom.
    /// Throttle (ThrottleAboveMs > 0): a plugin instance whose Update or LateUpdate takes more than that per call runs those
    /// two only every second frame (FixedUpdate is never skipped, physics stays consistent); back to every frame below 80%.
    /// Plugins that animate per frame will then move at half rate: only for plugins you know are heavy and not visual.
    /// </summary>
    [BepInPlugin(Guid, "VamPerf PluginProfiler", "1.0.0")]
    public class PluginProfilerPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.pluginprofiler";
        private sealed class Stat { public string Name; public long Ticks, Calls, Skipped; public double PerCallMs; public bool Throttled; }
        private static readonly Dictionary<MVRScript, Stat> _stats = new Dictionary<MVRScript, Stat>();
        private static readonly HashSet<Type> _patched = new HashSet<Type>();
        private static readonly HashSet<MethodInfo> _patchedMethods = new HashSet<MethodInfo>();
        private static float _throttleMs;
        private static bool _throttleOn = true;
        private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;
        private Harmony _harmony;
        private float _report, _nextScan, _nextReport, _loadedAt;
        private int _frames, _stepNext;
        private bool _wasLoading = true;
        private readonly List<KeyValuePair<float, bool>> _steps = new List<KeyValuePair<float, bool>>();

        private void Awake()
        {
            if (!Config.Bind("General", "Enabled", false, "Turn the plugin profiler on/off (off by default).").Value) { Logger.LogInfo("PluginProfiler disabled in config."); return; }
            _report = Config.Bind("General", "ReportSeconds", 10f, "Seconds between ranked reports in the log.").Value;
            _throttleMs = Config.Bind("Throttle", "ThrottleAboveMs", 0f, new ConfigDescription("Plugins whose Update/LateUpdate take more than this per call run them every second frame; 0 = off (profile only).", new AcceptableValueRange<float>(0f, 20f))).Value;
            foreach (var s in Config.Bind("Test", "ThrottleSteps", "", "Test only: throttle on/off at seconds after a load, e.g. 30:on;45:off (starts off when set).").Value.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int c = s.IndexOf(':');
                if (c > 0 && float.TryParse(s.Substring(0, c).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float t)) _steps.Add(new KeyValuePair<float, bool>(t, s.Substring(c + 1).Trim().ToLowerInvariant() != "off"));
            }
            if (_steps.Count > 0) _throttleOn = false;
            _harmony = new Harmony(Guid);
            Logger.LogInfo("PluginProfiler on: report every " + _report + " s, throttle " + (_throttleMs > 0f ? "above " + _throttleMs + " ms per call" : "off"));
        }

        private void Update()
        {
            if (_harmony == null) return;
            var sc = SuperController.singleton;
            if (sc == null || sc.isLoading) { _wasLoading = true; return; }
            float now = Time.realtimeSinceStartup;
            if (_wasLoading) { _wasLoading = false; _sharedPms = AtomScripts.SceneAndSession(); _loadedAt = now; _stepNext = 0; if (_steps.Count > 0) _throttleOn = false; _nextReport = now + _report; _frames = 0; Reset(); }
            while (_stepNext < _steps.Count && now - _loadedAt >= _steps[_stepNext].Key)
            {
                _throttleOn = _steps[_stepNext++].Value;
                Logger.LogInfo("plugin profiler test step " + DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + ": throttle " + (_throttleOn ? "on" : "off"));
            }
            _frames++;
            if (now >= _nextScan) { Scan(); _nextScan = now + 2f; }
            if (now >= _nextReport) { Report(); _nextReport = now + _report; }
        }

        private List<MVRPluginManager> _sharedPms = new List<MVRPluginManager>(); // scene + session managers, looked up again after a load

        private void Scan()
        {
            foreach (var s in AtomScripts.Running(AtomScripts.Managers(_sharedPms))) // not a search over every object: that is a hitch every 2 s
            {
                if (s == null) continue;
                var type = s.GetType();
                if (!_patched.Add(type)) continue;
                foreach (string name in new[] { "Update", "FixedUpdate", "LateUpdate" })
                {
                    // as PluginManager: the most derived one in the plugin's own class chain, never VaM's MVRScript; a base method shared by several plugins once
                    MethodInfo m = null;
                    for (var t = type; t != null && t != typeof(MVRScript) && m == null; t = t.BaseType)
                        m = t.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                    if (m == null || !_patchedMethods.Add(m)) continue;
                    try
                    {
                        _harmony.Patch(m, new HarmonyMethod(typeof(PluginProfilerPlugin).GetMethod(name == "FixedUpdate" ? nameof(PreFixed) : nameof(PreFrame), BindingFlags.Static | BindingFlags.NonPublic)),
                            finalizer: new HarmonyMethod(typeof(PluginProfilerPlugin).GetMethod(nameof(Fin), BindingFlags.Static | BindingFlags.NonPublic)));
                    }
                    catch (Exception e) { Logger.LogWarning("plugin profiler: cannot time " + type.FullName + "." + name + ": " + e.Message); }
                }
                Logger.LogInfo("plugin profiler: timing " + type.FullName);
            }
        }

        private static Stat StatOf(MVRScript s)
        {
            if (!_stats.TryGetValue(s, out var st))
            {
                var atom = s.containingAtom;
                _stats[s] = st = new Stat { Name = s.GetType().Name + " on " + (atom != null ? atom.uid : "?") };
            }
            return st;
        }

        // Update / LateUpdate: skipped on every second frame while throttled
        private static bool PreFrame(MVRScript __instance, out long __state)
        {
            var st = StatOf(__instance);
            if (_throttleOn && st.Throttled && ((Time.frameCount + (__instance.GetInstanceID() & 1)) & 1) == 1) { st.Skipped++; __state = -1; return false; }
            __state = Stopwatch.GetTimestamp();
            return true;
        }

        private static bool PreFixed(MVRScript __instance, out long __state) { StatOf(__instance); __state = Stopwatch.GetTimestamp(); return true; }

        private static Exception Fin(MVRScript __instance, long __state, Exception __exception)
        {
            if (__state >= 0 && __instance != null && _stats.TryGetValue(__instance, out var st)) { st.Ticks += Stopwatch.GetTimestamp() - __state; st.Calls++; }
            return __exception;
        }

        private void Report()
        {
            if (_stats.Count == 0 || _frames == 0) return;
            var rows = _stats.Where(kv => kv.Key != null).Select(kv => kv.Value).OrderByDescending(s => s.Ticks).ToList();
            var sb = new System.Text.StringBuilder("plugins, ms per frame over " + _frames + " frames:");
            foreach (var s in rows)
            {
                s.PerCallMs = s.Calls > 0 ? s.Ticks * TickMs / s.Calls : 0;
                if (_throttleMs > 0f) { if (!s.Throttled && s.PerCallMs > _throttleMs) s.Throttled = true; else if (s.Throttled && s.PerCallMs < 0.8 * _throttleMs) s.Throttled = false; }
                sb.AppendFormat(CultureInfo.InvariantCulture, " {0} {1:F3} ({2:F3} per call{3});", s.Name, s.Ticks * TickMs / _frames, s.PerCallMs, s.Throttled && _throttleOn ? ", throttled, " + s.Skipped + " skipped" : "");
            }
            Logger.LogInfo(sb.ToString());
            Reset();
        }

        private void Reset()
        {
            foreach (var s in _stats.Values) { s.Ticks = 0; s.Calls = 0; s.Skipped = 0; }
            foreach (var k in _stats.Keys.Where(k => k == null).ToList()) _stats.Remove(k);
            _frames = 0;
        }

        private void OnDestroy() { _harmony?.UnpatchSelf(); }
    }
}
