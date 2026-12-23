using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;

namespace VamPerf.Dlss
{
    /// <summary>
    /// NVIDIA DLSS / DLAA on VaM's desktop camera (off by default). The camera renders at a lower resolution with a
    /// sub-pixel jitter into a target of ours; NVIDIA's DLSS (NGX, our native part) upscales it with the motion vectors and depth of
    /// RealismStack's motion-vector slot; the result goes into the window before VaM's UI cameras draw on top.
    /// DLSS, DLAA and NVIDIA are trademarks of NVIDIA Corporation; VamPerf is not endorsed by NVIDIA.
    /// Desktop only for now; VR (per-eye subrects of the eye texture) comes after the desktop checks.
    /// </summary>
    [BepInPlugin(Guid, "VamPerf DLSS", "0.9.2")]
    public class DlssPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.dlss";
        internal static BepInEx.Logging.ManualLogSource Log;
        internal const string WantKey = "VamPerf.MotionVectors.Want", ResetKey = "VamPerf.MotionVectors.Reset";
        // for RealismStack (left): ActiveKey = true while DLSS upscales the monitor camera (its own screen passes then see the RENDER-resolution
        // picture, before DLSS); PostKey = object[] { Material, int pass } it may publish: DLSS's final blit of its output to the window runs
        // that material (sharpen / dither after the upscale). Main thread; null = none.
        internal const string ActiveKey = "VamPerf.Dlss.Active", PostKey = "VamPerf.Dlss.Post";

        private ConfigEntry<string> _mode;
        private Upscale _up;
        private readonly List<KeyValuePair<float, string>> _modeSteps = new List<KeyValuePair<float, string>>();
        private readonly List<KeyValuePair<float, string>> _signSteps = new List<KeyValuePair<float, string>>();
        private readonly List<float> _shots = new List<float>();
        private int _modeNext, _shotNext, _signNext;
        private float _loadedAt = -1f, _logAt;
        private bool _wasLoading = true, _broken, _standin, _native, _nativeStarted, _reported;
        private string _dataDir; private int _ngxLog;
        private readonly List<KeyValuePair<float, string>> _plainSteps = new List<KeyValuePair<float, string>>(); private int _plainNext;
        private readonly List<KeyValuePair<float, string>> _testSteps = new List<KeyValuePair<float, string>>(); private int _testNext;
        private readonly List<KeyValuePair<float, string>> _modelSteps = new List<KeyValuePair<float, string>>(); private int _modelNext;
        private ConfigEntry<string> _model; private string _modelNow;
        private float _mvX0 = -1f, _mvY0 = -1f, _jx0 = 1f, _jy0 = 1f;
        private readonly MipBias _mip = new MipBias(); private ConfigEntry<bool> _mipOn; private ConfigEntry<float> _mipExtra, _mipFloor; private bool _mipSkinCfg = true; private float _mipNow, _mipAt, _waitSince = -1f;
        private void ResetTestState() { Upscale.MvX = _mvX0; Upscale.MvY = _mvY0; Upscale.JitX = _jx0; Upscale.JitY = _jy0; Upscale.ShowPlain = false; Upscale.SkipEval = false; Upscale.JScale = 1f; Upscale.MipOn = true; Upscale.MipExtra = _mipExtra != null ? _mipExtra.Value : -1f; Upscale.MipFloor = _mipFloor != null ? _mipFloor.Value : -1f; Upscale.Spin = 0f; }

        private VamPerf.Shared.ModuleStatus _status;   // hub: BepInEx\VamPerf\status\Dlss.json

        private void Awake()
        {
            Log = Logger;
            _status = new VamPerf.Shared.ModuleStatus("Dlss", Info.Metadata.Version.ToString());
            if (!Config.Bind("General", "Enabled", false, "Turn the DLSS module on/off (off by default). Needs a graphics card that supports DLSS and RealismStack (its motion vectors).").Value) { Logger.LogInfo("DLSS disabled in config."); _status.Set(VamPerf.Shared.ModuleStatus.Off, "Switched off in its settings."); return; }
            _mode = Config.Bind("DLSS", "Mode", "Quality", new ConfigDescription("DLAA = full resolution (anti-aliasing only); Quality ~67 %, Balanced ~58 %, Performance 50 %, UltraPerformance ~33 % of the window, upscaled by DLSS. Off = VaM's normal rendering.",
                new AcceptableValueList<string>("Off", "DLAA", "Quality", "Balanced", "Performance", "UltraPerformance")));
            _model = Config.Bind("DLSS", "Model", "Transformer45", new ConfigDescription("DLSS model: Transformer45 = DLSS 4.5 second-generation transformer (sharpest, most stable, costs the most GPU time), Transformer = the previous transformer, CNN = the older, cheapest model, Auto = 4.5 on RTX 40 / 50, the previous transformer on RTX 20 / 30.",
                new AcceptableValueList<string>("Transformer45", "Transformer", "CNN", "Auto")));
            _modelNow = DlssModels.Resolve(_model.Value, SystemInfo.graphicsDeviceName); _model.SettingChanged += (a, b) => { _modelNow = DlssModels.Resolve(_model.Value, SystemInfo.graphicsDeviceName); if (_up != null) Apply(_up.ModeName); };
            _mipOn = Config.Bind("DLSS", "TextureMipBias", true, "Sharper textures: while DLSS renders below the window size, textures are sampled as finely as at the window's size (bias log2(render / window) + MipBiasExtra, not below MipBiasFloor), the DLSS guideline (detail 83-93 % of DLAA's). Runtime only, every original value is put back.");
            _mipExtra = Config.Bind("DLSS", "MipBiasExtra", -1f, new ConfigDescription("With TextureMipBias: the bias is log2(render / window) + this (the DLSS guideline: -1). 0 = sampled at the window's resolution.", new AcceptableValueRange<float>(-2f, 0f)));
            _mipFloor = Config.Bind("DLSS", "MipBiasFloor", -1f, new ConfigDescription("With TextureMipBias, in Balanced / Performance / UltraPerformance: the bias never goes below this (at the guideline's -1.79 / -2.0, and still at -1.58, fine regular fabric showed moire; at -1.0 none). Quality and DLAA keep the guideline value.", new AcceptableValueRange<float>(-3f, 0f)));
            _mipSkinCfg = _mip.SkinOnly = Config.Bind("DLSS", "MipBiasSkinOnly", false, "With TextureMipBias: only the Persons' skin textures get the bias. Off = every texture (the DLSS guideline: the bed weave then looks like DLAA's, texture detail 83-93 % of DLAA).").Value;
            Parse(Config.Bind("Test", "ModelSteps", "", "Test only: 'seconds:Model+seconds:Model' after the scene load.").Value, _modelSteps);
            _standin = Config.Bind("Test", "Standin", false, "Test only: a plain bilinear upscale instead of DLSS (to measure what the lower render resolution alone gives).").Value;
            var ms = Config.Bind("Test", "MvScale", "-1/-1", "Test only: motion-vector scale x/y as multiples of the render width / height (RealismStack's vectors: -1/-1).").Value.Split('/');
            var js = Config.Bind("Test", "JitterSign", "1/1", "Test only: sign x/y of the jitter offset handed to DLSS.").Value.Split('/');
            _mvX0 = F(ms, 0, -1f); _mvY0 = F(ms, 1, -1f); _jx0 = F(js, 0, 1f); _jy0 = F(js, 1, 1f); ResetTestState();
            Parse(Config.Bind("Test", "ModeSteps", "", "Test only: 'seconds:Mode+seconds:Mode' after the scene load.").Value, _modeSteps);
            Parse(Config.Bind("Test", "JitterSignSteps", "", "Test only: 'seconds:jx/jy[/mvx/mvy]+...' after the scene load (jitter sign / MV scale check).").Value, _signSteps);
            foreach (var s in Config.Bind("Test", "ScreenshotSeconds", "", "Test only: window screenshots at these seconds after the scene load ('+' between), BepInEx\\VamPerf\\dlss_*.png.").Value.Split('+'))
            { float t; if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out t)) _shots.Add(t); }
            _dataDir = Path.Combine(Path.Combine(Paths.BepInExRootPath, "VamPerf"), "dlss");
            _ngxLog = Config.Bind("Debug", "NgxLog", 0, "The DLSS runtime's own log in BepInEx\\VamPerf\\dlss\\ngx_log.txt: 0 off, 1 on, 2 verbose.").Value;
            Parse(Config.Bind("Test", "TestSteps", "", "Test only: 'seconds:key=value/key=value+...', keys plain / skipeval (0/1), jscale, jx, jy, mvx, mvy.").Value, _testSteps);
            Parse(Config.Bind("Test", "ShowPlainSteps", "", "Test only: 'seconds:1' shows the plain render-resolution picture instead of DLSS's output, 'seconds:0' DLSS again ('+' between).").Value, _plainSteps);
            _mode.SettingChanged += (a, b) => Apply(_mode.Value);
            _native = false; if (!_standin) { try { _native = Native.Load(); } catch (Exception e) { Logger.LogWarning("DLSS native part: " + e.Message); } }
            var dir = Path.GetDirectoryName(typeof(Native).Assembly.Location); bool _filesThere = File.Exists(Path.Combine(dir, "VamPerfDlss.dll")) && File.Exists(Path.Combine(dir, "nvngx_dlss.dll"));   // absent = a build without DLSS: "off", not "failed"
            if (!_standin && !_native) { Logger.LogWarning("DLSS stays off: its native part or NVIDIA's nvngx_dlss.dll is missing"); _broken = true; _status.Set(_filesThere ? VamPerf.Shared.ModuleStatus.Failed : VamPerf.Shared.ModuleStatus.Off, _filesThere ? "Its DLSS files could not be loaded: VaM renders as usual." : "Its DLSS files are not installed: VaM renders as usual."); return; }
            _status.Set(VamPerf.Shared.ModuleStatus.Running);
            Logger.LogInfo("DLSS on (" + (_standin ? "TEST stand-in upscaler" : "NVIDIA DLSS") + "), mode " + _mode.Value);
        }

        private static float F(string[] a, int i, float d) { float v; return a.Length > i && float.TryParse(a[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : d; }

        private static void Parse(string steps, List<KeyValuePair<float, string>> into)
        {
            foreach (var s in steps.Split('+'))
            {
                int c = s.IndexOf(':'); float t;
                if (c > 0 && float.TryParse(s.Substring(0, c), NumberStyles.Float, CultureInfo.InvariantCulture, out t)) into.Add(new KeyValuePair<float, string>(t, s.Substring(c + 1).Trim()));
            }
        }

        // test closeup: the desktop camera moved (not turned) so that Person's head sits d metres ahead of it
        private void TestCloseUp(SuperController sc, Transform cam, float d)
        {
            var a = sc.GetAtomByUid("Person"); Rigidbody head = null;
            if (a != null) foreach (var rb in a.GetComponentsInChildren<Rigidbody>(true)) if (rb.name == "head") { head = rb; break; }
            if (head == null) { Logger.LogWarning("DLSS test closeup: no Person head"); return; }
            sc.navigationRig.position += head.position - cam.forward * d - cam.position;
            Logger.LogInfo("DLSS test closeup: camera " + d.ToString("0.00", CultureInfo.InvariantCulture) + " m from Person's head");
        }

        // test cas: RealismStack's CAS strength set live (its config entry; the runner guards the cfg file)
        private void TestCas(float v)
        {
            PluginInfo pi;
            if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("dev.vamperf.realismstack", out pi) || pi.Instance == null) { Logger.LogWarning("DLSS test cas: no RealismStack"); return; }
            var cfg = pi.Instance.Config; var def = new ConfigDefinition("Sharpen", "CAS strength");
            if (!cfg.ContainsKey(def)) { Logger.LogWarning("DLSS test cas: no [Sharpen] CAS strength"); return; }
            cfg[def].BoxedValue = v; Logger.LogInfo("DLSS test cas: RealismStack CAS strength " + v.ToString("0.00", CultureInfo.InvariantCulture));
        }

        private void Update()
        {
            if (_mode == null || _broken) return;
            try
            {
                var sc = SuperController.singleton;
                if (sc == null) return;
                bool loading = sc.isLoading;
                if (_wasLoading && !loading) { _loadedAt = Time.unscaledTime; _modeNext = 0; _shotNext = 0; _signNext = 0; _plainNext = 0; _testNext = 0; _modelNext = 0; ResetTestState(); }   // test steps start over per load: an earlier scene (VaM's start scene) must not leave its values on
                _wasLoading = loading;
                // shortcut: desktop only; in VR the module stays out until the per-eye path exists
                var cam = UnityEngine.XR.XRSettings.enabled ? null : sc.MonitorCenterCamera;
                if (UnityEngine.XR.XRSettings.enabled) _status.Set(VamPerf.Shared.ModuleStatus.StoodDown, "Desktop only for now: in VR VaM renders as usual."); else _status.Set(VamPerf.Shared.ModuleStatus.Running);
                if (_up != null && (cam == null || _up.Cam != cam)) { _up.Remove(); _up = null; AppDomain.CurrentDomain.SetData(WantKey, null); AppDomain.CurrentDomain.SetData(ActiveKey, null); }
                if (_up == null && cam != null) { _up = cam.gameObject.AddComponent<Upscale>(); _up.Cam = cam; _up.Real = _native; Apply(_mode.Value); }
                bool skinOnly = _mipSkinCfg && !Upscale.MipAll;   // test mipall: every texture (switch skin -> all only; all -> skin keeps the others biased until Off)
                if (skinOnly != _mip.SkinOnly) { _mip.SkinOnly = skinOnly; _mipAt = -100f; }
                float mipWant = _native && _up != null && _up.Scale > 0f && _mipOn.Value && Upscale.MipOn ? Mathf.Max(_up.Scale < 0.66f ? Upscale.MipFloor : -9f, Mathf.Min(0f, Mathf.Log(_up.Scale, 2f) + Upscale.MipExtra)) : 0f;   // the floor only below Quality's render size
                if (mipWant != _mipNow || (mipWant != 0f && (Time.unscaledTime - _mipAt > (Time.unscaledTime - _loadedAt < 60f ? 10f : 60f) || _loadedAt == Time.unscaledTime))) { string was = _mip.Found; _mip.Set(mipWant); if (mipWant != _mipNow || _mip.Found != was) Logger.LogInfo("DLSS texture mip bias " + mipWant.ToString("0.00", CultureInfo.InvariantCulture) + " on " + _mip.Count + " textures" + (_mip.SkinOnly ? " (skin only: " + _mip.Found + ")" : "")); _mipNow = mipWant; _mipAt = Time.unscaledTime; }
                if (_native && !_nativeStarted && _up != null && _up.Low != null) { _nativeStarted = true; if (!Native.Start(_up.Low, _dataDir, _ngxLog)) Stop("no D3D11 device"); }
                if (_native && _nativeStarted)
                {
                    int st = Native.VpState();
                    if (st < 0) { Stop(Native.Describe(st)); return; }
                    if (st >= 1 && !_reported) { _reported = true; Logger.LogInfo("DLSS: NVIDIA NGX ready, DLSS available"); }
                    if (Time.unscaledTime - _logAt >= 5f && _up != null && _up.Scale > 0f)
                    { _logAt = Time.unscaledTime; float gms = Native.VpGpuMs(); Logger.LogInfo("DLSS: " + Native.Describe(st) + ", " + _up.ModeName + " / " + _up.ModelName + ", DLSS GPU " + (gms < 0f ? "-" : gms.ToString("0.000", CultureInfo.InvariantCulture)) + " ms per frame, " + Native.VpEvaluated() + " frames evaluated" + (_up.Waiting != null ? ", waiting: " + _up.Waiting : "") + ", resets " + _up.Resets + ", shown out / plain " + _up.BlitOut + " / " + _up.BlitLow + ", through RealismStack's pass " + _up.BlitPost + " (" + _up.LastPost + ")" + ", jitter in projection " + _up.JitterSeen.ToString("0.0000", CultureInfo.InvariantCulture) + " px"); _up.Resets = 0; _up.BlitOut = _up.BlitLow = _up.BlitPost = 0; }
                }
                if (_up != null && _up.Scale > 0f && _up.Waiting != null && !loading && _loadedAt >= 0f && Time.unscaledTime - _loadedAt > 5f) { if (_waitSince < 0f) _waitSince = Time.unscaledTime; else if (Time.unscaledTime - _waitSince > 5f) { Stop("waited 5 s for " + _up.Waiting); return; } }
                else _waitSince = -1f;
                if (UnityEngine.XR.XRSettings.enabled) VrScaleProbe.Drive(sc.ViveCenterCamera != null && sc.ViveCenterCamera.isActiveAndEnabled ? sc.ViveCenterCamera : sc.OVRCenterCamera);
                if (Upscale.Spin != 0f && cam != null && sc.navigationRig != null) sc.navigationRig.RotateAround(cam.transform.position, Vector3.up, Upscale.Spin * Time.unscaledDeltaTime);
                if (Upscale.CloseUp > 0f && cam != null && sc.navigationRig != null) { TestCloseUp(sc, cam.transform, Upscale.CloseUp); Upscale.CloseUp = 0f; }
                if (Upscale.Cas >= 0f) { TestCas(Upscale.Cas); Upscale.Cas = -1f; }
                if (_loadedAt < 0f) return;
                float since = Time.unscaledTime - _loadedAt;
                if (_modelNext < _modelSteps.Count && since >= _modelSteps[_modelNext].Key) { _modelNow = DlssModels.Resolve(_modelSteps[_modelNext].Value, SystemInfo.graphicsDeviceName); if (_up != null) Apply(_up.ModeName); Logger.LogInfo("DLSS test step " + since.ToString("0.0", CultureInfo.InvariantCulture) + " s: model " + _modelNow); _modelNext++; }
                if (_modeNext < _modeSteps.Count && since >= _modeSteps[_modeNext].Key) { Apply(_modeSteps[_modeNext].Value); Logger.LogInfo("DLSS test step " + since.ToString("0.0", CultureInfo.InvariantCulture) + " s: " + _modeSteps[_modeNext].Value); _modeNext++; }
                if (_signNext < _signSteps.Count && since >= _signSteps[_signNext].Key)
                {
                    var p = _signSteps[_signNext].Value.Split('/'); Upscale.JitX = F(p, 0, 1f); Upscale.JitY = F(p, 1, 1f); if (p.Length >= 4) { Upscale.MvX = F(p, 2, -1f); Upscale.MvY = F(p, 3, -1f); }
                    Logger.LogInfo("DLSS test jitter sign " + Upscale.JitX + "/" + Upscale.JitY + ", MV scale " + Upscale.MvX + "/" + Upscale.MvY); _signNext++;
                }
                if (_testNext < _testSteps.Count && since >= _testSteps[_testNext].Key) { foreach (var kv in _testSteps[_testNext].Value.Split('/')) Upscale.Set(kv); Logger.LogInfo("DLSS test step: " + _testSteps[_testNext].Value); _testNext++; }
                if (_plainNext < _plainSteps.Count && since >= _plainSteps[_plainNext].Key) { Upscale.ShowPlain = _plainSteps[_plainNext].Value == "1"; Logger.LogInfo("DLSS test: showing " + (Upscale.ShowPlain ? "the plain render-resolution picture" : "DLSS's output")); _plainNext++; }
                if (_shotNext < _shots.Count && since >= _shots[_shotNext])
                {
                    var f = Path.Combine(Path.Combine(Paths.BepInExRootPath, "VamPerf"), "dlss_" + DateTime.Now.ToString("HHmmss_fff", CultureInfo.InvariantCulture) + "_" + (_up != null ? _up.ModeName : "none") + "_j" + Upscale.JitX + Upscale.JitY + "_m" + Upscale.MvX + Upscale.MvY + (Upscale.ShowPlain ? "_plain" : "") + (_mipNow != 0f ? "_mip" + _mipNow.ToString("0.00", CultureInfo.InvariantCulture) : "") + ".png");
                    ScreenCapture.CaptureScreenshot(f); Logger.LogInfo("DLSS shot " + f); _shotNext++;
                }
            }
            catch (Exception e) { Stop("error: " + e); }
        }

        private void Stop(string why)
        {
            _broken = true;
            _mip.Restore(); _mipNow = 0f;
            if (_up != null) _up.Remove(); _up = null;
            AppDomain.CurrentDomain.SetData(WantKey, null); AppDomain.CurrentDomain.SetData(ActiveKey, null);
            Logger.LogError("DLSS stopped for this session, VaM renders as usual: " + why);
            _status.Set(VamPerf.Shared.ModuleStatus.Failed, "Stopped for this session, VaM renders as usual: " + why);
        }

        private void Apply(string mode)
        {
            if (_up == null) return;
            float s; int q;
            switch (mode)
            {
                case "DLAA": s = 1f; q = 5; break;
                case "Quality": s = 0.667f; q = 2; break;
                case "Balanced": s = 0.58f; q = 1; break;
                case "Performance": s = 0.5f; q = 0; break;
                case "UltraPerformance": s = 0.333f; q = 3; break;
                default: s = 0f; q = -1; break; // Off
            }
            _up.Scale = s; _up.Quality = q; _up.ModeName = mode;
            // the model = NGX render preset: M (L in Ultra Performance) = DLSS 4.5 transformer, K = previous transformer, E = the last CNN preset
            _up.Preset = _modelNow == "CNN" ? 5 : _modelNow == "Transformer" ? 11 : mode == "UltraPerformance" ? 12 : 13; _up.ModelName = _modelNow;
            // RealismStack renders motion vectors (+ our depth) only while someone asks for them
            AppDomain.CurrentDomain.SetData(WantKey, _native && s > 0f ? (object)true : null);
            AppDomain.CurrentDomain.SetData(ActiveKey, s > 0f ? (object)true : null);
        }

        private void OnDestroy()
        {
            _mip.Restore();
            if (_up != null) _up.Remove();
            AppDomain.CurrentDomain.SetData(WantKey, null); AppDomain.CurrentDomain.SetData(ActiveKey, null);
            if (_nativeStarted) Native.Issue(Native.EvShutdown, IntPtr.Zero); // runs on the render thread; the process ends after it
        }
    }

    // test only (VR DLSS probe): does a renderViewportScale set back to 1 after the eye render reach the compositor as full bounds?
    internal sealed class VrScaleProbe : MonoBehaviour
    {
        private static VrScaleProbe _on; private static int _logged;
        internal static void Drive(Camera cam)
        {
            if (Upscale.VrScale > 0f && cam != null && _on == null) { _on = cam.gameObject.AddComponent<VrScaleProbe>(); DlssPlugin.Log.LogInfo("DLSS test vrscale " + Upscale.VrScale + (Upscale.VrReset ? " (back to 1 after the render)" : "") + " on " + cam.name); }
            else if (Upscale.VrScale <= 0f && _on != null) { Destroy(_on); _on = null; UnityEngine.XR.XRSettings.renderViewportScale = 1f; DlssPlugin.Log.LogInfo("DLSS test vrscale off"); }
        }
        private void OnPreCull() { if (Upscale.VrScale > 0f) UnityEngine.XR.XRSettings.renderViewportScale = Upscale.VrScale; }
        private void OnPostRender() { if (Upscale.VrReset) UnityEngine.XR.XRSettings.renderViewportScale = 1f; if (Upscale.VrMirror > 0 && Time.frameCount % 30 == 0) { Upscale.VrMirror--; Mirror(); } if (_logged++ < 3) DlssPlugin.Log.LogInfo("DLSS test vrscale: eye texture " + UnityEngine.XR.XRSettings.eyeTextureWidth + " x " + UnityEngine.XR.XRSettings.eyeTextureHeight + ", viewport scale now " + UnityEngine.XR.XRSettings.renderViewportScale); }
        private void OnDestroy() { UnityEngine.XR.XRSettings.renderViewportScale = 1f; }

        // test vrmirror: the compositor's own copy of each eye (what it was given to show), saved as PNG
        private static void Mirror()
        {
            var comp = Valve.VR.OpenVR.Compositor; if (comp == null) { DlssPlugin.Log.LogWarning("DLSS test vrmirror: no compositor"); return; }
            var dev = new RenderTexture(16, 16, 0); dev.Create();
            var outRt = RenderTexture.GetTemporary(960, 1005, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            try
            {
                foreach (var eye in new[] { Valve.VR.EVREye.Eye_Left, Valve.VR.EVREye.Eye_Right })
                {
                    IntPtr srv = IntPtr.Zero; var err = comp.GetMirrorTextureD3D11(eye, dev.GetNativeTexturePtr(), ref srv);
                    if (err != Valve.VR.EVRCompositorError.None || srv == IntPtr.Zero) { DlssPlugin.Log.LogWarning("DLSS test vrmirror " + eye + ": " + err); continue; }
                    var ext = Texture2D.CreateExternalTexture(960, 1005, TextureFormat.RGBA32, false, false, srv);
                    Graphics.Blit(ext, outRt);
                    var was = RenderTexture.active; RenderTexture.active = outRt;
                    var tex = new Texture2D(960, 1005, TextureFormat.RGB24, false); tex.ReadPixels(new Rect(0, 0, 960, 1005), 0, 0); tex.Apply();
                    RenderTexture.active = was;
                    var path = Path.Combine(Path.Combine(Paths.BepInExRootPath, "VamPerf"), "vrmirror_" + DateTime.Now.ToString("HHmmss_fff", CultureInfo.InvariantCulture) + "_" + eye + "_scale" + Upscale.VrScale.ToString("0.00", CultureInfo.InvariantCulture) + (Upscale.VrReset ? "_reset" : "") + ".png");
                    File.WriteAllBytes(path, tex.EncodeToPNG()); Destroy(tex); Destroy(ext);
                    comp.ReleaseMirrorTextureD3D11(srv);
                    DlssPlugin.Log.LogInfo("DLSS test vrmirror " + path);
                }
            }
            catch (Exception e) { DlssPlugin.Log.LogWarning("DLSS test vrmirror: " + e.Message); }
            finally { RenderTexture.ReleaseTemporary(outRt); dev.Release(); Destroy(dev); }
        }
    }

    /// <summary>
    /// On VaM's desktop camera: OnPreCull points the camera at a render-resolution target and jitters its projection (Unity's
    /// nonJitteredProjectionMatrix keeps the clean one for the motion vectors); OnPreRender queues DLSS for the end of this camera's
    /// render; OnPostRender gives the camera back and draws the result into the window, before the UI cameras that render after it.
    /// </summary>
    [RequireComponent(typeof(Camera))]
    public class Upscale : MonoBehaviour
    {
        public Camera Cam;
        public float Scale;          // 0 = off
        public int Quality = -1;     // NVSDK_NGX_PerfQuality_Value
        public bool Real;            // NVIDIA DLSS (else the test stand-in)
        public string ModeName = "Off";
        public int Preset; public string ModelName = "";
        public string Waiting;       // why the last frame was not upscaled by DLSS (null = it was)
        public int Resets; public float JitterSeen; // diagnostics: resets handed to DLSS, jitter still in the projection at render time (render px)
        internal static float MvX = -1f, MvY = -1f, JitX = 1f, JitY = 1f;
        internal static bool ShowPlain, SkipEval, MipOn = true, JLag, Late, MipAll; internal static float JScale = 1f, MipExtra = -1f, MipFloor = -1f; internal static int JProbe; internal static float Spin, CloseUp, Cas = -1f, VrScale; internal static bool VrReset; internal static int VrMirror; /* test vrscale / vrreset: XRSettings.renderViewportScale on the VR eye camera, optionally back to 1 after its render (VR DLSS probe) */ /* test: spin = deg/s camera turn; closeup = camera that many m in front of Person's head (once); cas = RealismStack CAS strength */ public int BlitOut, BlitLow, BlitPost; public string LastPost = "none";
        internal static void Set(string kv)
        {
            var p = kv.Split('='); if (p.Length != 2) return; float v; if (!float.TryParse(p[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v)) return;
            switch (p[0].Trim()) { case "plain": ShowPlain = v != 0f; break; case "mip": MipOn = v != 0f; break; case "mipx": MipExtra = v; break; case "mipfloor": MipFloor = v; break; case "skipeval": SkipEval = v != 0f; break; case "jscale": JScale = v; break; case "jx": JitX = v; break; case "jy": JitY = v; break; case "mvx": MvX = v; break; case "mvy": MvY = v; break; case "jlag": JLag = v != 0f; break; case "mipall": MipAll = v != 0f; break; case "late": Late = v != 0f; break; case "jprobe": JProbe = (int)v; break; case "spin": Spin = v; break; case "closeup": CloseUp = v; break; case "cas": Cas = v; break; case "vrscale": VrScale = v; break; case "vrreset": VrReset = v != 0f; break; case "vrmirror": VrMirror = (int)v; break; }
        }
        private RenderTexture _low, _out;
        public RenderTexture Low { get { return _low; } }
        private bool _active, _queued;
        private int _phase, _lastReset = int.MinValue;
        private float _jx, _jy, _pjx, _pjy, _ppjx, _ppjy;   // test jlag: the previous frame's jitter
        private Texture2D _probeTex; private float[] _probeRow, _probeCol;

        // test jprobe (with a large jscale): how far the render-size picture really moved since the last frame, against this frame's jitter
        // step and last frame's: tells whether the projection set in OnPreCull is the one this frame was drawn with
        private void Probe()
        {
            int w = _low.width, h = _low.height;
            var tmp = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32);
            Graphics.Blit(_low, tmp);
            var was = RenderTexture.active; RenderTexture.active = tmp;
            if (_probeTex == null || _probeTex.width != w || _probeTex.height != h) _probeTex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            _probeTex.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            RenderTexture.active = was; RenderTexture.ReleaseTemporary(tmp);
            var px = _probeTex.GetPixels32();
            var row = new float[w]; var col = new float[h];
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { var c = px[y * w + x]; float l = c.r + 2 * c.g + c.b; row[x] += l; col[y] += l; }
            if (_probeRow != null && _probeRow.Length == w && _probeCol.Length == h)
                DlssPlugin.Log.LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "DLSS jitter probe: picture moved {0:0.00}, {1:0.00} px; this frame's jitter step {2:0.00}, {3:0.00}; last frame's {4:0.00}, {5:0.00}",
                    Shift(_probeRow, row, 24), Shift(_probeCol, col, 24), _jx - _pjx, _jy - _pjy, _pjx - _ppjx, _pjy - _ppjy));
            _probeRow = row; _probeCol = col;
        }

        // b is a moved by s (b[i] = a[i - s]): the s with the least mean squared difference, refined by a parabola
        private static float Shift(float[] a, float[] b, int max)
        {
            var e = new double[2 * max + 1];
            for (int s = -max; s <= max; s++)
            {
                double sum = 0; int n = 0;
                for (int i = max; i < a.Length - max; i++) { double d = b[i] - a[i - s]; sum += d * d; n++; }
                e[s + max] = sum / n;
            }
            int k = 0; for (int i = 1; i < e.Length; i++) if (e[i] < e[k]) k = i;
            double f = 0; if (k > 0 && k < e.Length - 1) { double den = e[k - 1] - 2 * e[k] + e[k + 1]; if (den > 0) f = 0.5 * (e[k - 1] - e[k + 1]) / den; }
            return (float)(k - max + f);
        }
        private IntPtr _lateAt; private CommandBuffer _lateCb;   // test late: the evaluate issued from the output camera instead of AfterEverything
        private CommandBuffer _cb;
        private IntPtr _ring; private int _slot;
        private static readonly int FrameSize = Marshal.SizeOf(typeof(DlssFrame));
        private Texture _depthTex, _mvTex; private IntPtr _depthPtr, _mvPtr, _lowPtr, _outPtr;

        private void OnPreCull()
        {
            if (_cb != null) _cb.Clear();   // a frame without a fresh evaluate must not replay the last one (Off, a camera drawing into a texture): its textures may be freed
            if (!_given && Cam != null && Cam.targetTexture == _low) { Cam.targetTexture = null; if (Real) Cam.ResetProjectionMatrix(); }   // the output camera missed a frame
            _given = true;
            if (_outCam != null) _outCam.enabled = false;   // on again below while DLSS works
            _active = false; _queued = false; _frame = Time.frameCount;
            if (Scale <= 0f && _low != null) { Release(); if (Real && Native.VpEventFunc != null) Native.Issue(Native.EvRelease, IntPtr.Zero); }   // Off: no GPU memory kept
            if (Scale <= 0f || Cam == null || Cam.targetTexture != null) return; // a camera that already draws into a texture is left alone
            int ow = Cam.pixelWidth, oh = Cam.pixelHeight;
            int w = Mathf.Max(64, Mathf.RoundToInt(ow * Scale)), h = Mathf.Max(64, Mathf.RoundToInt(oh * Scale));
            if (_low == null || _low.width != w || _low.height != h || (Real && (_out == null || _out.width != ow || _out.height != oh)))
            {
                Release();
                // DLSS: linear half-float input (no sRGB views), output written by NGX through a UAV
                _low = new RenderTexture(w, h, 24, Real ? RenderTextureFormat.ARGBHalf : (Cam.allowHDR ? RenderTextureFormat.DefaultHDR : RenderTextureFormat.Default)) { antiAliasing = 1, name = "VamPerfDlssLow" };
                _low.Create(); _lowPtr = _low.GetNativeTexturePtr();
                if (Real) { _out = new RenderTexture(ow, oh, 0, RenderTextureFormat.ARGBHalf) { enableRandomWrite = true, name = "VamPerfDlssOut" }; _out.Create(); _outPtr = _out.GetNativeTexturePtr(); }
                DlssPlugin.Log.LogInfo("DLSS render target " + w + " x " + h + " for " + ow + " x " + oh + " (" + ModeName + ")");
            }
            Cam.targetTexture = _low; _given = false;
            EnsureOutCam();
            if (Real)
            {
                // Halton(2,3) over enough phases for the upscale factor (NVIDIA: ~8 x (out / render)^2)
                int phases = Mathf.Clamp(Mathf.RoundToInt(8f / (Scale * Scale)), 8, 72);
                _phase = (_phase + 1) % phases;
                _ppjx = _pjx; _ppjy = _pjy; _pjx = _jx; _pjy = _jy;
                _jx = (Halton(_phase + 1, 2) - 0.5f) * JScale; _jy = (Halton(_phase + 1, 3) - 0.5f) * JScale; // render pixels
                Cam.ResetProjectionMatrix();
                var p = Cam.projectionMatrix;
                Cam.nonJitteredProjectionMatrix = p;
                p.m02 += 2f * _jx / w; p.m12 += 2f * _jy / h;
                Cam.projectionMatrix = p;
                Shader.SetGlobalVector("_VamPerfJitter", new Vector4(_jx, _jy, 0f, 0f));
            }
            _active = true;
        }

        private void OnPreRender()
        {
            if (!_active || !Real) return;
            if (_cb == null) { _cb = new CommandBuffer { name = "VamPerfDlss" }; Cam.AddCommandBuffer(CameraEvent.AfterEverything, _cb); }
            _cb.Clear();
            int st = Native.VpState();
            if (st < 1) { Waiting = "the DLSS runtime"; return; }
            var depth = Shader.GetGlobalTexture("_VamPerfDepth"); var mv = Shader.GetGlobalTexture("_VamPerfMotionVectors");
            if (depth == null || mv == null) { Waiting = "motion vectors (RealismStack on, its motion-vector slot?)"; return; }
            if (depth.width != _low.width || depth.height != _low.height || mv.width != _low.width || mv.height != _low.height) { Waiting = "motion vectors at the render size"; return; }
            if (!ReferenceEquals(depth, _depthTex)) { _depthTex = depth; _depthPtr = depth.GetNativeTexturePtr(); }
            if (!ReferenceEquals(mv, _mvTex)) { _mvTex = mv; _mvPtr = mv.GetNativeTexturePtr(); }
            var r = AppDomain.CurrentDomain.GetData(DlssPlugin.ResetKey);
            int rv = r is int ? (int)r : 0;
            var f = new DlssFrame
            {
                Color = _lowPtr, Output = _outPtr, Depth = _depthPtr, Mv = _mvPtr,
                RenderW = _low.width, RenderH = _low.height, OutW = _out.width, OutH = _out.height,
                JitterX = JitX * (JLag ? _pjx : _jx), JitterY = JitY * (JLag ? _pjy : _jy), MvScaleX = MvX * _low.width, MvScaleY = MvY * _low.height,
                Reset = rv != _lastReset ? 1 : 0, Quality = Quality, Preset = Preset,
                Flags = Native.FlagHdr | Native.FlagMvLowRes | Native.FlagDepthInverted | Native.FlagAutoExposure,
            };
            _lastReset = rv; if (f.Reset != 0) Resets++;
            JitterSeen = Mathf.Abs(Cam.projectionMatrix.m02 - Cam.nonJitteredProjectionMatrix.m02) * _low.width * 0.5f;
            if (_ring == IntPtr.Zero) _ring = Marshal.AllocHGlobal(FrameSize * 4);
            _slot = (_slot + 1) & 3; // the render thread runs at most a frame or two behind: a slot is not rewritten while queued
            var at = new IntPtr(_ring.ToInt64() + _slot * FrameSize);
            Marshal.StructureToPtr(f, at, false);
            if (SkipEval) { } else if (Late) _lateAt = at; else _cb.IssuePluginEventAndData(Native.VpEventFunc(), Native.EvEvaluate, at);
            Waiting = null; _queued = true;
        }

        // The camera's image effects (OnRenderImage: VaM's GLCamera, RealismStack, FXAA) run AFTER OnPostRender and write to the camera's
        // target; giving the target back in OnPostRender let that chain draw the stretched render-resolution picture over our blit (measured:
        // nothing drawn in OnPostRender reached the screen). So the camera keeps _low through its whole chain, and a separate output
        // camera (depth just above it, below VaM's UI cameras, draws nothing itself) gives the target back in its OnPreRender and shows the
        // result in its OnPostRender.
        private Camera _outCam;
        private void EnsureOutCam()
        {
            if (_outCam == null)
            {
                var go = new GameObject("VamPerfDlssOutput"); DontDestroyOnLoad(go);
                _outCam = go.AddComponent<Camera>();
                _outCam.cullingMask = 0; _outCam.clearFlags = CameraClearFlags.Nothing; _outCam.useOcclusionCulling = false; _outCam.allowHDR = false; _outCam.allowMSAA = false;
                go.AddComponent<OutBlit>().Up = this;
                var sb = new System.Text.StringBuilder("DLSS output camera at depth " + (Cam.depth + 0.001f).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "; cameras:");
                foreach (var c in Camera.allCameras) sb.Append(" ").Append(c.name).Append("@").Append(c.depth.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
                DlssPlugin.Log.LogInfo(sb.ToString());
            }
            _outCam.depth = Cam.depth + 0.001f; _outCam.enabled = true;
        }
        internal sealed class OutBlit : MonoBehaviour
        {
            public Upscale Up;
            // neither a Graphics.Blit to the screen from OnPostRender nor a command buffer at AfterEverything on this empty camera
            // reached the window (black frames + VaM's UI); an image effect on it writes to the camera's real destination
            private void OnPreRender() { if (Up != null) Up.GiveBack(); }
            private void OnRenderImage(RenderTexture src, RenderTexture dst) { if (Up == null || !Up.Show(dst)) Graphics.Blit(src, dst); }
            private void Update() { if (Up == null) Destroy(gameObject); }   // its Upscale went with its camera
        }
        private bool _given = true; private int _frame = -1;
        private void OnDestroy() { Release(); if (_outCam != null) { Destroy(_outCam.gameObject); _outCam = null; } }
        internal void GiveBack()
        {
            if (_lateAt != IntPtr.Zero)   // test late: VaM's camera and its whole image-effect chain are done by now
            {
                if (_lateCb == null) _lateCb = new CommandBuffer { name = "VamPerfDlssLate" };
                _lateCb.Clear(); _lateCb.IssuePluginEventAndData(Native.VpEventFunc(), Native.EvEvaluate, _lateAt); Graphics.ExecuteCommandBuffer(_lateCb);
                _lateAt = IntPtr.Zero;
            }
            if (!_active || _given) return;
            if (JProbe > 0 && Real) { JProbe--; Probe(); }
            Cam.targetTexture = null;
            if (Real) Cam.ResetProjectionMatrix();
            _given = true;
        }

        internal bool Show(RenderTexture dst)
        {
            if (!_active || _frame != Time.frameCount) return false;   // the main camera did not render this frame: never an old picture
            // DLSS wrote _out on the render thread before this blit; until it runs, the plain render-resolution picture
            bool useOut = _queued && !ShowPlain; if (useOut) BlitOut++; else BlitLow++;
            var post = AppDomain.CurrentDomain.GetData(DlssPlugin.PostKey) as object[];
            var mat = post != null && post.Length == 2 ? post[0] as Material : null;
            if (mat != null && post[1] is int) { BlitPost++; if (Time.frameCount % 300 == 0) LastPost = (mat.shader != null ? mat.shader.name + " pass " + post[1] : "?") + ", material " + mat.GetInstanceID() + " _VamPerfCas " + mat.GetVector("_VamPerfCas") + " _VamPerfDither " + mat.GetVector("_VamPerfDither") + " passes " + mat.passCount; } else if (post != null) LastPost = "unusable " + (post.Length == 2 ? (post[0] == null ? "null" : post[0].GetType().Name) + " / " + (post[1] == null ? "null" : post[1].GetType().Name) : post.Length + " items");
            var src = useOut ? (Texture)_out : _low;
            if (mat != null && post[1] is int) Graphics.Blit(src, dst, mat, (int)post[1]);   // RealismStack's after-DLSS pass
            else Graphics.Blit(src, dst);
            return true;
        }

        private static float Halton(int i, int b) { float f = 1f, r = 0f; while (i > 0) { f /= b; r += f * (i % b); i /= b; } return r; }

        private void Release()
        {
            if (_low != null) { _low.Release(); Destroy(_low); _low = null; }
            if (_out != null) { _out.Release(); Destroy(_out); _out = null; }
            _lowPtr = _outPtr = IntPtr.Zero;
        }

        public void Remove()
        {
            if (Cam != null) { if (_active && !_given) { Cam.targetTexture = null; if (Real) Cam.ResetProjectionMatrix(); } if (_cb != null) Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, _cb); }
            if (_outCam != null) { Destroy(_outCam.gameObject); _outCam = null; }
            if (_cb != null) { _cb.Release(); _cb = null; }
            if (Real && Native.VpEventFunc != null) Native.Issue(Native.EvRelease, IntPtr.Zero);
            Release(); Destroy(this);
            // shortcut: the 4-slot ring is kept for the process (a release here could still be read by a queued evaluate)
        }
    }
}
