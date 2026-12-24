using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Measures VaM without changing it: frame-time percentiles, GC activity, Mono heap,
    /// and how long load methods take. Writes a CSV per session to BepInEx\VamPerf\.
    /// </summary>
    [BepInPlugin(Guid, "VamPerf Profiler", "1.0.0")]
    public class ProfilerPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.profiler";

        internal static ProfilerPlugin Instance;
        internal static string OutDir;

        private ConfigEntry<bool> _enabled;
        private ConfigEntry<float> _interval;
        private ConfigEntry<bool> _timeLoads;

        private readonly List<float> _frameMs = new List<float>(8192);
        private float _timer;
        private int _gcAtLastReport;
        private StreamWriter _csv;
        private Harmony _harmony;

        private void Awake()
        {
            Instance = this;
            _enabled = Config.Bind("General", "Enabled", false, "Turn the profiler on/off (a measuring tool, off by default; the test scripts switch it on for their runs).");
            _interval = Config.Bind("General", "ReportIntervalSeconds", 10f, "How often to write a row (seconds).");
            _timeLoads = Config.Bind("General", "TimeLoadMethods", false, "Time scene/package load methods with Harmony (loads_*.csv). Everything that counts seconds after a scene load needs it.");

            if (!_enabled.Value) { Logger.LogInfo("VamPerf Profiler disabled in config."); return; }

            OutDir = Path.Combine(Paths.BepInExRootPath, "VamPerf");
            Directory.CreateDirectory(OutDir);

            var file = Path.Combine(OutDir, "frames_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
            _csv = new StreamWriter(file) { AutoFlush = false };
            _csv.WriteLine("time,frames,fps_avg,avg_ms,p50_ms,p95_ms,p99_ms,max_ms,gc_collections,mono_heap_mb,vr_active,vr_hz,vr_missed_pct");
            _gcAtLastReport = GC.CollectionCount(0);

            AtomHalving.StartAfter = Config.Bind("General", "AtomHalvingAfterSeconds", -1f, "Test only: seconds after a scene load to start the halving search for the atoms behind periodic stall frames (every scene atom off, then halves; log lines AtomHalving). Negative = off.").Value;
            AtomHalving.Window = Config.Bind("General", "AtomHalvingWindow", 20f, "Seconds per halving step.").Value;
            StallProbe.StartAfter = Config.Bind("General", "StallProbeAfterSeconds", -1f, "Test only: seconds after a scene load to start watching what happens in stall frames (stallprobe_*.csv: camera renders, ReflectionProbe.RenderProbe, ComputeBuffer.GetData, Texture2D.ReadPixels / Apply, GC per frame + a summary of the frames over StallProbeMs). Negative = off.").Value;
            StallProbe.Length = Config.Bind("General", "StallProbeSeconds", 30f, "Length of the StallProbe window.").Value;
            StallProbe.StallMs = Config.Bind("General", "StallProbeMs", 25f, "A frame longer than this counts as a stall for the StallProbe summary.").Value;
            if (_timeLoads.Value)
            {
                _harmony = new Harmony(Guid);
                LoadTimers.Apply(_harmony, Logger);
                StallProbe.Install(_harmony);
                if (Config.Bind("General", "CountLookups", false,
                    "Diagnostic: count calls + time of file/package lookups during scene loads (lookups_*.csv). Adds overhead; off for baselines.").Value)
                    LookupCounters.Apply(_harmony, Logger, Config.Bind("General", "CountMethods", "",
                        "With CountLookups: comma-separated Type.Method list to count instead of the built-in list (light timing; " +
                        "also splits off calls during which a GC ran). Empty = built-in list.").Value);
                string deep = Config.Bind("General", "DeepProfileTypes", "",
                    "Diagnostic: comma-separated type-name prefixes (e.g. DAZ,AutoCollider). Times every method of those types " +
                    "during scene loads (deep_*.csv). Heavy; empty = off.").Value;
                if (deep.Trim() != "") DeepProfiler.Apply(_harmony, Logger, deep);
            }

            SceneCheck.ScreenshotDelay = Config.Bind("General", "SceneCheckScreenshotSeconds", -1f,
                "Check mode: dump each Person's state when a scene finishes loading (state_*.txt) and take a screenshot " +
                "this many seconds later (shot_*.png). Negative = off.").Value;

            SettingsWindowShots.Parse(Config.Bind("General", "SettingsWindowShots", "",
                "Test: open the Configuration Manager window at seconds after a load with a search text and screenshot it 1.5 s later, "
                + "e.g. 10:PluginManager;16:RealismStack (viewshot_settings_*.png). Empty = off.").Value);

            _startScene = Config.Bind("General", "StartScenePath", "",
                "Benchmark: scene VaM loads at startup instead of the default scene, e.g. Author.Pkg.1:/Saves/scene/x.json. " +
                "Needs VaM's 'skip start screen' option. Empty = off.").Value;
            if (_startScene != "")
            {
                if (_harmony == null) _harmony = new Harmony(Guid);
                _harmony.Patch(AccessTools.Method(typeof(SuperController), "StartScene"),
                    new HarmonyMethod(typeof(ProfilerPlugin).GetMethod(nameof(StartScenePrefix), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)));
                Logger.LogInfo("Start scene overridden: " + _startScene);
            }

            CharacterRunStats.StartAfter = Config.Bind("General", "CharacterRunStatsAfterSeconds", -1f,
                "FastSkin phase 1: seconds after a scene load to start sampling VaM's per-Person timing fields " +
                "(runstats_*.csv). Negative = off.").Value;
            CharacterRunStats.Length = Config.Bind("General", "CharacterRunStatsSeconds", 30f, "Length of that sampling window.").Value;

            FramePhases.StartAfter = Config.Bind("General", "FramePhasesAfterSeconds", -1f,
                "Phase 1b: seconds after a scene load to start writing one row per frame with the main-thread split " +
                "(sync/fixed/physics/update/late/render/plugins, phases_*.csv). Negative = off.").Value;
            FramePhases.Length = Config.Bind("General", "FramePhasesSeconds", 30f, "Length of that window.").Value;
            LightTest.Override = Config.Bind("General", "LightOverride", "",
                "Diagnostic shadow test: PointShadowsOff | ShadowRes:Medium | ShadowRes:High | RenderType:Auto | StrongestOnly | Baseline. " +
                "Applied via VaM's light settings after each scene load, screenshot + restore LightShotSeconds later. Empty = off.").Value.Trim();
            LightTest.ShotAfter = Config.Bind("General", "LightShotSeconds", 42f, "Seconds after load for the LightOverride screenshot + restore.").Value;
            FrameDetail.Enabled = Config.Bind("General", "FrameDetail", false,
                "With FramePhases: also time every Update() (updprof_*.csv) and count camera renders, DrawMesh calls, " +
                "visible renderers/shadow casters and OpenVR GPU time (render_*.csv). Adds overhead.").Value;
            FrameDetail.ByAtomType = Config.Bind("General", "FrameDetailByAtomType", false,
                "Test only, with FrameDetail: also LateUpdate / FixedUpdate timed, and every call summed by its atom's type (atomtypes_*.csv: ms and calls per frame per atom type and method).").Value;
            FrameDetail.AllocSerial = Config.Bind("General", "FrameDetailAllocSerial", false,
                "Test only, with FrameDetailAlloc: every Person runs VaM's non-threaded path during the window, so the garbage of its worker threads lands in the scripts that make it (slower frames).").Value;
            FrameDetail.AllocMethods = Config.Bind("General", "FrameDetailAllocMethods", "",
                "Test only, with FrameDetailAlloc: 'Namespace.Type.Method;...' get their own rows (inclusive), to split one script's garbage.").Value;
            FrameDetail.Alloc = Config.Bind("General", "FrameDetailAlloc", false,
                "With FrameDetail: also the Mono heap growth inside every Update() (alloc_kb_per_frame in updprof_*.csv; Boehm counts whole blocks, so it is a sample that is right on average). CpuBoost: who makes the garbage.").Value;
            ViewShots.After = ViewShots.Parse(Config.Bind("General", "ViewShotsAfterSeconds", "-1",
                "Visual check: seconds after a scene load to save an overall shot (eye pose) + close-ups per Person " +
                "(viewshot_*.png); several = comma list, e.g. 8,20,40. In VR also both eyes as the headset gets them. Negative = off.").Value);
            foreach (var v in Config.Bind("General", "ViewShotsViews", "", "View shots: only these views, comma or + list (overall, face, facelight, body, lHand, rHand, lFoot, rFoot, handlight, earlight, torso; a view of one Person as view_PersonName). Empty = all.").Value.Split(',', ';', '+')) { var t = v.Trim(); if (t.Length > 0) { var l = new List<string>(ViewShots.Views); l.Add(t); ViewShots.Views = l.ToArray(); } }
            { var sz = Config.Bind("General", "ViewShotsSize", "1920x1080", "View shots: picture size WxH.").Value.ToLowerInvariant().Split('x'); int w, h; if (sz.Length == 2 && int.TryParse(sz[0], out w) && int.TryParse(sz[1], out h) && w >= 64 && h >= 64) { ViewShots.W = w; ViewShots.H = h; } }
            ViewShots.Torso = Config.Bind("General", "ViewShotsTorso", false,
                "Visual check (LivingCharacter): the view shots also take each Person's torso in profile (viewshot_*_torso_*.png).").Value;
            SkinDump.After = Config.Bind("General", "SkinDumpAfterSeconds", -1f,
                "Research (SkinShader): seconds after a scene load to write each Person's skin zones, shaders, textures and " +
                "params (skins_*.txt). Read-only. Negative = off.").Value;
            SceneCheck.AnatomyTestAfter = Config.Bind("General", "AnatomyTestAfterSeconds", -1f,
                "Test (PackageIndex SyncAnatomyOnce; changes the Persons' clothing in this run): seconds after a scene load to put an item marked " +
                "'disable anatomy' on each Person, run VaM's RemoveAllClothing, and log the anatomy state after each step. Negative = off.").Value;
            HarmonyReport.After = Config.Bind("General", "HarmonyReportAfterSeconds", -1f,
                "Compatibility: seconds after the first scene load to list every method patched at runtime and its owners (harmony_report_*.txt; shared methods first) and the hash of the Assembly-CSharp.dll VaM runs on. Read-only. Negative = off.").Value;
            LifeSurvey.After = Config.Bind("General", "LifeSurveyAfterSeconds", -1f,
                "Research (LivingCharacter): seconds after a scene load to write what VaM itself offers per Person for eyes, eyelids and " +
                "breathing (life_survey_*.txt). Read-only. Negative = off.").Value;
            FrameCap.Fps = Config.Bind("General", "FrameCapFps", 0f,
                "Test rule: cap the frame rate (e.g. 90 = like a real 90 Hz headset, lower load). Works in VR too " +
                "(the null driver does not pace frames). 0 = off.").Value;
            SkinBoundsTest.Mode = Config.Bind("General", "SkinBounds", "",
                "Test: Bones = every frame give each Person's skin mesh the box around its bones + margin instead of " +
                "VaM's 10 km box, so Unity culls lights and shadow renders that cannot reach the Person. All = also the wrapped items " +
                "(clothing, hair items). Survey = change nothing, only log the bounds VaM uses. Runtime only. Empty = off.").Value.Trim();
            SkinBoundsTest.MarginCm = Config.Bind("General", "SkinBoundsMarginCm", 30f, "SkinBounds: margin around the bones' box in cm (x the Person's scale).").Value;
            SkinBoundsTest.WrapMarginCm = Config.Bind("General", "SkinBoundsWrapMarginCm", 60f, "SkinBounds All: margin for wrapped items in cm (long hair, loose clothing).").Value;
            SkinBoundsTest.LogAfter = Config.Bind("General", "SkinBoundsLogSeconds", 20f, "SkinBounds: seconds after a load to log each Person's box and which lights reach it. Negative = no log.").Value;
            if (SkinBoundsTest.On) SkinBoundsTest.Install(_harmony ?? (_harmony = new Harmony(Guid)));
            SceneOverlay.Path = Config.Bind("General", "SceneOverlay", "",
                "Test scenes: a VamPerf overlay scene file (only our own built-in atoms; absolute path " +
                "or relative to VaM's folder) whose atoms are added after every scene load, on top of the loaded scene. Empty = off.").Value.Trim();
            SceneOverlay.Delay = Config.Bind("General", "SceneOverlayDelaySeconds", 1f, "SceneOverlay: seconds after the scene load before the atoms are added.").Value;
            BrowserTest.After = Config.Bind("General", "SceneBrowserTestAfterSeconds", -1f,
                "Test: seconds after the first scene load at which the Load Scene browser is opened, switched to the list of all scenes, paged, closed, " +
                "opened again and closed, each step timed (log + browser_*.csv). Negative = off.").Value;
            if (BrowserTest.After >= 0) BrowserTest.Apply(_harmony ?? (_harmony = new Harmony(Guid)), Logger);
            if (Config.Bind("General", "RuntimeHandleCheck", false,
                "Test: one check at start of what this runtime does with FileStream.SafeFileHandle (see HandleCheck.cs); writes one log line.").Value)
                HandleCheck.Run(Logger, OutDir);
            float dma = Config.Bind("General", "DrawMeshAllocAfterSeconds", -1f,
                "Test: seconds after start for one check whether Graphics.DrawMesh makes garbage (DrawMeshAlloc.cs; -1 = off).").Value;
            if (dma >= 0f) DrawMeshAlloc.Begin(Logger, dma);
            PluginCompat.Survey = Config.Bind("General", "PluginSurvey", "",
                "Test (plugin compatibility): package name fragments, '+' between them. At the first scene load the plugin files VaM's own package index lists " +
                "under Custom/Scripts for those packages (file names only) and every plugin manager are written to plugin_survey.txt. Empty = off.").Value.Trim();
            PluginCompat.Entries = Config.Bind("General", "PluginCompat", "",
                "Test (plugin compatibility): 'seconds@target@url', '+' between entries. At that time after the first load the plugin file is added like the Plugins tab " +
                "does it; target = an atom's name, F / M (first female / male Person), New:<AtomType>, or Manager:<part of a plugin manager's name> (scene / session " +
                "plugins, see the survey). VaM's own permission question is answered 'once'. Result line in the log + plugincompat_<date>.txt. Empty = off.").Value.Trim();
            PluginCompat.WatchSeconds = Config.Bind("General", "PluginCompatWatchSeconds", 25f, "PluginCompat: seconds each added plugin is watched before its result line.").Value;
            PluginCompat.RemoveAfter = Config.Bind("General", "PluginCompatRemoveAfter", false, "PluginCompat: remove each plugin again after its watch (its row's Remove button) and wait 6 s, so several plugins can be tested one after the other in one start.").Value;
            PluginCompat.OpenUi = Config.Bind("General", "PluginCompatOpenUI", true, "PluginCompat: 3 s after a plugin's scripts started, open each script's custom UI (closed again at the end of the watch).").Value;
            PluginCompat.ProbeClasses = Config.Bind("General", "PluginCompatProbe", "", "PluginCompat: script class names ('+' between them) whose switches, sliders and choosers are moved once and put back after the watch, with a snapshot of VaM's settings and of the enabled scripts / renderers / lights around each move (the log says what each control changes).").Value.Trim();
            PluginCompat.ProbeOnly = Config.Bind("General", "PluginCompatProbeOnly", "", "PluginCompatProbe: only controls whose name contains one of these texts ('+' between them); empty = every control.").Value.Trim();
            PluginCompat.ProbeSeconds = Config.Bind("General", "PluginCompatProbeSeconds", 150f, "PluginCompatProbe: time limit per plugin.").Value;
            if (PluginCompat.On) PluginCompat.Apply(_harmony ?? (_harmony = new Harmony(Guid)), Logger);
            AtomBuild.On = Config.Bind("General", "AtomBuild", false,
                "Diagnostic (v0.5): time the creation of every atom during scene loads (asset bundle wait, AddAtom, InitAtom) and every load step's frames (atombuild_*.csv).").Value;
            AtomBuild.Detail = Config.Bind("General", "AtomBuildDetail", false,
                "With AtomBuild: also the own time of every MonoBehaviour's Awake / OnEnable / Start / Update / LateUpdate / FixedUpdate and of every coroutine step of VaM's code during loads. Some thousand patches: slower start.").Value;
            if (AtomBuild.On) AtomBuild.Apply(_harmony ?? (_harmony = new Harmony(Guid)), Logger);
            TextureTimes.On = Config.Bind("General", "TextureTimes", false,
                "Diagnostic (v0.5): per image that goes through VaM's loader, the time on its worker thread, the wait for the main thread and the main-thread time (texturetimes_*.csv + a log summary 10 s after each load and at exit).").Value;
            if (TextureTimes.On) TextureTimes.Apply(_harmony ?? (_harmony = new Harmony(Guid)), Logger);
            if (FramePhases.StartAfter >= 0) FramePhases.Install(gameObject, _harmony ?? (_harmony = new Harmony(Guid)));
            _lockNavigation = Config.Bind("General", "LockNavigation", false,
                "Test: keep VaM's desktop camera where the scene put it (SuperController.disableNavigation, every frame). Mouse wheel or keys " +
                "that reach the VaM window while someone works at the PC would move the camera. Runtime only.").Value;
            foreach (var step in Config.Bind("General", "CameraYawSteps", "",
                "Test: turn VaM's desktop camera on the spot at seconds after a scene load, 'seconds:degrees' joined by '+', e.g. 25:180+45:-180 " +
                "(look away, then back). For checks of what happens to things that leave the view. Runtime only.").Value.Split(new[] { '+', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = step.Split(':'); float at, deg;
                if (kv.Length == 2 && float.TryParse(kv[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out at)
                    && float.TryParse(kv[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out deg))
                    _yawSteps.Add(new KeyValuePair<float, float>(at, deg));
            }
            if (FrameCap.On)
            {
                Logger.LogInfo("frame cap: " + FrameCap.Fps + " fps, wait in " + FrameCap.Install());
                AppDomain.CurrentDomain.SetData("VamPerf.Test.FrameCapFps", FrameCap.Fps); // SmartShadows: a capped desktop frame is paced
            }

            // Benchmark of a session: after each finished load, wait, then load the next scene in this list.
            foreach (var s in Config.Bind("General", "NextScenes", "",
                "Benchmark: ';'-separated scenes loaded one after another (same session) after the start scene. Empty = off.").Value.Split(';'))
                if (s.Trim() != "") _nextScenes.Enqueue(s.Trim());
            _nextSceneDelay = Config.Bind("General", "NextSceneDelaySeconds", 20f, "Seconds between a finished load and the next NextScenes load.").Value;

            Logger.LogInfo("VamPerf Profiler running. Output: " + file);
        }

        private static string _startScene;
        private static bool _lockNavigation;
        private static readonly Queue<string> _nextScenes = new Queue<string>();
        private static float _nextSceneDelay;

        /// <summary>Called by LoadTimers when a scene finished loading.</summary>
        internal static void OnSceneLoaded()
        {
            if (_nextScenes.Count > 0 && Instance != null) Instance.StartCoroutine(LoadNext(_nextScenes.Dequeue()));
            if (_yawSteps.Count > 0 && Instance != null) Instance.StartCoroutine(YawSteps());
            if (TextureTimes.On && Instance != null) Instance.StartCoroutine(TextureReport());
        }

        private static readonly List<KeyValuePair<float, float>> _yawSteps = new List<KeyValuePair<float, float>>();

        // CameraYawSteps: turn the viewer (desktop camera, or the head in a headset) around its own position (the rig turns, the camera stays where it is)
        private static System.Collections.IEnumerator YawSteps()
        {
            float t0 = Time.realtimeSinceStartup;
            foreach (var kv in _yawSteps)
            {
                while (Time.realtimeSinceStartup - t0 < kv.Key) yield return null;
                var sc = SuperController.singleton;
                var mon = sc != null ? sc.MonitorCenterCamera : null;   // desktop: VaM's monitor camera; headset: the head (untested in VR)
                Transform cam = mon != null && mon.isActiveAndEnabled ? mon.transform : (sc != null && sc.centerCameraTarget != null ? sc.centerCameraTarget.transform : null);
                if (cam == null || sc.navigationRig == null) { Instance.Logger.LogWarning("CameraYawSteps: no desktop camera rig"); yield break; }
                sc.navigationRig.RotateAround(cam.position, Vector3.up, kv.Value);
                var p = cam.position; var e = cam.eulerAngles;
                Instance.Logger.LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "camera turned {0:F0} deg at {1:F0} s: now at ({2:F3}, {3:F3}, {4:F3}) rot ({5:F2}, {6:F2}, {7:F2})", kv.Value, kv.Key, p.x, p.y, p.z, e.x, e.y, e.z));
            }
        }

        private static System.Collections.IEnumerator TextureReport()
        {
            float until = Time.realtimeSinceStartup + 10f;
            while (Time.realtimeSinceStartup < until) yield return null;
            TextureTimes.Report("after the load");
        }

        private static System.Collections.IEnumerator LoadNext(string path)
        {
            float until = Time.realtimeSinceStartup + _nextSceneDelay;
            while (Time.realtimeSinceStartup < until) yield return null;
            Instance.Logger.LogInfo("Loading next scene: " + path);
            SuperController.singleton.Load(path);
        }

        private static bool StartScenePrefix(SuperController __instance)
        {
            __instance.Load(_startScene);
            return false; // skip the default scene
        }

        private void FixedUpdate() { CharacterRunStats.OnFixedUpdate(); }

        private void Update()
        {
            CharacterRunStats.OnUpdate();
            StallProbe.OnUpdate();
            AtomHalving.OnUpdate();
            if (AtomBuild.On) AtomBuild.OnFrame(Time.unscaledDeltaTime);
            if (_lockNavigation)
            {
                var sc = SuperController.singleton;
                if (sc != null && !sc.disableNavigation) sc.disableNavigation = true;
                var gso = MeshVR.GlobalSceneOptions.singleton;
                if (gso != null && !gso.disableNavigation) gso.disableNavigation = true;
            }
            if (_csv == null) return;
            var dt = Time.unscaledDeltaTime;
            _frameMs.Add(dt * 1000f);
            _timer += dt;
            if (_timer >= _interval.Value) { Report(); _timer = 0f; }
        }

        private void Report()
        {
            int n = _frameMs.Count;
            if (n == 0) return;

            _frameMs.Sort();
            float sum = 0f;
            for (int i = 0; i < n; i++) sum += _frameMs[i];
            float avg = sum / n;

            int gcNow = GC.CollectionCount(0);
            int gcDelta = gcNow - _gcAtLastReport;
            _gcAtLastReport = gcNow;

            double heapMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
            bool vr = UnityEngine.XR.XRSettings.enabled;
            // VR frames are tied to the headset refresh, so fps hides problems: count frames that took longer than
            // 1.5x the frame budget (= a missed refresh, the compositor reprojects). -1 on desktop.
            float hz = vr ? UnityEngine.XR.XRDevice.refreshRate : 0f;
            double missedPct = -1;
            if (hz > 0)
            {
                float limit = 1.5f * 1000f / hz;
                int missed = 0;
                for (int i = n - 1; i >= 0 && _frameMs[i] > limit; i--) missed++; // list is sorted
                missedPct = 100.0 * missed / n;
            }

            string row = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:HH:mm:ss},{1},{2:F1},{3:F2},{4:F2},{5:F2},{6:F2},{7:F2},{8},{9:F0},{10},{11:F0},{12:F2}",
                DateTime.Now, n, 1000f / avg, avg, P(0.50f), P(0.95f), P(0.99f), _frameMs[n - 1],
                gcDelta, heapMb, vr, hz, missedPct);
            _csv.WriteLine(row);
            _csv.Flush();

            Logger.LogInfo(string.Format("fps {0:F0} | avg {1:F1}ms p95 {2:F1}ms p99 {3:F1}ms max {4:F1}ms | GC {5} | heap {6:F0}MB",
                1000f / avg, avg, P(0.95f), P(0.99f), _frameMs[n - 1], gcDelta, heapMb));

            _frameMs.Clear();
        }

        // Percentile on the already-sorted list
        private float P(float q)
        {
            int idx = (int)Math.Ceiling(q * _frameMs.Count) - 1;
            if (idx < 0) idx = 0;
            if (idx >= _frameMs.Count) idx = _frameMs.Count - 1;
            return _frameMs[idx];
        }

        private void OnApplicationQuit() { FrameCap.End(); try { FramePhases.End(); } catch { } try { TextureTimes.Report("until exit"); } catch { } }

        private void OnDestroy()
        {
            FrameCap.End();
            try { SkinBoundsTest.RestoreAll(); } catch { }
            try { Report(); } catch { }
            _csv?.Dispose();
            _harmony?.UnpatchSelf();
        }
    }
}
