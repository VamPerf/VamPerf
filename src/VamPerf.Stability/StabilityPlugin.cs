using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using VamPerf.PackageIndex;

namespace VamPerf.Stability
{
    /// <summary>
    /// Stability (v0.4, off by default). Runtime only: nothing of VaM is changed on disk, nothing is written into a scene.
    /// Parts, each with its own switch:
    /// - MissingPackages: at every scene load, the packages the scene names that are not installed (or disabled, or
    ///   replaced by another version), by VaM's own resolution rules; log + BepInEx\VamPerf\missing_packages.txt.
    /// - PhysicsSettle: holds VaM's own simulation reset a little longer after a load and limits body speed for the
    ///   first moments, so Persons that load touching each other do not jump.
    /// - ExplosionGuard: a Person whose body parts get absurdly fast (or not-a-number) gets VaM's own physics reset
    ///   (the one behind "Reset Physics"), its controls left where they are.
    /// - MemoryReport: memory numbers after every load (it changes nothing).
    /// - FastBrowser: file browsers build the shown page first, the rest in the background.
    /// - FasterLoad: Unity's background loading at high priority while a scene loads.
    /// - Autosave: the scene written every few minutes into Saves\scene\VamPerf_autosave (rotating slots, flushed to
    ///   the disk), and a notice after a session that did not end normally.
    /// Always (module on): the load steps timed (LoadPhases) and the load status for a loading screen, published as
    /// AppDomain data (see LoadStatus).
    /// </summary>
    [BepInPlugin(Guid, "VamPerf Stability", "1.0.0")]
    public class StabilityPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.stability";
        internal static string OutDir;
        internal static BepInEx.Logging.ManualLogSource Log;

        private bool _on, _wasLoading;
        private bool _pendingScan, _clearOnly, _merge, _hooked, _steps = true;
        private static StabilityPlugin _self;
        private MissingPackages _missing;
        private PhysicsCalm _calm;
        private MemoryReport _memory;
        private Autosave _autosave;
        private LoadBoost _boost;
        private FasterTextures _textures;
        private AtomPreload _preload;
        private PersonPreload _persons;
        private StartScene _start;
        private GetMissing _getMissing;
        private HiddenGc _gc;
        private SimpleJSON.JSONNode _lastScanned;
        // hub: BepInEx\VamPerf\status\Stability.json; parts by their [Parts] names ("the physics part" = PhysicsSettle / ExplosionGuard)
        private VamPerf.Shared.ModuleStatus _status;
        private readonly HashSet<string> _reported = new HashSet<string>();
        private static string PartName(string what) { return what == "the physics part" ? "PhysicsSettle / ExplosionGuard" : what; }
        private void PartState(string what, string state, string why = "") { if (_status == null) return; _reported.Add(PartName(what)); _status.Part(PartName(what), state, why); }
        internal static void Report(string part, string state, string why) { if (_self != null) _self.PartState(part, state, why); } // a part that switches itself off later

        private void Awake()
        {
            _self = this;
            Log = Logger;
            OutDir = Path.Combine(Paths.BepInExRootPath, "VamPerf");
            _status = new VamPerf.Shared.ModuleStatus("Stability", Info.Metadata.Version.ToString());
            if (!Config.Bind("General", "Enabled", false, "Turn Stability on/off (off by default).").Value) { Logger.LogInfo("Stability disabled in config."); _status.Set(VamPerf.Shared.ModuleStatus.Off, "Switched off in its settings."); return; }
            Directory.CreateDirectory(OutDir);
            bool missing = Config.Bind("Parts", "MissingPackages", true, "At every scene load, list the packages the scene needs that are not installed, disabled, or replaced by another version (log + BepInEx\\VamPerf\\missing_packages.txt). Reads only.").Value;
            bool settle = Config.Bind("Parts", "PhysicsSettle", false, "After a scene load, keep VaM's simulation reset a little longer and limit body speed for the first moments.").Value;
            bool guard = Config.Bind("Parts", "ExplosionGuard", false, "Reset the physics of a Person whose body parts get absurdly fast (VaM's own Reset Physics, controls stay).").Value;
            bool memory = Config.Bind("Parts", "MemoryReport", false, "Memory numbers after every scene load (log + BepInEx\\VamPerf\\memory_*.csv). Changes nothing.").Value;
            bool autosave = Config.Bind("Parts", "Autosave", false, "Write the scene every few minutes into Saves\\scene\\VamPerf_autosave and tell after a session that did not end normally.").Value;
            bool browser = Config.Bind("Parts", "FastBrowser", false, "File browsers (Load Scene and the others) build the buttons of the page that is shown first and the rest in the background, instead of one per file of the whole list before anything shows. Stays off when another plugin already changes the file browser.").Value;
            bool faster = Config.Bind("Parts", "FasterLoad", false, "During a scene load, let Unity hand background-loaded data (asset bundles of atoms and CustomUnityAssets) to the main thread for up to 50 ms per frame instead of 4 (Application.backgroundLoadingPriority High; the value from before comes back when the load ends).").Value;
            bool motionLog = Config.Bind("Debug", "MotionLog", false, "Write body speeds of every Person for some seconds after each load and each test kick (BepInEx\\VamPerf\\motion_*.csv).").Value;
            FastBrowser.BudgetMs = Config.Bind("FastBrowser", "BackgroundMsPerFrame", 3f, new ConfigDescription("While a browser is open, the buttons of the pages that are not shown yet are built in the background, this many milliseconds per frame. 0 = only when a page is shown.", new AcceptableValueRange<float>(0f, 20f))).Value;

            FastBrowser.TestFailAtSync = Config.Bind("Test", "BrowserFailAtSync", -1, "Test only: FastBrowser fails on purpose at this page layout (counted from 1), to check that VaM then rebuilds the lists itself. -1 = off.").Value;
            Compat.Check(Logger);
            // every part on its own: one that cannot start is left out, the others run
            if (missing) StartPart("MissingPackages", () => _missing = new MissingPackages(Config));
            if (settle || guard || motionLog) StartPart("the physics part", () => _calm = new PhysicsCalm(Config, settle, guard, motionLog));
            if (memory) StartPart("MemoryReport", () => _memory = new MemoryReport(Config));
            if (autosave) StartPart("Autosave", () => _autosave = new Autosave(Config));
            // the hub's "download all missing packages" (VaM's own Hub downloader); while it runs no start scene is loaded
            if (Config.Bind("Parts", "GetMissing", true, "Download the missing packages with VaM's own Hub downloader when the VamPerf hub asks for it (BepInEx\\VamPerf\\get_missing.txt, written by its 'Get missing packages' button; progress in get_missing_status.json). Does nothing without that file; the file is deleted when VaM starts.").Value)
                StartPart("GetMissing", () => _getMissing = GetMissing.Take(new Harmony(Guid + ".getmissing")));
            // after Autosave: a pending crash-recovery load wins over the hub's start scene
            if (Config.Bind("Parts", "StartScene", true, "Load the scene the VamPerf hub asks for (BepInEx\\VamPerf\\start_scene.txt, written by its Play scene button) once VaM is up (also with VaM's start screen on). Does nothing without that file; the file is deleted when VaM starts.").Value)
                StartPart("StartScene", () => _start = new StartScene((_autosave != null && _autosave.RecoveryLoadPending) || (_getMissing != null && _getMissing.Active)));
            if (faster) { _boost = new LoadBoost(); PartState("FasterLoad", VamPerf.Shared.ModuleStatus.Running); }
            if (Config.Bind("Parts", "HiddenGC", false, "After a scene load, once its textures are in, run Mono's full garbage collection (~0.5 s with VaM's heap) while the loading screen is still up, so VaM's own collection does not freeze the scene a few seconds after it shows. Meant for use with VamPerf SmartLoading; off by default.").Value)
                StartPart("HiddenGC", () => _gc = new HiddenGc());
            if (Config.Bind("Parts", "PreloadAtomAssets", false, "Right after VaM's start, load the asset bundles of the atom types in [PreloadAtomAssets] Types (default: Person), so the first scene does not wait for them.").Value)
                StartPart("PreloadAtomAssets", () => _preload = new AtomPreload(Config));
            if (Config.Bind("Parts", "PreloadPersons", false, "Opt-in: a few seconds after VaM's start, build [PreloadPersons] Count Person atoms ahead and hand them to VaM's own atom pool, so the next scene that needs a new Person takes a ready one (each costs a freeze of about 4 s right after the start, and its memory). Off by default.").Value)
                StartPart("PreloadPersons", () => _persons = new PersonPreload(Config));
            if (Config.Bind("Parts", "FasterTextures", false, "Textures and browser thumbnails arrive sooner: a few worker threads prepare images ahead of VaM's single one (through VaM's own loader code), and more than one finished image is taken per frame (thumbnails always, textures while a scene loads). See [FasterTextures].").Value)
                StartPart("FasterTextures", () => _textures = new FasterTextures(Config, new Harmony(Guid + ".textures")));
            _on = true;
            // the hooks last: they act only on a module that is up (_on)
            try
            {
                var m = Compat.Find(Logger, typeof(SuperController), "LoadCo", typeof(IEnumerator), typeof(bool), typeof(bool));
                if (m != null)
                {
                    new Harmony(Guid).Patch(m, new HarmonyMethod(typeof(StabilityPlugin).GetMethod(nameof(LoadCoPrefix), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)));
                    _hooked = true;
                    var st = Compat.Find(Logger, typeof(SuperController), "UpdateLoadingStatus", typeof(void), typeof(string));
                    if (st != null) { new Harmony(Guid + ".phases").Patch(st, null, new HarmonyMethod(typeof(StabilityPlugin).GetMethod(nameof(StatusPostfix), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic))); }
                }
            }
            catch (Exception e) { Logger.LogWarning("load hook not set (" + e.Message + "): scene loads are noticed one frame later"); }
            if (browser)
            {
                try { browser = FastBrowser.Apply(new Harmony(Guid + ".browser"), Logger); PartState("FastBrowser", browser ? VamPerf.Shared.ModuleStatus.Running : VamPerf.Shared.ModuleStatus.StoodDown, browser ? "" : "VaM's file browser is not as expected (another VaM build?)."); }
                catch (Exception e) { browser = false; Logger.LogWarning("fast browser not set up: " + e.Message); PartState("FastBrowser", VamPerf.Shared.ModuleStatus.Failed, "Could not start: " + e.Message); }
            }
            Logger.LogInfo("Stability on: MissingPackages " + (_missing != null) + ", PhysicsSettle " + (settle && _calm != null) + ", ExplosionGuard " + (guard && _calm != null) + ", MemoryReport " + (_memory != null)
                + ", Autosave " + (_autosave != null) + ", FastBrowser " + browser + ", FasterLoad " + (_boost != null) + ", FasterTextures " + (_textures != null) + ", PreloadAtomAssets " + (_preload != null) + ", PreloadPersons " + (_persons != null) + ", StartScene " + (_start != null) + ", HiddenGC " + (_gc != null) + ", GetMissing " + (_getMissing != null ? "requested" : "idle") + (_hooked ? "" : " (no load hook)"));
            _status.Set(VamPerf.Shared.ModuleStatus.Running, _hooked ? "" : "Scene loads are noticed one frame late (VaM's load method not as expected).");
        }

        private void StartPart(string what, Action create)
        {
            try { create(); PartState(what, VamPerf.Shared.ModuleStatus.Running); }
            catch (Exception e) { Logger.LogError(what + " could not start and stays off: " + e); PartState(what, VamPerf.Shared.ModuleStatus.Failed, "Could not start: " + e.Message); }
        }

        // One part's work for this frame. A part that throws is switched off for the session (its clean-up run), the others go on.
        // The lambdas take the plugin (p) and capture nothing, so the compiler keeps them: no garbage per frame.
        private void Run(string what, Action<StabilityPlugin> work, Action<StabilityPlugin> off)
        {
            try { work(this); }
            catch (Exception e)
            {
                Logger.LogError(what + " stopped for this session: " + e);
                try { off(this); } catch { }
                if (_reported.Contains(PartName(what))) PartState(what, VamPerf.Shared.ModuleStatus.Failed, "Stopped for this session after an error.");
            }
        }

        // SuperController.LoadCo(bool clearOnly, bool loadMerge): the start of every scene load (and of "new scene" = clearOnly).
        private static void LoadCoPrefix(SuperController __instance, bool clearOnly, bool loadMerge)
        {
            if (_self == null || !_self._on) return;
            _self._pendingScan = true;
            _self._clearOnly = clearOnly;
            _self._merge = loadMerge;
            try
            {
                if (_self._steps) LoadPhases.Begin();
                if (_self._boost != null) _self._boost.OnLoadStart();
            }
            catch (Exception e) { Log.LogWarning("load start: " + e.Message); }
        }

        private static void StatusPostfix(string txt) { try { LoadPhases.Status(txt); } catch { } }

        internal static void Banner(string text, float seconds)
        {
            if (_self != null) BannerGui.Show(_self.gameObject, text, seconds);
        }

        // this frame, for the parts (Run)
        private SuperController _sc;
        private bool _loading, _began, _ended;
        private float _now;

        private void Update()
        {
            if (!_on) return;
            var sc = SuperController.singleton;
            if (sc == null) return;
            bool loading, started, ended;
            float now = Time.realtimeSinceStartup;
            try { loading = sc.isLoading; }
            catch (Exception e) { StopAll("reading VaM's state failed: " + e); return; }
            started = loading && !_wasLoading; ended = !loading && _wasLoading;
            _wasLoading = loading;
            _sc = sc; _loading = loading; _began = started; _ended = ended; _now = now;

            if (started && !_hooked)
            {
                // without the hook a "new scene" cannot be told from a load: scan only when VaM parsed a new file
                _pendingScan = true; _merge = false;
                _clearOnly = ReferenceEquals(sc.loadJson, _lastScanned);
                if (_steps) Run("the load step timer", p => LoadPhases.Begin(), p => p._steps = false);
                if (_boost != null) Run("FasterLoad", p => p._boost.OnLoadStart(), p => { p._boost.OnLoadEnd(); p._boost = null; });
            }
            if (started) LoadStatus.Begin();
            if (started && _gc != null) _gc.OnLoadStart(_clearOnly);
            if (_pendingScan && loading)
            {
                _pendingScan = false;
                if (_missing != null) LoadStatus.Missing = new string[0]; // empty = scanned, nothing missing; null = no scan (part off)
                if (_missing != null && !_clearOnly) { _lastScanned = sc.loadJson; Run("MissingPackages", p => p._missing.Scan(p._sc, p._merge), p => p._missing = null); }
            }
            if (ended)
            {
                if (_steps) Run("the load step timer", p => LoadPhases.End(p._sc.LoadedSceneName ?? ""), p => p._steps = false);
                if (_boost != null) Run("FasterLoad", p => p._boost.OnLoadEnd(), p => p._boost = null);
            }
            if (_steps) Run("the texture timer", p => LoadPhases.Tick(p._loading, p._now), p => { p._steps = false; LoadPhases.StopTextures(); });
            FastBrowser.Tick();
            if (_preload != null) Run("PreloadAtomAssets", p => p._preload.Update(p._sc, p._loading), p => { var a = p._preload; p._preload = null; a.Close(); });
            if (_persons != null) Run("PreloadPersons", p => p._persons.Update(p._sc, p._loading, p), p => { var a = p._persons; p._persons = null; a.Close(p._sc); });
            if (_textures != null) { _textures.Loading = loading || (_calm != null && _calm.Holding); _textures.Update(now); }

            if (_calm != null)
                Run("the physics part", p =>
                {
                    if (p._began) p._calm.OnLoadStart(p._sc);
                    if (p._ended) p._calm.OnLoadEnd(p._sc, p._now);
                    p._calm.Update(p._sc, p._loading, p._now);
                }, p => p.StopCalm());
            if (_memory != null)
                Run("MemoryReport", p => { if (p._ended) p._memory.OnLoadEnd(p._sc, p._now); p._memory.Update(p._sc, p._loading, p._now); }, p => p._memory = null);
            if (_autosave != null)
                Run("Autosave", p =>
                {
                    if (p._began) p._autosave.OnLoadStart();
                    if (p._ended) p._autosave.OnLoadEnd(p._sc, p._now);
                    p._autosave.Update(p._sc, p._loading, p._now);
                }, p => { p._autosave = null; Banner("VamPerf autosave stopped after an error (see the BepInEx log): no more autosaves in this session.", 15f); });
            if (_start != null)
                Run("StartScene", p => p._start.Update(p._sc, p._loading, p._now), p => p._start = null);
            bool settling = _calm != null && _calm.Holding;
            if (_gc != null) Run("HiddenGC", p => p._gc.Update(p._loading, p._calm != null && p._calm.Holding, p._now), p => { var g = p._gc; p._gc = null; g.Close(); });
            if (_getMissing != null) Run("GetMissing", p => { if (p._began) p._getMissing.OnLoadStart(); if (p._ended) p._getMissing.OnLoadEnd(p._now); p._getMissing.Update(p._loading, p._now, p._autosave != null && p._autosave.RecoveryLoadPending); }, p => { var g = p._getMissing; p._getMissing = null; g.Close(); });
            try { LoadStatus.Publish(sc, loading, settling, _gc != null && _gc.Holding); } catch { }
        }

        // VaM's own start scene: SuperController.StartScene loads it in Play mode and clears its name at once
        internal static bool OwnStartScene(SuperController sc) { return string.IsNullOrEmpty(sc.LoadedSceneName) && sc.gameMode == SuperController.GameMode.Play; }

        // VaM has started and waits for no answer (first start, moving old files, removing old folders): a load would close that question
        internal static bool VamReady(SuperController sc)
        {
            return sc.assetManagerReady && (UserPreferences.singleton == null || !UserPreferences.singleton.firstTimeUser)
                && (sc.migratePathsPanel == null || !sc.migratePathsPanel.gameObject.activeInHierarchy) && (sc.obsoletePathsPanel == null || !sc.obsoletePathsPanel.gameObject.activeInHierarchy);
        }

        private void StopCalm()
        {
            var c = _calm; _calm = null;
            if (c != null) c.ReleaseAll();
        }

        private void StopAll(string why)
        {
            _on = false;
            Logger.LogError("Stability stopped for this session: " + why);
            if (_status != null) _status.Set(VamPerf.Shared.ModuleStatus.Failed, "Stopped for this session after an error; every part handed back.");
            try { StopCalm(); } catch { }
            // parts with state of their own: FasterTextures (its "a scene loads" flag and workers), the two preloads (a raised
            // loading priority, Persons standing in the scene)
            try { if (_textures != null) { var t = _textures; _textures = null; t.Close(); } } catch { }
            try { if (_preload != null) { var p = _preload; _preload = null; p.Close(); } } catch { }
            try { if (_persons != null) { var p = _persons; _persons = null; p.Close(SuperController.singleton); } } catch { }
            try { if (_boost != null) _boost.OnLoadEnd(); } catch { }
            try { if (_gc != null) _gc.Close(); } catch { }
            try { if (_getMissing != null) _getMissing.Close(); } catch { }
            try { LoadStatus.End(); } catch { }
        }

        private void FixedUpdate()
        {
            if (!_on || _calm == null) return;
            try { _calm.FixedUpdate(SuperController.singleton); }
            catch (Exception e)
            {
                Logger.LogError("the physics part stopped for this session: " + e);
                PartState("the physics part", VamPerf.Shared.ModuleStatus.Failed, "Stopped for this session after an error.");
                try { StopCalm(); } catch { }
            }
        }

        private void OnApplicationQuit() { Shutdown(); }
        private void OnDestroy() { Shutdown(); }
        private bool _down;
        private void Shutdown()
        {
            if (_down) return;
            _down = true;
            try { if (_calm != null) _calm.Close(); } catch { }
            try { if (_autosave != null) _autosave.OnQuit(); } catch { }
            try { if (_getMissing != null) _getMissing.Close(); } catch { }
            try { Autosave.RemoveMarker(); } catch { } // also when the autosave part stopped earlier: a normal end must never look like a crash
            // parts with state of their own: FasterTextures (its "a scene loads" flag and workers), the two preloads (a raised
            // loading priority, Persons standing in the scene)
            try { if (_textures != null) { var t = _textures; _textures = null; t.Close(); } } catch { }
            try { if (_preload != null) { var p = _preload; _preload = null; p.Close(); } } catch { }
            try { if (_persons != null) { var p = _persons; _persons = null; p.Close(SuperController.singleton); } } catch { }
            try { if (_boost != null) _boost.OnLoadEnd(); } catch { }
            try { if (_textures != null) _textures.Close(); } catch { }
            try { if (_preload != null) _preload.Close(); } catch { }
            LoadStatus.End();
        }


        /// <summary>One or more lines added to a text file of ours; a failure is logged once per file and never stops anything.</summary>
        internal static void Append(string file, string lines)
        {
            try { File.AppendAllText(file, lines + "\r\n"); }
            catch (Exception e) { if (_appendFailed.Add(file)) Log.LogWarning("could not write " + Path.GetFileName(file) + ": " + e.Message); }
        }
        private static readonly HashSet<string> _appendFailed = new HashSet<string>();

        internal static string Stamp() { return DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture); }
        internal static string F(float v, string fmt) { return v.ToString(fmt, CultureInfo.InvariantCulture); }
    }

    /// <summary>
    /// Load status for a loading screen in another DLL (no reference between the DLLs): AppDomain data, written on Unity's
    /// main thread, read with AppDomain.CurrentDomain.GetData (null = this module is absent or off).
    ///   VamPerf.Load.Active   bool      true from the start of a scene load until the scene is ready (incl. our physics settle and HiddenGC)
    ///   VamPerf.Load.Phase    string    VaM's own status text ("Loading Atom X", ...), then "Settling physics", then "Finishing" (HiddenGC)
    ///   VamPerf.Load.Progress float     0..1 (VaM's loading slider; 1 while settling)
    ///   VamPerf.Load.Missing  string[]  packages the scene needs that are missing or disabled (empty = none; null = not scanned)
    ///   VamPerf.Load.Settling bool      our physics settle is holding the simulation
    /// </summary>
    internal static class LoadStatus
    {
        public static string[] Missing;
        private static bool _active;
        private static string _phase;
        private static float _progress = -1f;
        private static bool _settling;

        public static void Begin()
        {
            Missing = null;
            AppDomain.CurrentDomain.SetData("VamPerf.Load.Missing", null);
            Set(true, "Loading", 0f, false);
        }

        public static void Publish(SuperController sc, bool loading, bool settling, bool finishing)
        {
            if (!_active && !loading) return;
            if (!loading && !settling && !finishing) { End(); return; }
            string phase = _phase;
            float progress = _progress;
            if (loading)
            {
                if (sc.loadingTextStatus != null && !string.IsNullOrEmpty(sc.loadingTextStatus.text)) phase = sc.loadingTextStatus.text;
                var s = sc.loadingProgressSlider;
                if (s != null && s.maxValue > 0f) progress = Mathf.Clamp01(s.value / s.maxValue);
            }
            else { phase = settling ? "Settling physics" : "Finishing"; progress = 1f; }
            Set(true, phase, progress, settling && !loading);
            if (Missing != null) AppDomain.CurrentDomain.SetData("VamPerf.Load.Missing", Missing);
        }

        public static void End()
        {
            if (!_active) return;
            Set(false, null, 1f, false);
        }

        private static void Set(bool active, string phase, float progress, bool settling)
        {
            var d = AppDomain.CurrentDomain;
            if (active != _active) { _active = active; d.SetData("VamPerf.Load.Active", active); }
            if (phase != _phase) { _phase = phase; d.SetData("VamPerf.Load.Phase", phase); }
            if (progress != _progress) { _progress = progress; d.SetData("VamPerf.Load.Progress", progress); }
            if (settling != _settling) { _settling = settling; d.SetData("VamPerf.Load.Settling", settling); }
        }
    }

    /// <summary>
    /// Short texts at the top of the desktop window (not visible in a headset). Its own component, added with the first
    /// text and switched off while there is none, so the plugin has no OnGUI cost otherwise.
    /// </summary>
    internal sealed class BannerGui : MonoBehaviour
    {
        private readonly List<KeyValuePair<float, string>> _texts = new List<KeyValuePair<float, string>>();
        private GUIStyle _style;

        public static void Show(GameObject host, string text, float seconds)
        {
            var b = host.GetComponent<BannerGui>();
            if (b == null) b = host.AddComponent<BannerGui>();
            b.enabled = true;
            b._texts.Add(new KeyValuePair<float, string>(Time.realtimeSinceStartup + seconds, text));
        }

        private void OnGUI()
        {
            float now = Time.realtimeSinceStartup;
            _texts.RemoveAll(b => now > b.Key);
            if (_texts.Count == 0) { enabled = false; return; } // switched off, not destroyed: a text added in this same frame must not be lost
            if (_style == null) _style = new GUIStyle(GUI.skin.label) { fontSize = 18, alignment = TextAnchor.UpperCenter, wordWrap = true };
            float y = 40f;
            foreach (var b in _texts)
            {
                var r = new Rect(Screen.width * 0.1f, y, Screen.width * 0.8f, 80f);
                GUI.color = Color.black; GUI.Label(new Rect(r.x + 1f, r.y + 1f, r.width, r.height), b.Value, _style);
                GUI.color = Color.white; GUI.Label(r, b.Value, _style);
                y += _style.CalcHeight(new GUIContent(b.Value), r.width) + 6f;
            }
        }
    }
}
