using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using VamPerf.PackageIndex;

namespace VamPerf.SmartLoading
{
    /// <summary>
    /// SmartLoading (v0.4, off by default). During a scene load:
    /// - a panel in VaM's own world-space loading canvas (monitor and headset): scene thumbnail + name, time and estimate
    ///   (last load of the same scene), the phases packages -> atoms -> persons -> textures -> physics from VaM's own state
    ///   (status texts, its progress slider, its "Character Load" hold flags, its image queue) and VamPerf Stability's
    ///   settle, the scene's missing packages (Stability) and a line when VamPerf PluginTrust waits for a permission answer;
    /// - settle, then fade: VaM's loading panel and loading room stay up after VaM's own load until the textures are in,
    ///   Stability has settled physics and our skin is applied (VamPerf.Skin.Ready), at most MaxCoverSeconds; then the
    ///   scene fades in (desktop: from black; VR: the compositor fades back in);
    /// - VR (OpenVR, VrLoadingEnvironment, its own switch, off until the headset check): the SteamVR compositor shows a calm
    ///   skybox and the panel as a floating overlay while VaM is frozen.
    /// Reads AppDomain data "VamPerf.Load.*" (Stability), "VamPerf.Skin.Ready" (SkinShader), "VamPerf.PluginTrust.Pending";
    /// each absent = not waited for. Nothing is saved with a scene; our objects are removed on exit.
    /// </summary>
    [BepInPlugin(Guid, "VamPerf SmartLoading", "1.0.0")]
    public class SmartLoadingPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.smartloading";
        private static SmartLoadingPlugin _inst;
        private ConfigEntry<bool> _estimate, _missing, _thumbnail, _settle, _vrEnv, _overlay, _shotsOn;
        private ConfigEntry<float> _summarySeconds, _maxCover, _maxTotal, _fadeSeconds, _vrDistance, _musicVolume;
        private ConfigEntry<string> _shotSeconds, _music;
        private OverlayHost _host;
        private readonly OverlayState _os = new OverlayState();
        private float _osWrittenAt = -10f;
        private readonly List<GameObject> _vamBoxes = new List<GameObject>(); // VaM's own loading boxes we switched off
        private string _shotsDir;
        private int _loadId;
        private readonly List<float> _captures = new List<float>();
        private readonly List<GameObject> _covered = new List<GameObject>(); // VaM's loading objects we switched back on
        private readonly HashSet<GameObject> _seenActive = new HashSet<GameObject>(); // VaM's loading objects VaM showed in this load
        private readonly PhaseTracker _phases = new PhaseTracker();
        private LoadTimes _times;
        private string _timesFile, _outDir, _scene = "", _sceneName = "";
        private bool _inLoad, _survey, _simOwn, _loadClearOnly, _loadMerge;
        private float _t0, _vamDoneAt, _simulate, _simEnd = -1f;
        private float? _last;
        private int _captureNext, _surveyed;
        private SummaryBox _box;
        private FadeOverlay _fade;
        private LoadingPanel _hud;
        private ArtworkCard _vrCard;
        private Texture2D _thumb;
        private byte[] _thumbBytes;
        private Camera _vrCam;
        private RenderTexture _vrRt;
        private readonly List<RenderTexture> _vrCards = new List<RenderTexture>();
        private readonly List<Texture2D> _vrShots = new List<Texture2D>();

        // one card (artwork + title) per shot, each in its own texture (the VR screen crossfades between them)
        private Texture[] RenderCards(string[] shots)
        {
            foreach (var s in _vrShots) if (s != null) Destroy(s);
            _vrShots.Clear();
            foreach (var f in shots)
                try { var a = new Texture2D(2, 2, TextureFormat.RGB24, false) { hideFlags = HideFlags.DontSave }; if (a.LoadImage(File.ReadAllBytes(f))) _vrShots.Add(a); else Destroy(a); } catch (Exception) { }
            var arts = new List<Texture>(); foreach (var s in _vrShots) arts.Add(s);
            if (arts.Count == 0) arts.Add(_thumb); // may be null: a dark card with the title
            while (_vrCards.Count < arts.Count) { var rt = new RenderTexture(_vrRt.width, _vrRt.height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB) { name = "VamPerfLoadingCard" + _vrCards.Count, hideFlags = HideFlags.DontSave }; rt.Create(); _vrCards.Add(rt); }
            var result = new Texture[arts.Count];
            for (int i = 0; i < arts.Count; i++)
            {
                _vrCard.Set(arts[i], SceneTitle(_scene), SceneCreator(_scene));
                _vrCam.targetTexture = _vrCards[i];
                try { Canvas.ForceUpdateCanvases(); _vrCam.Render(); } catch (Exception e) { Logger.LogWarning("SmartLoading VR: card render failed: " + e.Message); }
                result[i] = _vrCards[i];
            }
            _vrCam.targetTexture = _vrRt;
            return result;
        }
        private VrLoadingEnvironment _vr;
        private Harmony _harmony;
        private static FieldInfo _imagesField, _holdField, _hideWaitField;

        private VamPerf.Shared.ModuleStatus _status;
        private bool _statusOn;
        // end of start-up (after every Awake): running unless a failure was reported
        private void Start() { if (_statusOn && _status.State == VamPerf.Shared.ModuleStatus.Off) _status.Set(VamPerf.Shared.ModuleStatus.Running); }

        private void Awake()
        {
            _status = new VamPerf.Shared.ModuleStatus("SmartLoading", Info.Metadata.Version.ToString());
            if (!Config.Bind("General", "Enabled", false, "Loading screen (off by default): scene thumbnail + name, real phase progress, time + estimate, missing packages; keeps the loading view up until the scene has settled, then fades in.").Value)
            {
                Logger.LogInfo("SmartLoading disabled in config.");
                _status.Set(VamPerf.Shared.ModuleStatus.Off, "Switched off in its settings.");
                return;
            }
            _statusOn = true;
            _estimate = Config.Bind("Show", "TimeAndEstimate", true, "Elapsed time, and how long the same scene took last time (with 'about N s left').");
            _missing = Config.Bind("Show", "MissingPackages", true, "The packages the scene names that are missing or disabled (needs VamPerf Stability).");
            _thumbnail = Config.Bind("Show", "Thumbnail", true, "The scene's own thumbnail (the .jpg VaM saves next to the scene).");
            _summarySeconds = Config.Bind("Show", "SummarySeconds", 6f, new ConfigDescription("After a load: 'Scene ready in N s' (+ missing packages) at the top of the desktop window for this long (0 = log only; not shown in VR).", new AcceptableValueRange<float>(0f, 30f)));
            _settle = Config.Bind("Behaviour", "SettleThenFade", true, "Keep VaM's loading view up after its own load until the textures are in, VamPerf Stability has settled physics and VamPerf SkinShader has applied our skin; then fade the scene in.");
            _maxCover = Config.Bind("Behaviour", "MaxCoverSeconds", 20f, new ConfigDescription("Show the scene anyway this long after VaM's own load (a stuck texture or module never keeps it hidden).", new AcceptableValueRange<float>(1f, 120f)));
            _maxTotal = Config.Bind("Behaviour", "MaxTotalSeconds", 300f, new ConfigDescription("Take the loading screen down anyway this long after the load started, also while VaM still says 'loading' (a load that never ends never locks you out). Esc takes it down at any time.", new AcceptableValueRange<float>(30f, 1800f)));
            _fadeSeconds = Config.Bind("Behaviour", "FadeSeconds", 0.6f, new ConfigDescription("Fade-in of the scene when it is ready (0 = cut).", new AcceptableValueRange<float>(0f, 3f)));
            _vrEnv = Config.Bind("VR", "CompositorLoadingEnvironment", false, "VR (SteamVR): while VaM is frozen in a load the SteamVR compositor shows a calm room and the loading panel instead of a frozen or grey frame. NOT yet tested in a headset: off by default.");
            _vrDistance = Config.Bind("VR", "PanelDistanceMeters", 2.5f, new ConfigDescription("Distance of the floating screen.", new AcceptableValueRange<float>(0.8f, 6f)));
            _overlay = Config.Bind("Desktop", "OverlayWindow", true, "Desktop: draw the loading screen in its own small process on top of VaM's window (VamPerf.LoadingOverlay.exe), so it stays smooth while VaM is frozen. Off = a simpler panel inside VaM.");
            _shotsOn = Config.Bind("Artwork", "CaptureShots", true, "While you play a scene, take a few clean shots of it (your view, without VaM's menus) for its next loading screen. Kept in BepInEx\\VamPerf\\smartloading\\shots, 3 per scene.");
            _shotSeconds = Config.Bind("Artwork", "ShotSeconds", "20,90,240", "When the shots are taken: seconds of play after the scene is ready.");
            _music = Config.Bind("Music", "File", "", "Optional: your own music file (mp3 / wav) played softly while a scene loads. None is included.");
            _musicVolume = Config.Bind("Music", "Volume", 0.4f, new ConfigDescription("0..1", new AcceptableValueRange<float>(0f, 1f)));
            _dumpCard = Config.Bind("Test", "DumpVrCard", false, "Test only: at each load start, render the VR screen's picture on the desktop and save it (BepInEx\\VamPerf\\smartloading_vrcard_*.png).").Value;
            string answerAt = Config.Bind("Test", "OverlayAnswerAt", "", "Test only: the overlay answers its plugin card by itself this many seconds after showing it, e.g. 3:AllowOnce " +
                "(AllowOnce, DenyOnce or ToVaM; never an 'Always' answer; the real path: overlay -> answer file -> SmartLoading -> PluginTrust). Leave empty for normal use.").Value.Trim();
            if (answerAt.Length > 0)
            {
                string act = answerAt.IndexOf(':') > 0 ? answerAt.Substring(answerAt.IndexOf(':') + 1).Trim() : "AllowOnce";
                if (act != "AllowOnce" && act != "DenyOnce" && act != "ToVaM") { Logger.LogWarning("SmartLoading: [Test] OverlayAnswerAt '" + answerAt + "' refused: a test hook never answers 'Always'"); answerAt = ""; }
                else Logger.LogWarning("SmartLoading: TEST hook [Test] OverlayAnswerAt is set: the loading screen answers plugin lists by itself (" + answerAt + ")");
            }
            string dumpAt = Config.Bind("Test", "OverlayDumpAt", "", "Test only: seconds after the overlay shows at which it saves its frames as PNG (BepInEx\\VamPerf\\smartloading\\dumps), e.g. 1,4,8,end.").Value;
            foreach (var s in Config.Bind("Test", "CaptureSeconds", "", "Test only: seconds after a load starts at which the desktop window is captured (BepInEx\\VamPerf\\smartloading_*.png); 'end' captures the moment the scene is shown.").Value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (s.Trim() == "end") { _captures.Add(-1f); continue; }
                if (float.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float t)) _captures.Add(t);
            }
            _survey = Config.Bind("Debug", "SurveyUi", false, "Log where VaM's loading UI and plugin confirm panels live (canvas, raycaster, visible during a load) and the plugin trust state of the installed packages.").Value;
            _simulate = Config.Bind("Test", "SimulateStability", 0f, "Test only: when VamPerf Stability is absent, pretend it reports 2 missing packages and settles for this many seconds after VaM's load (0 = off).").Value;
            _outDir = Path.Combine(Paths.BepInExRootPath, "VamPerf");
            Directory.CreateDirectory(_outDir);
            _timesFile = Path.Combine(_outDir, "smartloading_times.txt");
            string dataDir = Path.Combine(_outDir, "smartloading");
            _shotsDir = Path.Combine(dataDir, "shots"); Directory.CreateDirectory(_shotsDir);
            PruneShots(_shotsDir, 400L << 20);
            if (_overlay.Value && !UnityEngine.XR.XRSettings.enabled)
            {
                _host = new OverlayHost(Logger, Path.GetDirectoryName(Info.Location), dataDir, dumpAt.Length > 0 ? Path.Combine(dataDir, "dumps") : null, dumpAt, answerAt);
                _host.EnsureRunning(); // warm: ready before the first load
            }
            _times = LoadTimes.Load(_timesFile);
            _imagesField = AccessTools.Field(typeof(ImageLoaderThreaded), "numRealQueuedImages");
            _holdField = AccessTools.Field(typeof(SuperController), "holdLoadCompleteFlags");
            _hideWaitField = AccessTools.Field(typeof(SuperController), "hideWaitTransform"); // VaM's own switch for its "Paused - Waiting For" box
            Compat.Check(Logger);
            _harmony = new Harmony(Guid);
            var status = Compat.Find(Logger, typeof(SuperController), "UpdateLoadingStatus", typeof(void), typeof(string));
            if (status != null) _harmony.Patch(status, postfix: new HarmonyMethod(typeof(SmartLoadingPlugin).GetMethod(nameof(StatusPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
            var slider = Compat.Find(Logger, typeof(SuperController), "IncrementLoadingSlider", typeof(void));
            if (slider != null) _harmony.Patch(slider, postfix: new HarmonyMethod(typeof(SmartLoadingPlugin).GetMethod(nameof(SliderPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
            // which kind of load (a "new scene" clears, a merge adds): such loads are not timed or shot as the scene
            var loadCo = Compat.Find(Logger, typeof(SuperController), "LoadCo", typeof(System.Collections.IEnumerator), typeof(bool), typeof(bool));
            if (loadCo != null) _harmony.Patch(loadCo, new HarmonyMethod(typeof(SmartLoadingPlugin).GetMethod(nameof(LoadCoPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
            _inst = this;
            Logger.LogInfo("SmartLoading on: settle-then-fade " + _settle.Value + " (max " + _maxCover.Value + " s), estimate " + _estimate.Value + ", thumbnail " + _thumbnail.Value +
                ", VR compositor environment " + _vrEnv.Value + "; image queue " + (_imagesField != null) + ", hold flags " + (_holdField != null) + ", status hook " + (status != null));
        }

        private static T Data<T>(string key) where T : class { return AppDomain.CurrentDomain.GetData(key) as T; }
        private static bool? Flag(string key) { object o = AppDomain.CurrentDomain.GetData(key); return o is bool ? (bool?)(bool)o : null; }
        private static int TrustPending() { object o = AppDomain.CurrentDomain.GetData("VamPerf.PluginTrust.Pending"); return o is int ? (int)o : 0; }

        // VaM's own status / slider steps: run on the main thread even while no frame is drawn -> the headset panel moves on.
        // Inside VaM's LoadCo: an exception of ours must never reach it (it has no catch: its load would never end)
        private static void StatusPostfix(string txt)
        {
            if (_inst == null || !_inst._inLoad || _inst._broken) return;
            try { _inst._phases.Status(txt, Time.realtimeSinceStartup); _inst.RefreshVr(false); _inst.PushOverlay(false); }
            catch (Exception e) { _inst.Break(e); }
        }
        private static void SliderPostfix()
        {
            if (_inst == null || !_inst._inLoad || _inst._broken) return;
            try { _inst.RefreshVr(false); _inst.PushOverlay(false); }
            catch (Exception e) { _inst.Break(e); }
        }
        private static bool _clearOnly, _merge;
        private static void LoadCoPrefix(bool clearOnly, bool loadMerge) { _clearOnly = clearOnly; _merge = loadMerge; }

        // any failure of ours: the cover comes down, VaM's own loading view is back, off for this session
        private bool _broken;
        private void Break(Exception e)
        {
            if (_broken) return;
            _broken = true;
            Logger.LogWarning("SmartLoading: " + e + ": off for this session, VaM's own loading view");
            _status.Set(VamPerf.Shared.ModuleStatus.Failed, "Stopped for this session after an error (" + e.GetType().Name + "); VaM's own loading view is back.");
            try { Abandon("error"); } catch (Exception) { }
        }

        private int ImagesPending()
        {
            try { var il = ImageLoaderThreaded.singleton; return il != null && _imagesField != null ? (int)_imagesField.GetValue(il) : 0; }
            catch (Exception) { return 0; }
        }

        private int CharacterFlags(SuperController sc)
        {
            int n = 0;
            try { var l = _holdField != null ? _holdField.GetValue(sc) as List<AsyncFlag> : null; if (l != null) foreach (var f in l) if (f != null && !f.Raised && f.Name != null && f.Name.StartsWith("Character Load", StringComparison.Ordinal)) n++; }
            catch (Exception) { }
            return n;
        }

        private void Update()
        {
            if (_inst != this) return;
            if (_host != null) _host.Flush(); // a state write the overlay's read blocked: again now (also after a stop: "hidden")
            if (_broken) return;
            try { Tick(); }
            catch (Exception e) { Break(e); }
        }

        private void Tick()
        {
            var sc = SuperController.singleton;
            if (sc == null) return;
            float now = Time.realtimeSinceStartup;
            if (_simulate > 0f) Simulate(sc.isLoading, now);
            bool vam = sc.isLoading;
            bool? stab = Flag("VamPerf.Load.Active");
            // only on a rising edge: a flag that stays true never brings the cover back; a second VaM load while
            // ours is still up follows the new scene (M3)
            var edge = _gate.Step(_inLoad, vam, stab);
            if (edge == LoadEdge.Start) Begin(sc, now);
            else if (edge == LoadEdge.Restart) { Logger.LogInfo("SmartLoading: another load started while the loading screen is up: following it"); Begin(sc, now); }
            if (_survey && _inLoad && _surveyed == 1 && sc.loadingTextStatus != null && sc.loadingTextStatus.text.StartsWith("Loading Atom", StringComparison.Ordinal)) { _surveyed = 2; SurveyUi("mid-load"); }
            if (!_inLoad) return;
            // ways out that always work: Esc, VaM asking the user something we do not show, the overlay gone
            if (Input.GetKeyDown(KeyCode.Escape)) { Abandon("Esc"); return; }
            if (now >= _checkAt)
            {
                _checkAt = now + 0.25f;
                if (TrustPending() == 0 && VamPromptWaiting()) { Abandon("VaM asks you something"); return; }
                if (_overlayThisLoad && _host != null && !_host.Running)
                {
                    Logger.LogWarning("SmartLoading: the overlay process is gone: loading screen inside VaM for this load");
                    _overlayThisLoad = false;
                    EnsureHud(sc);
                    if (_hud != null) { _hud.Root.SetActive(true); _hud.SetThumb(_thumb); }
                }
            }
            if (vam)
            {
                if (sc.loadingTextStatus != null) _phases.Status(sc.loadingTextStatus.text, now);
                if (sc.loadingProgressSlider != null) _phases.Slider(sc.loadingProgressSlider.value, sc.loadingProgressSlider.maxValue);
                _phases.CharacterFlags(CharacterFlags(sc));
            }
            else if (_vamDoneAt < 0f) _vamDoneAt = now;
            if (_settle.Value) _phases.Update(now, vam, ImagesPending(), stab, Flag("VamPerf.Skin.Ready"));
            else _phases.Update(now, vam, 0, stab, null);
            Refresh(sc, now);
            PushOverlay(false);
            if (_overlayThisLoad && _host != null)
            {
                if (_host.TakeEscape(_os.Nonce)) { Abandon("Esc in the loading screen"); return; }
                string answer = _host.TakeAnswer(_os.Nonce);
                if (answer != null) { Logger.LogInfo("SmartLoading: plugin answer from the loading screen: " + answer); AppDomain.CurrentDomain.SetData("VamPerf.PluginTrust.Answer", answer); }
            }
            if (_vr != null && _vr.Active) { _vr.SetProgress(_phases.Overall, _phases.Ready); _vr.ShowApp(TrustPending() > 0); }
            while (_captureNext < _captures.Count && _captures[_captureNext] >= 0f && now - _t0 >= _captures[_captureNext]) Capture((_captureNext++).ToString(CultureInfo.InvariantCulture) + "_" + (now - _t0).ToString("0.0", CultureInfo.InvariantCulture) + "s");
            if (_phases.Ready) Finish(now);
        }

        private readonly LoadGate _gate = new LoadGate();
        private float _checkAt;

        // a prompt of VaM's own (not PluginTrust's list) in VaM's confirm area: the user must see it
        private static bool VamPromptWaiting()
        {
            var fm = MVR.FileManagement.FileManager.singleton;
            var c = fm != null ? fm.userConfirmContainer : null;
            if (c == null) return false;
            foreach (Transform ch in c)
                if (ch != null && ch.gameObject.activeSelf && ch.name != "VamPerfPluginTrustPanel" && ch.GetComponent<MVR.FileManagement.UserConfirmPanel>() != null) return true;
            return false;
        }

        // the cover comes down at once, nothing recorded: VaM's own loading view (and its prompts) are back
        private static bool IsVamLoading() { var s = SuperController.singleton; return s != null && s.isLoading; }

        private void Abandon(string why)
        {
            if (!_inLoad) return;
            _inLoad = false;
            Logger.LogInfo("SmartLoading: loading screen taken down (" + why + "): VaM's own view");
            if (!IsVamLoading()) foreach (var go in _covered) if (go != null) go.SetActive(false); // never while VaM still loads
            _covered.Clear();
            if (_hud != null && _hud.Root != null) _hud.Root.SetActive(false);
            RestoreVamBoxes();
            if (_vr != null) _vr.Stop(0.3f);
            if (_overlayThisLoad) { _os.Mode = "hidden"; PushOverlay(true); }
            if (_fade != null) _fade.Stop();
        }

        // after VaM's coroutines (VaM switches its loading objects off from its LoadCo coroutine): no frame without the cover
        private void LateUpdate()
        {
            if (_inst != this || !_inLoad || _broken) return;
            try { KeepCovered(); }
            catch (Exception e) { Break(e); }
        }

        private void KeepCovered()
        {
            var sc = SuperController.singleton;
            if (sc == null) return;
            // VaM's "Paused - Waiting For" box: VaM shows it every frame while something waits, unless hideWaitTransform
            try { if (_hideWaitField != null) _hideWaitField.SetValue(sc, true); } catch (Exception) { }
            if (sc.waitTransform != null && sc.waitTransform.gameObject.activeSelf) sc.waitTransform.gameObject.SetActive(false);
            if (!_settle.Value || sc.isLoading) return;
            foreach (var tr in new[] { sc.loadingUI, sc.loadingUIAlt, sc.loadingGeometry })
            {
                if (tr == null || tr.gameObject.activeSelf || !_seenActive.Contains(tr.gameObject)) continue;
                tr.gameObject.SetActive(true);
                if (!_covered.Contains(tr.gameObject)) { _covered.Add(tr.gameObject); Logger.LogInfo("SmartLoading: keeping VaM's " + tr.name + " up until the scene is ready"); }
            }
        }

        private void Begin(SuperController sc, float now)
        {
            _inLoad = true; _t0 = now; _vamDoneAt = -1f; _captureNext = 0; _seenActive.Clear();
            if (sc.isLoading) _covered.Clear(); // VaM shows its loading objects during its own load
            _phases.MaxCoverSeconds = _maxCover.Value; _phases.MaxTotalSeconds = _maxTotal.Value;
            _phases.Begin(now);
            _loadClearOnly = _clearOnly; _loadMerge = _merge; // from VaM's LoadCo (it runs before this frame's Update)
            _scene = _loadClearOnly ? "" : sc.LoadedSceneName ?? "";
            _sceneName = SceneName(_scene);
            _last = _times.Last(_scene);
            if (_box != null) _box.enabled = false;
            if (_fade != null) _fade.Stop();
            LoadThumbnail();
            _loadId++;
            _overlayThisLoad = _host != null && !_host.Failed && _host.EnsureRunning();
            HideVamBoxes(sc);
            if (_overlayThisLoad) StartOverlay();
            else
            {
                EnsureHud(sc);
                if (_hud != null) { _hud.Root.SetActive(true); _hud.SetThumb(_thumb); }
            }
            StartCoroutine(WatchVaMsObjects());
            if (_vrEnv.Value && VrLoadingEnvironment.Available)
            {
                EnsureVrCard();
                if (_vr == null) _vr = new VrLoadingEnvironment(Logger);
                // the artwork: the shots of this scene from earlier visits (up to 3, crossfaded: v0.5), else its thumbnail
                var cards = RenderCards(ShotsFor(_scene));
                _vr.Start(cards, _vrDistance.Value, 2.6f, _last.HasValue ? _last.Value : -1f);
            }
            if (_survey && _surveyed == 0) { _surveyed = 1; SurveyUi("load start"); }
            if (_dumpCard) DumpVrCard();
        }

        // Test.DumpVrCard: the VR screen's picture rendered on the desktop and saved (composition check without a headset)
        private bool _dumpCard;
        private void DumpVrCard()
        {
            try
            {
                EnsureVrCard();
                var shots = ShotsFor(_scene);
                var cards = RenderCards(shots);
                for (int i = 0; i < cards.Length; i++)
                {
                    var rt = (RenderTexture)cards[i];
                    var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
                    RenderTexture.active = rt; tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0); tex.Apply(); RenderTexture.active = null;
                    string file = Path.Combine(_outDir, "smartloading_vrcard_" + DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture) + "_" + i + ".png");
                    File.WriteAllBytes(file, tex.EncodeToPNG());
                    Destroy(tex);
                }
                Logger.LogInfo("SmartLoading test: VR screen pictures saved (" + cards.Length + " card(s), " + shots.Length + " shot(s))");
            }
            catch (Exception e) { Logger.LogWarning("SmartLoading test: VR card dump failed: " + e.Message); }
        }

        // which of VaM's loading objects VaM switched on for this load (only those are kept up)
        private System.Collections.IEnumerator WatchVaMsObjects()
        {
            var sc = SuperController.singleton;
            while (_inLoad && sc != null && sc.isLoading)
            {
                foreach (var tr in new[] { sc.loadingUI, sc.loadingUIAlt, sc.loadingGeometry })
                    if (tr != null && tr.gameObject.activeSelf) _seenActive.Add(tr.gameObject);
                yield return null;
            }
        }

        private void Refresh(SuperController sc, float now)
        {
            string[] missing = _missing.Value ? Data<string[]>("VamPerf.Load.Missing") : null;
            string vamStatus = sc.loadingTextStatus != null ? sc.loadingTextStatus.text : null;
            // Stability's phase only after VaM's own load (during it, it repeats VaM's status a frame late: smf1)
            string info = LoadText.During(now - _t0, _last, sc.isLoading ? null : Data<string>("VamPerf.Load.Phase"), vamStatus, missing, _estimate.Value, 3);
            int trust = TrustPending();
            string trustLine = trust > 0 ? "Plugin permission: " + trust + (trust == 1 ? " package waits" : " packages wait") + " (see the list)" : "";
            if (_hud != null) _hud.Set(_sceneName, info, _phases.Phase, _phases.PhaseProgress, _phases.Ready, trustLine);

        }

        // the headset screen moves by itself (VrLoadingEnvironment's thread); it only needs VaM's real progress
        private void RefreshVr(bool force)
        {
            if (_vr != null && _vr.Active) _vr.SetProgress(_phases.Overall, _phases.Ready);
        }

        private void Finish(float now)
        {
            _inLoad = false;
            float seconds = now - _t0, vamSeconds = (_vamDoneAt > 0f ? _vamDoneAt : now) - _t0;
            // the scene's own load only: not a "new scene", a merge, or a load that ran into the total limit
            bool sceneLoad = _scene.Length > 0 && !_loadMerge && !_phases.EndedWhileLoading;
            if (sceneLoad)
            {
                _times.Record(_scene, seconds);
                try { _times.Save(_timesFile); } catch (Exception e) { Logger.LogWarning("SmartLoading: load times not saved: " + e.Message); }
            }
            if (!IsVamLoading()) foreach (var go in _covered) if (go != null) go.SetActive(false); // never while VaM still loads
            _covered.Clear();
            if (_hud != null && _hud.Root != null) _hud.Root.SetActive(false);
            RestoreVamBoxes();
            if (_vr != null && _vr.Active) _vr.Stop(_fadeSeconds.Value);
            if (_overlayThisLoad)
            {
                // the overlay fades to black (0.4 s) and hides; under it VaM already shows black and then fades in
                _os.Mode = "fadeout"; _os.Progress = 1f; PushOverlay(true);
                if (_fade == null) _fade = new GameObject("VamPerfSmartLoadingFade").AddComponent<FadeOverlay>();
                _fade.Hold();
                StartCoroutine(RevealAfter(0.5f, _loadId));
            }
            else if (_fadeSeconds.Value > 0f && !UnityEngine.XR.XRSettings.enabled && _settle.Value)
            {
                if (_fade == null) _fade = new GameObject("VamPerfSmartLoadingFade").AddComponent<FadeOverlay>();
                _fade.Play(_fadeSeconds.Value);
            }
            if (_shotsOn.Value && sceneLoad) StartCoroutine(CaptureShots(_scene, _loadId));
            string[] missing = Data<string[]>("VamPerf.Load.Missing");
            string summary = LoadText.Summary(seconds, missing);
            Logger.LogInfo("SmartLoading: " + summary.Replace('\n', ' ') + " ('" + _scene + "'; VaM's own load " + vamSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s, then " +
                (seconds - vamSeconds).ToString("0.0", CultureInfo.InvariantCulture) + " s for textures / settle / skin" + (_phases.EndedWhileLoading ? ", VaM still LOADING after " + _maxTotal.Value + " s (total limit)" : _phases.TimedOut ? ", TIMED OUT after " + _maxCover.Value + " s" : "") +
                (_last.HasValue ? "; last time " + _last.Value.ToString("0.0", CultureInfo.InvariantCulture) + " s" : "") + ")");
            if (_summarySeconds.Value > 0f && !UnityEngine.XR.XRSettings.enabled)
            {
                if (_box == null) _box = gameObject.AddComponent<SummaryBox>();
                _box.Show(summary, _summarySeconds.Value);
            }
            if (_captures.Contains(-1f)) Capture("end");
            if (_survey && _surveyed < 3) { _surveyed = 3; SurveyUi("load end"); }
        }

        private bool _overlayThisLoad;

        private System.Collections.IEnumerator RevealAfter(float s, int load)
        {
            yield return new WaitForSecondsRealtime(s);
            if (load != _loadId || _inLoad) yield break;
            _os.Mode = "hidden"; PushOverlay(true);
            if (_fade != null) _fade.Play(_fadeSeconds.Value);
        }

        // the overlay's state for this load (title, creator, artwork, progress, missing, plugin list)
        private void StartOverlay()
        {
            _os.Nonce = System.Guid.NewGuid().ToString("N"); _os.Mode = "show"; _os.Visible = true;
            _os.Title = SceneTitle(_scene); _os.Creator = SceneCreator(_scene);
            _os.LoadStartMs = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            _os.LastSeconds = _last.HasValue ? _last.Value : -1f; _os.FadeSeconds = _fadeSeconds.Value;
            _os.MaxSeconds = _maxTotal.Value + 15f; // our own limit first; the overlay's only when VaM never comes back
            _os.Music = _music.Value.Trim(); _os.MusicVolume = _musicVolume.Value;
            _os.Shots = ShotsFor(_scene);
            _os.Thumb = "";
            if (_thumbBytes != null)
                try { string th = Path.Combine(_host.Dir, "thumb_" + _loadId % 2 + ".jpg"); File.WriteAllBytes(th, _thumbBytes); _os.Thumb = th; } catch (Exception) { }
            _os.Progress = 0f; _os.Phases = new float[5];
            PushOverlay(true);
            Logger.LogInfo("SmartLoading: overlay shows '" + _os.Title + "' by " + (_os.Creator.Length > 0 ? _os.Creator : "?") + ", " + _os.Shots.Length + " shot(s)" + (_os.Thumb.Length > 0 ? " + thumbnail" : ""));
        }

        // at most 10 times a second, at once when forced
        private void PushOverlay(bool force)
        {
            if (!_overlayThisLoad || _host == null) return;
            float now = Time.realtimeSinceStartup;
            if (!force && now - _osWrittenAt < 0.1f) return;
            _osWrittenAt = now;
            if (_os.Mode == "show")
            {
                _os.Progress = _phases.Overall;
                for (int i = 0; i < 5; i++) _os.Phases[i] = i < (int)_phases.Phase ? 1f : i == (int)_phases.Phase ? _phases.PhaseProgress : 0f;
                var sc = SuperController.singleton;
                _os.Step = sc != null && sc.isLoading && sc.loadingTextStatus != null ? sc.loadingTextStatus.text : (Data<string>("VamPerf.Load.Phase") ?? "");
                _os.Missing = (_missing.Value ? Data<string[]>("VamPerf.Load.Missing") : null) ?? new string[0];
                // PluginTrust's list as it publishes it (at most 10 names) and its token: the overlay's answer must name it
                int waiting = TrustPending();
                _os.Trust = waiting > 0 ? (Data<string[]>("VamPerf.PluginTrust.PendingList") ?? new string[0]) : new string[0];
                object tok = AppDomain.CurrentDomain.GetData("VamPerf.PluginTrust.ListToken");
                _os.TrustToken = tok is int ? (int)tok : 0;
                _os.TrustMore = Math.Max(0, waiting - _os.Trust.Length);
            }
            _host.Write(_os);
        }

        // VaM's own loading boxes (its "Loading" panel and its "Paused - Waiting For" list) off while ours shows (user)
        private void HideVamBoxes(SuperController sc)
        {
            RestoreVamBoxes();
            var canvasRoot = sc.loadingTextStatus != null && sc.loadingTextStatus.transform.parent != null ? sc.loadingTextStatus.transform.parent.parent : null;
            if (canvasRoot == null) return;
            foreach (Transform child in canvasRoot)
            {
                if (child == null || !child.gameObject.activeSelf || (_hud != null && _hud.Root == child.gameObject)) continue;
                child.gameObject.SetActive(false);
                _vamBoxes.Add(child.gameObject);
            }
            if (_loadId <= 1) { var n = new System.Text.StringBuilder(); foreach (var g in _vamBoxes) n.Append(g.name).Append(", "); Logger.LogInfo("SmartLoading: VaM's own loading boxes off while ours shows: " + n.ToString().TrimEnd(',', ' ')); }
        }

        private void RestoreVamBoxes()
        {
            // VaM's own value: its LoadCo sets hideWaitTransform = loadMerge at its start and false at its end
            try { var sc = SuperController.singleton; if (sc != null && _hideWaitField != null) _hideWaitField.SetValue(sc, sc.isLoading && _loadMerge); } catch (Exception) { }
            foreach (var g in _vamBoxes) if (g != null) g.SetActive(true);
            _vamBoxes.Clear();
        }

        // ---- scene shots for the next loading screen: the viewer's pose, without VaM's menus, read back without a hitch ----
        private static string SceneKey(string scene)
        {
            ulong h = 14695981039346656037UL; foreach (char c in scene.ToLowerInvariant()) { h ^= c; h *= 1099511628211UL; }
            return h.ToString("x16");
        }

        private string[] ShotsFor(string scene)
        {
            if (!_shotsOn.Value || scene.Length == 0) return new string[0];
            try
            {
                var files = new List<FileInfo>(new DirectoryInfo(_shotsDir).GetFiles(SceneKey(scene) + "_*.png"));
                files.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                var r = new List<string>(); foreach (var fi in files) if (r.Count < 3) r.Add(fi.FullName);
                return r.ToArray();
            }
            catch (Exception) { return new string[0]; }
        }

        // shots of every visited scene add up: the oldest go once the folder is over its limit
        private void PruneShots(string dir, long maxBytes)
        {
            try
            {
                var files = new List<FileInfo>(new DirectoryInfo(dir).GetFiles("*.png"));
                long total = 0; foreach (var f in files) total += f.Length;
                if (total <= maxBytes) return;
                files.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                int n = 0;
                foreach (var f in files) { if (total <= maxBytes) break; total -= f.Length; f.Delete(); n++; }
                Logger.LogInfo("SmartLoading: " + n + " old scene shot(s) removed (folder over " + (maxBytes >> 20) + " MB)");
            }
            catch (Exception e) { Logger.LogWarning("SmartLoading: shots not pruned: " + e.Message); }
        }

        private int _uiMask = -1;
        private int KeepMask()
        {
            if (_uiMask != -1) return _uiMask;
            int keep = ~0; var dropped = new System.Text.StringBuilder();
            for (int i = 0; i < 32; i++)
            {
                string n = LayerMask.LayerToName(i) ?? "";
                string l = n.ToLowerInvariant();
                if (i == 5 || l.Contains("ui") || l.Contains("hud") || l.Contains("loading") || l.Contains("controller") || l.Contains("handle")) { keep &= ~(1 << i); dropped.Append(i).Append(':').Append(n).Append(' '); }
            }
            _uiMask = keep;
            Logger.LogInfo("SmartLoading: shots leave out layers " + dropped);
            return keep;
        }

        private System.Collections.IEnumerator CaptureShots(string scene, int load)
        {
            var at = new List<float>();
            foreach (var s in _shotSeconds.Value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                if (float.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v)) at.Add(v);
            float t0 = Time.realtimeSinceStartup;
            double[] lastPos = null, lastFwd = null;
            int taken = 0;
            for (int i = 0; i < at.Count; i++)
            {
                float due = at[i];
                for (int tries = 0; ; tries++)
                {
                    while (Time.realtimeSinceStartup - t0 < due) { if (load != _loadId || _inLoad) yield break; yield return null; }
                    yield return new WaitForEndOfFrame(); // VaM queues its skin during the frame: render after it
                    if (load != _loadId || _inLoad) yield break;
                    var view = ViewCamera();
                    if (view == null) break;
                    Vector3 p = view.transform.position, fw = view.transform.forward;
                    double[] pos = { p.x, p.y, p.z }, fwd = { fw.x, fw.y, fw.z };
                    // v0.5: only a new view makes a new shot (the crossfade then shows really different pictures)
                    if (ShotRule.Different(lastPos, lastFwd, pos, fwd))
                    {
                        try { TakeShot(scene, taken++); } catch (Exception e) { Logger.LogWarning("SmartLoading: shot failed: " + e.Message); yield break; }
                        lastPos = pos; lastFwd = fwd; break;
                    }
                    if (tries >= 6) { Logger.LogInfo("SmartLoading: view unchanged for 3 min: shot " + (i + 1) + " skipped"); break; }
                    due += 30f;
                }
            }
        }

        // the camera the viewer looks through (desktop monitor camera, or VaM's VR eye camera)
        private static Camera ViewCamera()
        {
            var sc = SuperController.singleton;
            if (sc == null) return null;
            if (UnityEngine.XR.XRSettings.enabled) { foreach (var c in new[] { sc.ViveCenterCamera, sc.OVRCenterCamera }) if (c != null && c.isActiveAndEnabled) return c; return null; }
            return sc.MonitorCenterCamera != null && sc.MonitorCenterCamera.isActiveAndEnabled ? sc.MonitorCenterCamera : null;
        }

        private void TakeShot(string scene, int index)
        {
            Camera src = ViewCamera();
            if (src == null) return;
            const int W = 1920, H = 1080;
            var rt = RenderTexture.GetTemporary(W, H, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB, Mathf.Max(1, QualitySettings.antiAliasing));
            var go = new GameObject("VamPerfShotCam");
            try
            {
                var cam = go.AddComponent<Camera>();
                cam.CopyFrom(src);
                cam.stereoTargetEye = StereoTargetEyeMask.None; cam.allowHDR = false;
                cam.ResetProjectionMatrix(); cam.ResetAspect(); // never an eye's projection (VR)
                if (UnityEngine.XR.XRSettings.enabled) cam.fieldOfView = 55f;
                cam.cullingMask = src.cullingMask & KeepMask();
                cam.targetTexture = rt; cam.enabled = false;
                cam.Render();
            }
            catch (Exception) { RenderTexture.ReleaseTemporary(rt); throw; } // read-back not started: nothing else frees it
            finally { Destroy(go); }
            string file = Path.Combine(_shotsDir, SceneKey(scene) + "_" + index + ".png");
            StartCoroutine(ReadBack(rt, W, H, file, index));
        }

        // Unity 2018.1's read-back has no callback: poll it; the PNG is encoded on a worker thread (no hitch in the game)
        private System.Collections.IEnumerator ReadBack(RenderTexture rt, int w, int h, string file, int index)
        {
            var req = UnityEngine.Experimental.Rendering.AsyncGPUReadback.Request(rt, 0, TextureFormat.RGB24);
            for (int i = 0; i < 120 && !req.done; i++) { yield return null; req.Update(); }
            RenderTexture.ReleaseTemporary(rt);
            if (!req.done || req.hasError) { Logger.LogWarning("SmartLoading: shot read-back failed"); yield break; }
            byte[] px = req.GetData<byte>().ToArray();
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try { PngWriter.Write(file, w, h, px, true); } catch (Exception e) { Debug.LogWarning("SmartLoading: shot not written: " + e.Message); }
            });
            Logger.LogInfo("SmartLoading: shot " + (index + 1) + " of the scene for its next loading screen (" + Path.GetFileName(file) + ")");
        }

        // "Author.TestScene.1:/Saves/scene/Author/TestScene.json" -> "TestScene" / creator "Author"
        private static string SceneTitle(string path)
        {
            if (string.IsNullOrEmpty(path)) return "Scene";
            string p = path.Replace('\\', '/'); return Path.GetFileNameWithoutExtension(p.Substring(p.LastIndexOf('/') + 1));
        }

        private static string SceneCreator(string path)
        {
            int c = path != null ? path.IndexOf(":/", StringComparison.Ordinal) : -1;
            if (c <= 0) return "";
            string uid = path.Substring(0, c); int d = uid.IndexOf('.');
            return d > 0 ? uid.Substring(0, d) : uid;
        }

        // "Author.TestScene.1:/Saves/scene/Author/TestScene.json" -> "TestScene  (Author.TestScene.1)"
        private static string SceneName(string path)
        {
            if (string.IsNullOrEmpty(path)) return "Scene";
            string file = Path.GetFileNameWithoutExtension(path.Replace('\\', '/').Substring(path.Replace('\\', '/').LastIndexOf('/') + 1));
            int c = path.IndexOf(":/", StringComparison.Ordinal);
            return c > 0 ? file + "  (" + path.Substring(0, c) + ")" : file;
        }

        private void LoadThumbnail()
        {
            if (_thumb != null) { Destroy(_thumb); _thumb = null; }
            _thumbBytes = null;
            if (!_thumbnail.Value || _scene.Length == 0) return;
            try
            {
                string jpg = _scene.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? _scene.Substring(0, _scene.Length - 5) + ".jpg" : null;
                if (jpg == null || !MVR.FileManagement.FileManager.FileExists(jpg)) return;
                _thumbBytes = MVR.FileManagement.FileManager.ReadAllBytes(jpg);
                var t = new Texture2D(2, 2, TextureFormat.RGB24, false) { hideFlags = HideFlags.DontSave };
                if (t.LoadImage(_thumbBytes)) _thumb = t; else Destroy(t);
            }
            catch (Exception e) { Logger.LogWarning("SmartLoading: no thumbnail: " + e.Message); }
        }

        // our panel in VaM's own loading canvas, above VaM's loading panel (world space: monitor and headset)
        private void EnsureHud(SuperController sc)
        {
            if (_hud != null && _hud.Root != null) return;
            var vamText = sc.loadingTextStatus;
            var vamPanel = vamText != null ? vamText.transform.parent as RectTransform : null;
            if (vamPanel == null || vamPanel.parent == null) { Logger.LogWarning("SmartLoading: VaM's loading panel not found: no panel"); return; }
            float w = vamPanel.rect.width;
            _hud = LoadingPanel.Build(vamPanel.parent, vamText.font, vamText.fontSize, w, vamPanel.gameObject.layer);
            var rt = (RectTransform)_hud.Root.transform;
            rt.localPosition = vamPanel.localPosition + new Vector3(0f, vamPanel.rect.height * (1f - vamPanel.pivot.y) + _hud.Height / 2f + w * 0.02f, 0f);
            rt.localRotation = Quaternion.identity; rt.localScale = Vector3.one;
            Logger.LogInfo("SmartLoading: panel added above VaM's loading panel (" + vamPanel.parent.name + ", width " + w.ToString("0") + ")");
        }

        // the headset screen's picture: an offscreen canvas on a free layer, rendered once per load by our own camera
        private void EnsureVrCard()
        {
            if (_vrCard != null && _vrCard.Root != null) return;
            int layer = 31;
            for (int i = 31; i >= 8; i--) if (string.IsNullOrEmpty(LayerMask.LayerToName(i))) { layer = i; break; }
            const int W = 1920, H = 1080;
            _vrRt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB) { name = "VamPerfLoadingCard", hideFlags = HideFlags.DontSave };
            _vrRt.Create();
            var camGo = new GameObject("VamPerfLoadingPanelCam") { hideFlags = HideFlags.DontSave };
            camGo.transform.position = new Vector3(0f, -10000f, 0f); // far from the scene
            _vrCam = camGo.AddComponent<Camera>();
            _vrCam.enabled = false; _vrCam.stereoTargetEye = StereoTargetEyeMask.None; _vrCam.orthographic = true;
            _vrCam.clearFlags = CameraClearFlags.SolidColor; _vrCam.backgroundColor = new Color(0f, 0f, 0f, 0f);
            _vrCam.cullingMask = 1 << layer; _vrCam.targetTexture = _vrRt; _vrCam.nearClipPlane = 0.1f; _vrCam.farClipPlane = 10f;
            var canvasGo = new GameObject("VamPerfLoadingPanelCanvas", typeof(RectTransform)) { layer = layer, hideFlags = HideFlags.DontSave };
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceCamera; canvas.worldCamera = _vrCam; canvas.planeDistance = 1f;
            _vrCard = ArtworkCard.Build(canvasGo.transform, W, H, layer);
            Logger.LogInfo("SmartLoading VR: headset screen picture on layer " + layer + " (" + W + "x" + H + ")");
        }

        // Test.SimulateStability: the channel VamPerf Stability writes (only while Stability itself has not written it)
        private void Simulate(bool vamLoading, float now)
        {
            var d = AppDomain.CurrentDomain;
            if (!_simOwn && d.GetData("VamPerf.Load.Active") != null) return; // the real module is there
            if (vamLoading)
            {
                if (!_simOwn) Logger.LogInfo("SmartLoading test: simulating VamPerf Stability (" + _simulate + " s settle, 2 missing packages)");
                _simOwn = true; _simEnd = -1f;
                d.SetData("VamPerf.Load.Active", true); d.SetData("VamPerf.Load.Missing", new[] { "TestAuthor.MissingLook.3", "TestAuthor.OtherScene.latest" });
                return;
            }
            if (!_simOwn) return;
            if (_simEnd < 0f) { _simEnd = now + _simulate; d.SetData("VamPerf.Load.Phase", "Settling physics (test)"); d.SetData("VamPerf.Load.Settling", true); }
            if (now >= _simEnd && Flag("VamPerf.Load.Active") == true) { d.SetData("VamPerf.Load.Active", false); d.SetData("VamPerf.Load.Phase", null); d.SetData("VamPerf.Load.Settling", false); }
        }

        // ---- Debug.SurveyUi: where VaM's loading UI and plugin confirm panels live (v0.4 PluginTrust design) ----
        private void SurveyUi(string when)
        {
            var sc = SuperController.singleton; var fm = MVR.FileManagement.FileManager.singleton;
            var sb = new System.Text.StringBuilder("SmartLoading survey (" + when + "):");
            Describe(sb, "loadingUI", sc.loadingUI); Describe(sb, "loadingUIAlt", sc.loadingUIAlt); Describe(sb, "loadingGeometry", sc.loadingGeometry);
            Describe(sb, "loadingTextStatus", sc.loadingTextStatus != null ? sc.loadingTextStatus.transform : null);
            Describe(sb, "userConfirmContainer", fm != null ? fm.userConfirmContainer : null);
            Describe(sb, "userConfirmPrefab", fm != null ? fm.userConfirmPrefab : null);
            var es = UnityEngine.EventSystems.EventSystem.current;
            sb.Append("\n  EventSystem ").Append(es != null ? es.name : "none");
            if (es != null) foreach (var m in es.GetComponents<UnityEngine.EventSystems.BaseInputModule>()) sb.Append(" [").Append(m.GetType().FullName).Append(m.enabled ? "" : " off").Append(']');
            if (when == "load end")
            {
                int n = 0, on = 0, off = 0; var names = new System.Text.StringBuilder();
                foreach (var vp in MVR.FileManagement.FileManager.GetPackages()) { n++; if (vp.PluginsAlwaysEnabled) { on++; if (on <= 20) names.Append(vp.Uid).Append(' '); } if (vp.PluginsAlwaysDisabled) off++; }
                sb.Append("\n  packages ").Append(n).Append(", plugins always enabled ").Append(on).Append(" (").Append(names).Append("), always disabled ").Append(off);
                if (UserPreferences.singleton != null) sb.Append("; prefs enablePlugins ").Append(UserPreferences.singleton.enablePlugins).Append(", alwaysAllowPluginsDownloadedFromHub ").Append(UserPreferences.singleton.alwaysAllowPluginsDownloadedFromHub);
            }
            Logger.LogInfo(sb.ToString());
        }

        private static void Describe(System.Text.StringBuilder sb, string what, Transform t)
        {
            sb.Append("\n  ").Append(what).Append(": ");
            if (t == null) { sb.Append("none"); return; }
            string path = t.name; for (var p = t.parent; p != null; p = p.parent) path = p.name + "/" + path;
            sb.Append(path).Append(" active ").Append(t.gameObject.activeSelf).Append('/').Append(t.gameObject.activeInHierarchy).Append(" layer ").Append(t.gameObject.layer);
            var c = t.GetComponentInParent<Canvas>();
            if (c == null) { sb.Append(", no canvas"); return; }
            var root = c.rootCanvas;
            sb.Append(", canvas ").Append(root.name).Append(' ').Append(root.renderMode).Append(" camera ").Append(root.worldCamera != null ? root.worldCamera.name : "none").Append(" order ").Append(root.sortingOrder).Append(" comps:");
            foreach (var b in root.GetComponents<Component>()) sb.Append(' ').Append(b.GetType().Name);
            sb.Append(", lossy scale ").Append(t.lossyScale.ToString("F4")).Append(", pos ").Append(t.position.ToString("F2"));
        }

        private void Capture(string tag)
        {
            string f = Path.Combine(_outDir, "smartloading_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + tag + ".png");
            ScreenCapture.CaptureScreenshot(f);
            Logger.LogInfo("SmartLoading capture " + Path.GetFileName(f));
        }

        private void OnDestroy()
        {
            if (_inst == this) _inst = null;
            if (!IsVamLoading()) foreach (var go in _covered) if (go != null) go.SetActive(false); // never while VaM still loads
            RestoreVamBoxes();
            if (_host != null) { _host.Dispose(); _host = null; }
            if (_vr != null) { _vr.Dispose(); _vr = null; }
            if (_hud != null && _hud.Root != null) Destroy(_hud.Root);
            if (_vrCard != null && _vrCard.Root != null) Destroy(_vrCard.Root.transform.parent.gameObject);
            if (_vrCam != null) Destroy(_vrCam.gameObject);
            if (_vrRt != null) { _vrRt.Release(); Destroy(_vrRt); }
            foreach (var rt in _vrCards) if (rt != null) { rt.Release(); Destroy(rt); }
            foreach (var s in _vrShots) if (s != null) Destroy(s);
            if (_fade != null) Destroy(_fade.gameObject);
            if (_thumb != null) Destroy(_thumb);
            if (_harmony != null) _harmony.UnpatchSelf();
        }

        private void OnApplicationQuit() { if (_vr != null) _vr.Stop(0f); } // never leave the compositor faded out
    }

    /// <summary>Desktop fade-in when the scene is ready: a full-window black overlay from opaque to clear.</summary>
    public sealed class FadeOverlay : MonoBehaviour
    {
        private Image _img;
        private float _start, _len;

        public void Play(float seconds)
        {
            if (_img == null)
            {
                var c = gameObject.AddComponent<Canvas>(); c.renderMode = RenderMode.ScreenSpaceOverlay; c.sortingOrder = 32000;
                var go = new GameObject("Black", typeof(RectTransform)); go.transform.SetParent(transform, false);
                var rt = (RectTransform)go.transform; rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one; rt.offsetMin = rt.offsetMax = Vector2.zero;
                _img = go.AddComponent<Image>(); _img.raycastTarget = false;
            }
            _start = Time.realtimeSinceStartup; _len = Mathf.Max(0.01f, seconds);
            _img.color = Color.black; gameObject.SetActive(true); enabled = true;
        }

        public void Stop() { gameObject.SetActive(false); }

        /// <summary>Opaque black until Play.</summary>
        public void Hold() { Play(1f); _start = float.MaxValue / 2f; }

        private void Update()
        {
            float a = Mathf.Min(1f, 1f - (Time.realtimeSinceStartup - _start) / _len);
            if (a <= 0f) { gameObject.SetActive(false); return; }
            _img.color = new Color(0f, 0f, 0f, a);
        }
    }

    /// <summary>The summary box at the top of the desktop window; enabled only while shown (no OnGUI cost otherwise).</summary>
    public sealed class SummaryBox : MonoBehaviour
    {
        private void OnDestroy() { if (_back != null) Destroy(_back); }
        private string _text = "";
        private float _until;
        private GUIStyle _style;
        private Texture2D _back;

        public void Show(string text, float seconds) { _text = text; _until = Time.realtimeSinceStartup + seconds; enabled = true; }

        private void Update() { if (Time.realtimeSinceStartup > _until) enabled = false; }

        private void OnGUI()
        {
            if (_style == null)
            {
                _back = new Texture2D(1, 1) { hideFlags = HideFlags.DontSave }; _back.SetPixel(0, 0, new Color(0f, 0f, 0f, 0.6f)); _back.Apply();
                _style = new GUIStyle(GUI.skin.label) { fontSize = 18, alignment = TextAnchor.MiddleCenter, wordWrap = true };
                _style.normal.textColor = Color.white;
            }
            float w = Mathf.Min(900f, Screen.width - 40f);
            var size = _style.CalcHeight(new GUIContent(_text), w - 16f);
            var r = new Rect((Screen.width - w) / 2f, 12f, w, size + 12f);
            GUI.DrawTexture(r, _back); // VaM's IMGUI box has no visible background (ls1)
            GUI.Label(r, _text, _style);
        }
    }
}
