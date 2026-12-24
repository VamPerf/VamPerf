using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Times VaM methods with a Harmony prefix/postfix. Nothing is changed, only measured.
    ///
    /// Names verified with ilspycmd against VaM 1.22 Assembly-CSharp.dll.
    /// Missing targets are skipped and logged, so a game update never breaks the game.
    ///
    /// Scene load = LoadInternal (sync: read json, clear atoms) -> StartCoroutine(LoadCo) (coroutine,
    /// spans many frames) -> ends with onSceneLoadedHandlers(). The full span is timed separately
    /// from LoadCo start to onSceneLoadedHandlers, since a postfix on LoadCo only sees its creation.
    /// </summary>
    internal static class LoadTimers
    {
        private static readonly string[][] Targets =
        {
            // { "TypeName", "MethodName" } -- all synchronous (void / non-IEnumerator)
            new[] { "SuperController", "LoadInternal" },                 // sync part of every scene load (Load/LoadForEdit/LoadMerge wrap it)
            new[] { "MVR.FileManagement.FileManager", "Refresh" },          // full package (.var) scan
            new[] { "MVR.FileManagement.FileManager", "RegisterPackage" },  // one .var
            // Startup: SuperController.Start -> start screen (waits for the user unless prefs
            // onStartupSkipStartScreen) or DelayStart (3 frames) -> StartScene -> LoadInternal
            new[] { "SuperController", "Start" },
            new[] { "SuperController", "StartScene" },
        };

        private static ManualLogSource _log;
        private static StreamWriter _csv;
        private static Stopwatch _scene;

        public static void Apply(Harmony harmony, ManualLogSource log)
        {
            _log = log;
            var file = Path.Combine(ProfilerPlugin.OutDir, "loads_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
            _csv = new StreamWriter(file);
            _csv.WriteLine("time,method,ms,is_coroutine");
            Write("Profiler start", 0, false); // to the ms: "start -> ready" of the tables (the file names hold whole seconds)

            var prefix = new HarmonyMethod(typeof(LoadTimers).GetMethod(nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic));
            var postfix = new HarmonyMethod(typeof(LoadTimers).GetMethod(nameof(Postfix), BindingFlags.Static | BindingFlags.NonPublic));

            foreach (var t in Targets)
            {
                var type = AccessTools.TypeByName(t[0]);
                if (type == null) { log.LogWarning("[LoadTimers] type not found: " + t[0]); continue; }

                var found = new List<MethodInfo>();
                foreach (var m in AccessTools.GetDeclaredMethods(type))
                    if (m.Name == t[1] && !m.IsAbstract && !m.IsGenericMethodDefinition) found.Add(m);

                if (found.Count == 0) { log.LogWarning("[LoadTimers] method not found: " + t[0] + "." + t[1]); continue; }

                foreach (var m in found)
                {
                    try
                    {
                        harmony.Patch(m, prefix, postfix);
                        bool co = typeof(System.Collections.IEnumerator).IsAssignableFrom(m.ReturnType);
                        log.LogInfo("[LoadTimers] timing " + Describe(m) + (co ? "  (coroutine: first step only!)" : ""));
                    }
                    catch (Exception e)
                    {
                        log.LogWarning("[LoadTimers] could not patch " + Describe(m) + ": " + e.Message);
                    }
                }
            }

            var loadCo = AccessTools.Method(typeof(SuperController), "LoadCo");
            if (loadCo == null) { log.LogWarning("[LoadTimers] method not found: SuperController.LoadCo"); return; }
            try
            {
                harmony.Patch(loadCo, new HarmonyMethod(typeof(LoadTimers).GetMethod(nameof(SceneStart), BindingFlags.Static | BindingFlags.NonPublic)));
                log.LogInfo("[LoadTimers] timing full scene load: SuperController.LoadCo start -> onSceneLoadedHandlers");
            }
            catch (Exception e)
            {
                log.LogWarning("[LoadTimers] could not patch SuperController.LoadCo: " + e.Message);
            }
        }

        private static void SceneStart(SuperController __instance)
        {
            _scene = Stopwatch.StartNew();
            LookupCounters.Reset();
            DeepProfiler.Start();
            __instance.onSceneLoadedHandlers -= SceneDone; // subscribe once
            __instance.onSceneLoadedHandlers += SceneDone;
        }

        private static void SceneDone()
        {
            if (_scene == null) return;
            _scene.Stop();
            Write("SceneLoad total (LoadCo -> onSceneLoaded)", _scene.Elapsed.TotalMilliseconds, false);
            LookupCounters.Dump();
            DeepProfiler.Stop();
            SceneCheck.OnSceneLoaded();
            SettingsWindowShots.OnSceneLoaded();
            ProfilerPlugin.OnSceneLoaded();
            CharacterRunStats.OnSceneLoaded();
            StallProbe.OnSceneLoaded();
            AtomHalving.OnSceneLoaded();
            FramePhases.OnSceneLoaded();
            LightTest.OnSceneLoaded();
            ViewShots.OnSceneLoaded();
            SkinDump.OnSceneLoaded();
            LifeSurvey.OnSceneLoaded(); HarmonyReport.OnSceneLoaded();
            SkinBoundsTest.OnSceneLoaded();
            SceneOverlay.OnSceneLoaded();
            BrowserTest.OnSceneLoaded();
            AtomBuild.OnSceneLoaded();
            PluginCompat.OnSceneLoaded();
            _scene = null;
        }

        private static void Prefix(out Stopwatch __state)
        {
            __state = Stopwatch.StartNew();
        }

        private static void Postfix(Stopwatch __state, MethodBase __originalMethod)
        {
            if (__state == null) return;
            __state.Stop();
            bool co = __originalMethod is MethodInfo mi && typeof(System.Collections.IEnumerator).IsAssignableFrom(mi.ReturnType);
            Write(Describe(__originalMethod), __state.Elapsed.TotalMilliseconds, co);
        }

        private static void Write(string name, double ms, bool co)
        {
            _csv?.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:HH:mm:ss.fff},{1},{2:F1},{3}", DateTime.Now, name.Replace(',', ';'), ms, co));
            if (!name.StartsWith("FileManager.RegisterPackage")) _csv?.Flush(); // not once per package (2193) inside the timed refresh: its own row follows and flushes them
            if (ms > 50) _log?.LogInfo(string.Format("[LoadTimers] {0}: {1:F0} ms{2}", name, ms, co ? " (first step)" : ""));
        }

        internal static string Describe(MethodBase m)
        {
            var ps = m.GetParameters();
            var names = new string[ps.Length];
            for (int i = 0; i < ps.Length; i++) names[i] = ps[i].ParameterType.Name;
            return m.DeclaringType?.Name + "." + m.Name + "(" + string.Join(", ", names) + ")";
        }
    }
}
