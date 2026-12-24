using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.PostProcessing; // VaM's own copy of Unity's Post Processing v1: only its FXAA is used (works; its AO and tone mapping fail)

namespace VamPerf.RealismStack
{
    /// <summary>
    /// RealismStack v0.3: screen-space realism in slots, each Off by default.
    /// - AmbientOcclusion: our own depth-only AO (vamperf_realism.bundle), after the opaque objects.
    /// - ToneMapping: our own filmic pass (ACES fit) or grading only: exposure (0 EV keeps mid grey), white balance, contrast,
    ///   saturation.
    /// - AntiAliasing: VaM's own FXAA (Post Processing v1) on top of VaM's MSAA, plus an optional light sharpen after it.
    /// - ContactShadows: short screen-space shadows inside our SkinShader's light passes (skin of Persons with SkinShader on);
    ///   this module only switches the global keyword, its length/strength and the camera depth texture they read.
    /// Desktop: VaM's monitor camera. VR: VaM's eye camera (OpenVR / Oculus rig), single-pass double-wide: every
    /// pass works per eye (that eye's projection, view and depth half; nothing crosses the seam); single-pass instanced is
    /// not supported (logged, nothing attached). VaM's own camera settings come back when a slot or the module is switched off.
    /// </summary>
    [BepInPlugin(Guid, "VamPerf RealismStack", "1.0.0")]
    public class RealismStackPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.realismstack";
        private const string Off = "Off";
        private ConfigEntry<string> _ao, _aa, _tone, _contact, _contactLights, _env, _envSky;
        private ConfigEntry<float> _casStrength, _casContrast, _casRadius, _casEdge, _dither;
        private ConfigEntry<bool> _casDlssOnly;
        private ConfigEntry<float> _aoIntensity, _aoRadius, _exposure, _contrast, _saturation, _temperature, _tint, _sharpen, _contactLen, _contactStrength, _contactMaxDist, _envDiffuse, _envSpecular, _envStrength, _aoLight;
        // environment presets: VaM's own skies by name (29 skies, each at master 0.10); "VaM sky" = the scene's own
        private static readonly string[] EnvPresetNames = { "Off", "VaM sky", "Studio", "Daylight", "Sunset", "Night", "City", "Custom",
            "HDRI Studio", "HDRI Sunset", "HDRI Indoor warm", "HDRI Overcast", "HDRI Night", "HDRI file" };
        // v0.6: HDRI files: the bundled CC0 starters (Poly Haven, credited in hdri\CREDITS.txt next to the DLL) by preset,
        // "HDRI file" = [Environment] Hdri (a starter or your own in Custom\Images\HDRI)
        private HdriSky _hdri;
        private ConfigEntry<string> _envHdri;
        private ConfigEntry<float> _envHdriYaw;
        private System.Collections.Generic.List<string> _hdriList;
        private bool _hdriPending;
        private string _hdriWarned; // the last HDRI value warned about (once per value)
        private mset.Sky _envAppliedSky; // the sky EnvApply made global (a new HDRI sky with the same label must still be applied)
        private static readonly Dictionary<string, string> EnvPresetSky = new Dictionary<string, string>
        {
            { "Studio", "SkyGray" }, { "Daylight", "SkyDaySunMidClear" }, { "Sunset", "SkyDaySunSunsetClear" }, { "Night", "SkyNightMoonHighClear" }, { "City", "SkyCity" },
        };
        private ConfigEntry<int> _aoSamples;
        // (headset: AO ~2 ms of a 16.5 ms frame with 6 Persons): AO only while the frame has headroom,
        // SmartShadows' governor (same thresholds, warm-up, flicker guard; source linked in from VamPerf.SmartShadows)
        private ConfigEntry<bool> _aoAdaptive;
        private ConfigEntry<float> _aoTarget;
        private VamPerf.SmartShadows.FrameGovernor _aoGov;
        private float _aoGovTarget = -1f, _aoTargetTest = -1f;
        private bool _aoShed;                // adaptive AO: skipped for lack of headroom
        private readonly List<KeyValuePair<float, float>> _aoTargetSteps = new List<KeyValuePair<float, float>>();
        private int _aoTargetNext;
        private ConfigEntry<bool> _standDown;
        private ConfigEntry<string> _lut;
        private ConfigEntry<float> _lutAmount;
        private string _otherStack;          // another post-processing plugin in the scene (null = none)
        private float _stacksAt = -10f;
        private Texture2D _lutTex;
        private string _lutLoaded = "";
        private List<string> _lutList;       // scanned when the picker is first drawn
        private string _lutTest;             // Test.LutSteps: the LUT of the current step (null = the config's)
        private readonly List<KeyValuePair<float, string>> _lutSteps = new List<KeyValuePair<float, string>>();
        private ConfigEntry<bool> _aoHalf, _depthView, _contactHalf, _contactView, _mvOn, _mvDebug;
        private readonly List<float> _mvChecks = new List<float>(); private int _mvCheckNext;
        private Vector3 _mvSpin;                // test: x start s, y end s, z degrees per second the desktop view turns
        private bool _mvWant, _mvLogged;       // DLSS asks for motion vectors through AppDomain VamPerf.MotionVectors.Want
        private HarmonyLib.Harmony _harmony;
        private string _contactMode = "TwoPerPerson", _contactLog = "";
        private readonly List<Light> _lightList = new List<Light>();
        private float _lightsAt = -10f, _selectAt = -10f;
        // environment: VaM's global sky and the intensities of the sky we changed, given back when Off / at a load / on exit
        private mset.Sky _envVamGlobal;
        private readonly Dictionary<mset.Sky, float[][]> _envSaved = new Dictionary<mset.Sky, float[][]>(); // sky -> { values before, values we wrote }
        private string _envApplied = "";
        private float _envKeepAt;
        private PostProcessingProfile _profile;
        private PostProcessingBehaviour _ppb;
        private readonly List<Behaviour> _ours = new List<Behaviour>();
        private string _attached = "";
        private Camera _cam;
        private bool _depthSaved;
        private DepthTextureMode _depthBefore;
        private string _testSet; // a Test.Steps token set ("AO+TONE", "off"); null = the config's slots
        private readonly List<KeyValuePair<float, string>> _steps = new List<KeyValuePair<float, string>>();
        private readonly List<float> _shots = new List<float>(), _live = new List<float>(), _mimic = new List<float>(), _hairPair = new List<float>(), _eyeCaps = new List<float>();
        private int _stepNext, _shotNext, _liveNext, _lutNext, _mimicNext, _hairPairNext, _eyeCapNext;
        private float _loadedAt;
        private bool _wasLoading = true, _surveyed, _dirty = true, _aaOn, _contactOn, _dlss;
        private string _outDir, _slots = "";

        private VamPerf.Shared.ModuleStatus _status;

        private void Awake()
        {
            _status = new VamPerf.Shared.ModuleStatus("RealismStack", Info.Metadata.Version.ToString());
            if (!Config.Bind("General", "Enabled", false, "Turn RealismStack on/off (off by default; desktop and VR).").Value)
            {
                Logger.LogInfo("RealismStack disabled in config.");
                _status.Set(VamPerf.Shared.ModuleStatus.Off, "Switched off in its settings.");
                return;
            }
            _ao = Config.Bind("Slots", "AmbientOcclusion", Off, new ConfigDescription("Ambient occlusion: Off or On (our own depth-only AO; darkens creases, contacts and the floor under Persons).", new AcceptableValueList<string>(Off, "On")));
            _tone = Config.Bind("Slots", "ToneMapping", Off, new ConfigDescription("Off, ACES (filmic: highlights roll off instead of clipping) or GradeOnly (exposure / colour only). Changes the look of the whole image, skin presets included.", new AcceptableValueList<string>(Off, "ACES", "GradeOnly")));
            _aa = Config.Bind("Slots", "AntiAliasing", Off, new ConfigDescription("Post anti-aliasing on top of VaM's MSAA: Off or FXAA (VaM's own Post Processing v1 FXAA).", new AcceptableValueList<string>(Off, "FXAA")));
            _contact = Config.Bind("Slots", "ContactShadows", Off, new ConfigDescription("Short contact shadows on our skin (SkinShader on): fine shadow where fingers, lips, hair and limbs nearly touch skin.", new AcceptableValueList<string>(Off, "On")));
            _aoIntensity = Config.Bind("AmbientOcclusion", "Intensity", 1f, new ConfigDescription("Darkening strength.", new AcceptableValueRange<float>(0f, 4f)));
            _aoRadius = Config.Bind("AmbientOcclusion", "RadiusMeters", 0.12f, new ConfigDescription("How far around a point the occlusion looks (0.12 = creases, eye sockets, under the chin; larger = broader, dirtier).", new AcceptableValueRange<float>(0.02f, 1f)));
            _aoSamples = Config.Bind("AmbientOcclusion", "Samples", 12, new ConfigDescription("Samples per pixel (cost).", new AcceptableValueRange<int>(4, 32)));
            _aoHalf = Config.Bind("AmbientOcclusion", "HalfResolution", true, "Compute at half resolution (about a quarter of the cost, softer).");
            _aoLight = Config.Bind("AmbientOcclusion", "LightInfluence", 0.2f, new ConfigDescription("How much AO also darkens brightly lit skin and surfaces: 0 = only dim areas (AO is blocked ambient light), 1 = every pixel (the classic grey, dirty look).", new AcceptableValueRange<float>(0f, 1f)));
            _aoAdaptive = Config.Bind("AmbientOcclusion", "Adaptive", false, "AO only while the frame has time to spare: skipped when the frame cost (VR: the headset's GPU time) stays above 97 % of the frame budget, back when it stays below 85.5 % (as SmartShadows' adaptive budget; 10 s after a load before it decides). Off = AO always on.");
            _aoTarget = Config.Bind("AmbientOcclusion", "AdaptiveTargetMs", 0f, new ConfigDescription("Frame budget for Adaptive in ms; 0 = the headset's refresh (VR) or 11.1 ms (desktop; with vsync or a frame cap: that pace).", new AcceptableValueRange<float>(0f, 50f)));
            foreach (var s in Config.Bind("Test", "AdaptiveTargetSteps", "", "Test only: AdaptiveTargetMs at seconds after a load, e.g. 15:3;45:40 (the config value is not changed).").Value.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var p = s.Split(':');
                if (p.Length == 2 && float.TryParse(p[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float t) && float.TryParse(p[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float ms)) _aoTargetSteps.Add(new KeyValuePair<float, float>(t, ms));
            }
            _exposure = Config.Bind("ToneMapping", "Exposure", 0f, new ConfigDescription("EV; 0 keeps mid grey where it was.", new AcceptableValueRange<float>(-3f, 3f)));
            _contrast = Config.Bind("ToneMapping", "Contrast", 1f, new ConfigDescription("Around mid grey (1 = as is).", new AcceptableValueRange<float>(0.5f, 1.5f)));
            _saturation = Config.Bind("ToneMapping", "Saturation", 1f, new ConfigDescription("1 = as is.", new AcceptableValueRange<float>(0f, 2f)));
            _temperature = Config.Bind("ToneMapping", "Temperature", 0f, new ConfigDescription("White balance: -1 cooler (bluer) .. +1 warmer.", new AcceptableValueRange<float>(-1f, 1f)));
            _tint = Config.Bind("ToneMapping", "Tint", 0f, new ConfigDescription("White balance: -1 greener .. +1 more magenta.", new AcceptableValueRange<float>(-1f, 1f)));
            _standDown = Config.Bind("ToneMapping", "StandDownForOtherPostStacks", true, "While a scene runs another post-processing plugin (PostMagic, Colortone, Post Processing) our tone mapping / grading / LUT is off (two gradings stack up); AO and contact shadows stay. A short note says so.");
            _lut = Config.Bind("ToneMapping", "Lut", "", new ConfigDescription("A colour look-up table (2D strip, e.g. 1024x32 PNG) applied after the tone mapping: your own in Custom\\Images\\LUT, or one of a LUT pack (PostMagic's and others). Empty = none. Pick with the buttons.", null,
                new ConfigurationManagerAttributes { CustomDrawer = DrawLutPicker }));
            _lutAmount = Config.Bind("ToneMapping", "LutContribution", 1f, new ConfigDescription("How much of the LUT's look (0 = none, 1 = full).", new AcceptableValueRange<float>(0f, 1f)));
            _sharpen = Config.Bind("AntiAliasing", "Sharpen", 0f, new ConfigDescription("Light sharpening after FXAA (0 = off). Replaced by the CAS sharpen below while that or Dither is on.", new AcceptableValueRange<float>(0f, 1f)));
            // (after retroluxfilm's ReShade VRToolkit): sweet-spot CAS sharpening + dithering, last in the chain (after DLSS when it is on)
            _casStrength = Config.Bind("Sharpen", "CAS strength", 0f, new ConfigDescription("Contrast-adaptive sharpening (after AMD FidelityFX CAS): crisper texture without halos on edges. 0 = off, 1 = full CAS, up to 2 = more. With DLSS on it runs after the upscale.", new AcceptableValueRange<float>(0f, 2f)));
            _casContrast = Config.Bind("Sharpen", "Contrast adaptation", 0.5f, new ConfigDescription("How strongly CAS also sharpens high-contrast detail (0 = mostly fine detail, 1 = more on strong edges).", new AcceptableValueRange<float>(0f, 1f)));
            _casRadius = Config.Bind("Sharpen", "Sweet spot radius", 1f, new ConfigDescription("Sharpening only around the centre of each lens (VR) or of the screen, fading out towards the edge. Fraction of the eye's height; 1 = the whole picture. VR headsets: about 0.3-0.5 (the blurry lens edge is left alone, a little cheaper).", new AcceptableValueRange<float>(0.1f, 1f)));
            _casEdge = Config.Bind("Sharpen", "Sweet spot edge", 5f, new ConfigDescription("How sharply the sharpening fades at the sweet spot's edge (1 = gradual from the centre, 10 = almost a hard circle).", new AcceptableValueRange<float>(1f, 10f)));
            _casDlssOnly = Config.Bind("Sharpen", "Only with DLSS", false, "CAS only while VamPerf DLSS / DLAA upscales (to bring back the detail the upscale softens); off = also on the plain picture (desktop without DLSS, VR).");
            _dither = Config.Bind("Dither", "Strength", 0f, new ConfigDescription("Fine noise against banding in dark gradients (shadows, dark skies, fog). 0 = off; about 0.4 hides banding without visible grain.", new AcceptableValueRange<float>(0f, 1f)));
            _contactLen = Config.Bind("ContactShadows", "LengthCm", 2f, new ConfigDescription("How far towards the light the contact shadow looks (4 cm let rays passing behind the nose darken a whole cheek; 2 cm keeps it at the contacts).", new AcceptableValueRange<float>(0.5f, 15f)));
            _contactStrength = Config.Bind("ContactShadows", "Strength", 0.8f, new ConfigDescription("0 = none, 1 = full darkness where something touches.", new AcceptableValueRange<float>(0f, 1f)));
            _contactLights = Config.Bind("ContactShadows", "Lights", "TwoPerPerson", new ConfigDescription("Which lights get contact shadows (cost): KeyLight = each Person's most important light (strongest at the body, distance included), TwoPerPerson = its two most important, All = every light.", new AcceptableValueList<string>("KeyLight", "TwoPerPerson", "All")));
            _contactMaxDist = Config.Bind("ContactShadows", "MaxDistanceMeters", 5f, new ConfigDescription("No contact shadows beyond this distance from the eye (faded out over the last 20 %); beyond 1.5 m the ray also takes fewer steps.", new AcceptableValueRange<float>(1f, 20f)));
            _contactHalf = Config.Bind("ContactShadows", "HalfResolution", false, "Compute contact shadows once per frame at half resolution for the selected lights (up to 4) and let the skin read the result, instead of marching in every skin light pass (cheaper with many skin pixels, e.g. VR; slightly softer edges).");
            _env = Config.Bind("Slots", "Environment", Off, new ConfigDescription("Environment light from one of VaM's own skies (image-based light: soft fill + reflections on everything that uses it, our skin included): Off, a preset (VaM sky = the scene's own sky, stronger; Studio, Daylight, Sunset, Night, City: VaM's skies of those names) or Custom (Environment.Sky). Strength / Diffuse / Specular apply to all. Nothing is saved with a scene; VaM's own sky and values come back when Off.", new AcceptableValueList<string>(EnvPresetNames)));
            _envStrength = Config.Bind("Environment", "Strength", 0.3f, new ConfigDescription("Overall strength of the sky light (VaM's own skies sit at 0.1; 1 floods the scene and flattens its lights).", new AcceptableValueRange<float>(0f, 2f)));
            _envSky = Config.Bind("Environment", "Sky", "", "Custom: the name of one of VaM's skies (the log lists them at start: 'RealismStack survey ... skies').");
            _envHdri = Config.Bind("Environment", "Hdri", "", new ConfigDescription("HDRI file (Environment = HDRI file): a bundled starter or your own .hdr in Custom\\Images\\HDRI (Radiance RGBE, equirectangular). Pick with the buttons.", null,
                new ConfigurationManagerAttributes { CustomDrawer = DrawHdriPicker }));
            _envHdriYaw = Config.Bind("Environment", "HdriRotation", 0f, new ConfigDescription("Turns the HDRI around the vertical axis (degrees): where its sun or window light comes from.", new AcceptableValueRange<float>(-180f, 180f)));
            _envDiffuse = Config.Bind("Environment", "Diffuse", 1f, new ConfigDescription("Soft fill light from the sky (x Strength).", new AcceptableValueRange<float>(0f, 4f)));
            _envSpecular = Config.Bind("Environment", "Specular", 1f, new ConfigDescription("Reflections of the sky (x Strength).", new AcceptableValueRange<float>(0f, 4f)));
            _mvOn = Config.Bind("MotionVectors", "Enabled", false, "Per-pixel motion vectors of everything VaM draws (skin and soft body, clothing / hair items, objects, camera motion) for DLSS / DLAA; on by itself whenever VamPerf DLSS asks for them. Costs one extra draw of each Person.");
            _mvDebug = Config.Bind("MotionVectors", "DebugView", false, "Show the motion vectors over the picture (colour = direction, brightness = speed).");
            _depthView = Config.Bind("Debug", "DepthView", false, "Show the camera depth texture instead of the image (what AO and contact shadows see).");
            _contactView = Config.Bind("Debug", "ContactMaskView", false, "With ContactShadows.HalfResolution: show the contact mask instead of the image (red, green, blue = the first three selected lights).");
            foreach (var s in Config.Bind("Test", "Steps", "", "Test only: token sets at seconds after a load, e.g. 15:AO;25:TONE;35:AO+FXAA+SHARP+TONE;45:off;55:cfg (AO, TONE = ACES, GRADE, FXAA, SHARP, CONTACT (+ CHALF half resolution, CKEY key light only, CALL every light, CVIEW mask view), DEPTH, SKY<n> = VaM's n-th sky at Environment.Strength / Diffuse / Specular; cfg = back to the config).").Value.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int c = s.IndexOf(':');
                if (c > 0 && float.TryParse(s.Substring(0, c).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float t)) _steps.Add(new KeyValuePair<float, string>(t, s.Substring(c + 1).Trim()));
            }
            foreach (var s in Config.Bind("Test", "ShotPairs", "", "Test only: seconds after a load at which each Person's face and body are shot by two cameras at the same pose, with the effects as set and without (rs_*_on.png / _off.png in BepInEx\\VamPerf), and the effects' cost is timed (log).").Value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                if (float.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float t)) _shots.Add(t);
            foreach (var s in Config.Bind("Test", "LiveShotPairs", "", "Test only: seconds after a load at which VaM's own screen is captured with the effects as set and, one frame later, with all off (rs_live_*_on/_off.png; use with the profiler's LockNavigation).").Value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                if (float.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float t)) _live.Add(t);
            foreach (var s in Config.Bind("Test", "PostMimic", "", "Test only: VamPerf DLSS' final blit without DLSS (camera into a window-size target, blitted to the screen through the after-DLSS pass); at these seconds after a load the screen is captured through the pass, plain, and with dither 64 (rs_mimic_*_post/_plain/_loud.png).").Value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                if (float.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float t)) _mimic.Add(t);
            foreach (var s in Config.Bind("Test", "MotionHairPair", "", "Test only: at these seconds after a load the screen (use with the motion-vector debug view) is captured with the hair motion pass and, the next frame, without it (rs_hair_*_with/_without.png).").Value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                if (float.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float t)) _hairPair.Add(t);
            foreach (var s in Config.Bind("Test", "EyeCaptures", "", "Test only: at these seconds after a load the attached camera's finished picture is saved (VR: both eyes, half size; rs_eye_*.png), after every effect of the chain.").Value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                if (float.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float t)) _eyeCaps.Add(t);
            MV.HairMark = Config.Bind("Test", "MotionHairMark", false, "Test only: the hair motion pass writes one flat vector, so its pixels show as one colour in the debug view (leak check).").Value;
            // "20:<LUT path>;30:" (the first ':' ends the seconds; a path may hold ':/'); empty path = no LUT; transient, nothing saved
            foreach (var s in Config.Bind("Test", "LutSteps", "", "Test only: LUTs at seconds after a load, e.g. 20:pkg.1:/Custom/x/LUT32/a.png;30: (empty = none); the config value is not changed.").Value.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int c = s.IndexOf(':');
                if (c > 0 && float.TryParse(s.Substring(0, c).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float t)) _lutSteps.Add(new KeyValuePair<float, string>(t, s.Substring(c + 1).Trim()));
            }
            foreach (var s in Config.Bind("Test", "MotionCheck", "", "Test only: seconds after a load at which the motion vectors are checked (last frame moved by them against this frame; log + mvcheck_*.png). Desktop.").Value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                if (float.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float t)) _mvChecks.Add(t);
            var spin = Config.Bind("Test", "MotionSpin", "", "Test only: 'start:end:degreesPerSecond' (seconds after a load): the desktop view turns steadily on the spot.").Value.Split(':');
            if (spin.Length == 3 && float.TryParse(spin[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float s0) && float.TryParse(spin[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float s1) &&
                float.TryParse(spin[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float s2)) _mvSpin = new Vector3(s0, s1, s2);
            _outDir = Path.Combine(Paths.BepInExRootPath, "VamPerf");
            RealismMotionCheck.OutDir = _outDir; RealismMotionCheck.Log = m => Logger.LogInfo("RealismStack " + m);
            LoadBundle();
            if (RS.Grade != null) AppDomain.CurrentDomain.SetData("VamPerf.Realism.Sharpen", new Action<RenderTexture, RenderTexture, Camera, float>(RealismSharpenPass.Sharpen));
            if (MV.Mat != null)
            {
                _harmony = new HarmonyLib.Harmony(Guid + ".motion");
                string why = MV.Install(_harmony);
                if (why != null) { Logger.LogWarning("RealismStack: motion vectors off: " + why); MV.Mat = null; _status.Part("MotionVectors", VamPerf.Shared.ModuleStatus.Failed, "Not available: " + why); }
            }
            Config.SettingChanged += (o, e) => _dirty = true;
            Logger.LogInfo("RealismStack on: AO " + _ao.Value + ", tone mapping " + _tone.Value + ", AA " + _aa.Value + ", contact shadows " + _contact.Value);
            _status.Set(VamPerf.Shared.ModuleStatus.Running);
        }

        private void LoadBundle()
        {
            string path = Path.Combine(Path.GetDirectoryName(Info.Location), "vamperf_realism.bundle");
            var bundle = File.Exists(path) ? AssetBundle.LoadFromFile(path) : null;
            if (bundle == null) { Logger.LogWarning("RealismStack: " + path + " missing: only VaM's FXAA is available"); _status.Note("Its shader bundle is missing: only VaM's FXAA works."); return; }
            foreach (var s in bundle.LoadAllAssets<Shader>())
            {
                if (!s.isSupported) { Logger.LogWarning("RealismStack: shader " + s.name + " not supported"); continue; }
                var m = new Material(s) { hideFlags = HideFlags.DontSave | HideFlags.DontUnloadUnusedAsset };
                if (s.name == "Hidden/VamPerf/Realism/Grade") RS.Grade = m; else if (s.name == "Hidden/VamPerf/Realism/AO") RS.AO = m;
                else if (s.name == "Hidden/VamPerf/Realism/Contact") RS.Contact = m; else if (s.name == "Hidden/VamPerf/Realism/Motion") MV.Mat = m; else Destroy(m);
            }
            foreach (var c in bundle.LoadAllAssets<ComputeShader>()) if (c.name == "VamPerfMotionCopy") { MV.Copy = c; MV.Kernel = c.FindKernel("Copy"); try { MV.KernelHair = c.FindKernel("CopyHair"); } catch (ArgumentException) { MV.KernelHair = -1; } }
            if (MV.Copy == null) MV.Mat = null; // no motion vectors without the copy kernel
            Logger.LogInfo("RealismStack: passes " + (RS.Grade != null ? "grade " : "") + (RS.AO != null ? "ao " : "") + (RS.Contact != null ? "contact " : "") + (MV.Mat != null ? "motion " : "") + "loaded");
        }

        private void Update()
        {
            if (_ao == null) return;
            var sc = SuperController.singleton;
            if (sc == null || sc.isLoading)
            {
                if (!_wasLoading && MV.Items.Count > 0) MV.Reset(); // a new scene: nothing drawn before it is a "before"
                if (_envApplied.Length > 0) EnvRestore(); // VaM loads its own sky with the scene; ours comes back after the load
                _wasLoading = true; return;
            }
            RealismSharpenPass.PublishForDlss(sc.MonitorCenterCamera); // CAS + dither in VamPerf DLSS' final blit while it upscales (desktop)
            float now = Time.realtimeSinceStartup;
            if (_mvCheckNext < _mvChecks.Count && now - _loadedAt >= _mvChecks[_mvCheckNext] && !_wasLoading) { _mvCheckNext++; RealismMotionCheck.Pending++; }
            if (_mvSpin.z != 0f && !_wasLoading && now - _loadedAt >= _mvSpin.x && now - _loadedAt < _mvSpin.y && sc.navigationRig != null && sc.MonitorCenterCamera != null)
                sc.navigationRig.RotateAround(sc.MonitorCenterCamera.transform.position, Vector3.up, _mvSpin.z * Time.unscaledDeltaTime);
            if (_wasLoading) { _wasLoading = false; _loadedAt = now; _mvCheckNext = 0; _stepNext = 0; _shotNext = 0; _liveNext = 0; _mimicNext = 0; _hairPairNext = 0; _eyeCapNext = 0; _lutNext = 0; _lutTest = null; _dirty = true; _stacksAt = -10f; _sharedPms = null; _cuas.Clear(); _aoTargetNext = 0; _aoTargetTest = -1f; _aoGov = null; _aoShed = false; } // stacks checked at once; adaptive AO starts over (with AO) after a load
            while (_stepNext < _steps.Count && now - _loadedAt >= _steps[_stepNext].Key)
            {
                string set = _steps[_stepNext++].Value;
                if (set.StartsWith("YAW:", StringComparison.OrdinalIgnoreCase) && float.TryParse(set.Substring(4), NumberStyles.Float, CultureInfo.InvariantCulture, out float yaw))
                {
                    _envHdriYaw.Value = yaw; // test: HdriRotation set like the settings window (SettingChanged); the token set stays
                    Logger.LogInfo("RealismStack test step " + DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + ": HdriRotation " + yaw.ToString("0.#", CultureInfo.InvariantCulture));
                    continue;
                }
                _testSet = set.Equals("cfg", StringComparison.OrdinalIgnoreCase) ? null : set.ToUpperInvariant();
                Logger.LogInfo("RealismStack test step " + DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + ": " + set);
                _dirty = true;
            }
            var cam = UnityEngine.XR.XRSettings.enabled ? VrCamera(sc) : sc.MonitorCenterCamera;
            if (cam != _cam) { Detach(); _cam = cam; _surveyed = false; _dirty = true; }
            bool dlss = RealismSharpenPass.DlssActive(); if (dlss != _dlss) { _dlss = dlss; _dirty = true; } // DLSS anti-aliases: FXAA / the sharpen at render size before it only blur or fight it
            bool want = AppDomain.CurrentDomain.GetData("VamPerf.MotionVectors.Want") is bool b && b;
            if (want != _mvWant) { _mvWant = want; _dirty = true; }
            // VaM's World UI has a sky of its own: ours waits until it closes, then goes over VaM's again at once
            var skyCtl = SkyshopLightController.singleton; bool menuSky = skyCtl != null && skyCtl.overlaySkyActive;
            if (menuSky) _envKeepAt = 0f; else if (now - _envKeepAt >= 2f) { _envKeepAt = now; EnvKeep(skyCtl); }
            if (menuSky) _hdriPending |= _dirty; else if (_dirty || _hdriPending) EnvFromConfig(); // the environment light is global (no camera needed: VR too); an HDRI sky is polled until its worker is done
            if (_cam == null) { _dirty = false; return; }
            if (!_surveyed) { Survey(_cam); _surveyed = true; }
            if (_dirty) { _dirty = false; Apply(); }
            AdaptiveAo(now);
            if (_contactOn && now - _selectAt >= 0.25f) { _selectAt = now; SelectContactLights(); }
            if (now - _stacksAt >= 2f)
            {
                _stacksAt = now; CheckOtherStacks();
                if (MV.Error != null && !_mvLogged) { _mvLogged = true; _dirty = true; Logger.LogError("RealismStack: motion vectors stopped for the session: " + MV.Error); _status.Part("MotionVectors", VamPerf.Shared.ModuleStatus.Failed, "Stopped for this session: " + MV.Error); _status.Note("Motion vectors stopped for this session after an error."); }
            }
            if (_shotNext < _shots.Count && now - _loadedAt >= _shots[_shotNext]) StartCoroutine(ShotsAtEndOfFrame(_shots[_shotNext++]));
            if (_liveNext < _live.Count && now - _loadedAt >= _live[_liveNext]) StartCoroutine(LivePair(_live[_liveNext++]));
            if (_mimic.Count > 0 && sc.MonitorCenterCamera != null && sc.MonitorCenterCamera.GetComponent<RealismPostMimic>() == null) { AppDomain.CurrentDomain.SetData("VamPerf.Dlss.Active", true); sc.MonitorCenterCamera.gameObject.AddComponent<RealismPostMimic>(); Logger.LogInfo("RealismStack test: DLSS final-blit mimic on " + sc.MonitorCenterCamera.name); }
            if (_mimicNext < _mimic.Count && now - _loadedAt >= _mimic[_mimicNext]) StartCoroutine(MimicShots(_mimic[_mimicNext++]));
            if (_hairPairNext < _hairPair.Count && now - _loadedAt >= _hairPair[_hairPairNext]) StartCoroutine(HairPair(_hairPair[_hairPairNext++]));
            if (_eyeCapNext < _eyeCaps.Count && now - _loadedAt >= _eyeCaps[_eyeCapNext] && _cam != null) { RealismEyeCapture.Log = m => Logger.LogInfo("RealismStack " + m); _cam.gameObject.AddComponent<RealismEyeCapture>().File = Path.Combine(_outDir, "rs_eye_" + DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture) + "_" + _eyeCaps[_eyeCapNext++].ToString("0.0", CultureInfo.InvariantCulture) + ".png"); }
            if (_lutNext < _lutSteps.Count && now - _loadedAt >= _lutSteps[_lutNext].Key)
            {
                _lutTest = _lutSteps[_lutNext++].Value;
                Logger.LogInfo("RealismStack test step " + DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + ": LUT " + (_lutTest.Length > 0 ? _lutTest : "none"));
                _dirty = true;
            }
        }

        // VR: VaM's eye camera (OpenVR rig, else Oculus rig, else any camera drawing to the headset)
        // Only a camera that draws BOTH eyes in one render (single-pass double-wide); a per-eye rig (two cameras, Left / Right)
        // would get the passes on one eye only, instanced stereo and a reduced render viewport (Oculus adaptive resolution
        // draws into a sub-rect of each eye) are not handled: logged once, nothing attached.
        private string _vrRefused = "";
        private Camera[] _camBuf = new Camera[8];
        private Camera VrCamera(SuperController sc)
        {
            // every frame: no array per call; Camera.GetAllCameras fills a kept buffer
            Camera pick = sc.ViveCenterCamera != null && sc.ViveCenterCamera.isActiveAndEnabled && sc.ViveCenterCamera.stereoEnabled ? sc.ViveCenterCamera
                : sc.OVRCenterCamera != null && sc.OVRCenterCamera.isActiveAndEnabled && sc.OVRCenterCamera.stereoEnabled ? sc.OVRCenterCamera : null;
            if (pick == null)
            {
                if (_camBuf.Length < Camera.allCamerasCount) _camBuf = new Camera[Camera.allCamerasCount + 4];
                int n = Camera.GetAllCameras(_camBuf);
                for (int i = 0; i < n && pick == null; i++) { var c = _camBuf[i]; if (c.enabled && c.stereoEnabled && c.targetTexture == null && c.stereoTargetEye == StereoTargetEyeMask.Both) pick = c; }
                Array.Clear(_camBuf, 0, n);
            }
            if (pick == null) return null;
            string why = Eyes.Instanced(pick) ? "single-pass INSTANCED (texture array)" : pick.stereoTargetEye != StereoTargetEyeMask.Both ? "a per-eye camera rig (" + pick.name + " draws " + pick.stereoTargetEye + " only)" :
                !Eyes.DoubleWide(pick) ? "multi-pass stereo" : UnityEngine.XR.XRSettings.renderViewportScale < 0.999f ? "render viewport scale " + UnityEngine.XR.XRSettings.renderViewportScale.ToString("0.00", CultureInfo.InvariantCulture) : "";
            if (why.Length == 0) { _vrRefused = ""; return pick; }
            if (why != _vrRefused) { _vrRefused = why; Logger.LogWarning("RealismStack: VR renders " + why + ": not supported, nothing attached"); }
            return null;
        }

        private static string StereoText(Camera c)
        {
            if (Eyes.DoubleWide(c)) return "VR single-pass double-wide, eye " + UnityEngine.XR.XRSettings.eyeTextureWidth + "x" + UnityEngine.XR.XRSettings.eyeTextureHeight;
            return c.stereoEnabled ? "VR multi-pass" : "mono";
        }

        // adaptive AO: frames sampled with AO as it is now; a step down skips AO, a step up brings it back (re-attached by Apply)
        private void AdaptiveAo(float now)
        {
            while (_aoTargetNext < _aoTargetSteps.Count && now - _loadedAt >= _aoTargetSteps[_aoTargetNext].Key)
            {
                _aoTargetTest = _aoTargetSteps[_aoTargetNext++].Value;
                Logger.LogInfo("RealismStack test step " + DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + ": adaptive AO target " + _aoTargetTest.ToString("0.#", CultureInfo.InvariantCulture) + " ms");
            }
            bool wanted = _aoAdaptive.Value && Has("AO", _ao.Value == "On") && RS.AO != null;
            if (!wanted) { _aoGov = null; if (_aoShed) { _aoShed = false; _dirty = true; } return; }
            float target = _aoTargetTest >= 0f ? _aoTargetTest : _aoTarget.Value;
            if (_aoGov == null || target != _aoGovTarget)
            {
                _aoGov = new VamPerf.SmartShadows.FrameGovernor(target, false, Logger); _aoGovTarget = target;
                _aoGov.Reset(now + (_aoShed ? 1f : 10f)); // switched on / a load / a new target: 10 s before the first decision
            }
            if (now < _aoGov.WarmUntil) return;
            _aoGov.Sample();
            if (now < _aoGov.NextDecision) return;
            int step = _aoGov.Decide(now);
            if (step < 0 && !_aoShed) { _aoShed = true; _aoGov.Changed(now, false); _dirty = true; Logger.LogInfo("RealismStack adaptive AO: off (frame cost " + _aoGov.LastP95.ToString("F2", CultureInfo.InvariantCulture) + " ms p95, median " + _aoGov.LastMedian.ToString("F2", CultureInfo.InvariantCulture) + ")"); }
            else if (step > 0 && _aoShed) { _aoShed = false; _aoGov.Changed(now, true); _dirty = true; Logger.LogInfo("RealismStack adaptive AO: on again (headroom: " + _aoGov.LastP95.ToString("F2", CultureInfo.InvariantCulture) + " ms p95)"); }
        }

        private bool Has(string token, bool cfg) { return _testSet == null ? cfg : Array.IndexOf(_testSet.Split('+'), token) >= 0; }

        private void Apply()
        {
            RS.AoOn = Has("AO", _ao.Value == "On") && RS.AO != null && !_aoShed;
            bool aces = Has("TONE", _tone.Value == "ACES"), grade = Has("GRADE", _tone.Value == "GradeOnly");
            bool standDown = _otherStack != null && _standDown.Value; // another post stack grades the picture: ours stays out
            RS.ToneOn = (aces || grade) && RS.Grade != null && !standDown; RS.Aces = aces;
            RS.Lut = RS.ToneOn ? LoadLut(_lutTest ?? _lut.Value) : null; RS.LutParams = RS.Lut != null ? new Vector4(1f / RS.Lut.width, 1f / RS.Lut.height, RS.Lut.height - 1, _lutAmount.Value) : Vector4.zero;
            RS.DepthView = Has("DEPTH", _depthView.Value) && RS.AO != null;
            _aaOn = Has("FXAA", _aa.Value == "FXAA");
            RS.Sharpen = _testSet == null ? _sharpen.Value : (Has("SHARP", false) ? 0.5f : 0f);
            RS.Cas = new Vector4(_testSet == null ? (_casDlssOnly.Value && !_dlss ? 0f : _casStrength.Value) : (Has("CAS", false) ? Mathf.Max(1f, _casStrength.Value) : 0f), _casContrast.Value, _casRadius.Value, _casEdge.Value);
            RS.Dither = _testSet == null ? _dither.Value : (Has("DITHER", false) ? Mathf.Max(0.4f, _dither.Value) : 0f);
            _contactOn = Has("CONTACT", _contact.Value == "On");
            RS.ContactHalf = _contactOn && Has("CHALF", _contactHalf.Value) && RS.Contact != null;
            RS.ContactView = RS.ContactHalf && Has("CVIEW", _contactView.Value);
            _contactMode = _testSet == null ? _contactLights.Value : Has("CKEY", false) ? "KeyLight" : Has("CALL", false) ? "All" : "TwoPerPerson";
            RS.ContactAll = _contactMode == "All";
            RS.ContactParams = new Vector4(_contactLen.Value * 0.01f, _contactStrength.Value, 12f, _contactMaxDist.Value);
            _selectAt = -10f; _contactLog = "";
            RS.HalfRes = _aoHalf.Value;
            RS.AoParams = new Vector4(_aoIntensity.Value, _aoRadius.Value, _aoSamples.Value, _aoLight.Value);
            float t = _temperature.Value * 0.2f, g = _tint.Value * 0.2f;
            RS.White = new Vector4(1f + t, 1f - g, 1f - t, 1f);
            RS.GradeParams = new Vector4((RS.Aces ? 1.46f : 1f) * Mathf.Pow(2f, _exposure.Value), _contrast.Value, _saturation.Value, 0f);
            if (!_depthSaved) { _depthBefore = _cam.depthTextureMode; _depthSaved = true; }
            MV.On = MV.Mat != null && MV.Error == null && (Has("MV", _mvOn.Value) || _mvWant);
            MV.Debug = MV.On && Has("MVDEBUG", _mvDebug.Value);
            if (!MV.On) MV.Prune(true); // slot off: last frame's buffers + material copies go
            _cam.depthTextureMode = (RS.AoOn || _contactOn || RS.DepthView) ? _depthBefore | DepthTextureMode.Depth : _depthBefore;
            if (MV.On) _cam.depthTextureMode |= DepthTextureMode.Depth | DepthTextureMode.MotionVectors;
            if (_contactOn) Shader.EnableKeyword("VAMPERF_CONTACT"); else Shader.DisableKeyword("VAMPERF_CONTACT");
            Attach(_cam, RS.AoOn, RS.ToneOn || RS.DepthView || RS.ContactView, _aaOn && !_dlss, (RS.Sharpen > 0f || RS.FinishOn) && !_dlss, _contactOn, MV.On, MV.Debug, _ours, ref _ppb, ref _attached);
            _slots = "AO " + (RS.AoOn ? "on" + (_aoAdaptive.Value ? " (adaptive)" : "") : _aoShed ? "skipped (adaptive: no headroom)" : Off) + ", tone mapping " + (RS.ToneOn ? (RS.Aces ? "ACES" : "grade only") + (RS.Lut != null ? " + LUT " + LutCatalog.DisplayName(_lutLoaded) : "") : standDown ? "off (" + _otherStack + " in the scene)" : Off) + ", AA " + (_aaOn ? (_dlss ? "FXAA (off while DLSS upscales)" : "FXAA") : Off) +
                (RS.Sharpen > 0f && !RS.FinishOn ? " + sharpen " + RS.Sharpen.ToString("0.00", CultureInfo.InvariantCulture) : "") + (RS.Cas.x > 0f ? ", CAS " + RS.Cas.x.ToString("0.00", CultureInfo.InvariantCulture) + (RS.Cas.z < 1f ? " sweet spot " + RS.Cas.z.ToString("0.00", CultureInfo.InvariantCulture) : "") : "") + (RS.Dither > 0f ? ", dither " + RS.Dither.ToString("0.00", CultureInfo.InvariantCulture) : "") + ", contact shadows " +
                (_contactOn ? "on (" + _contactMode + (RS.ContactHalf ? ", half resolution" : "") + ")" : Off) + (RS.DepthView ? ", DEPTH VIEW" : "") + (RS.ContactView ? ", CONTACT MASK VIEW" : "") +
                (_envApplied.Length > 0 ? ", environment " + _envApplied : "") + (MV.On ? ", motion vectors" + (_mvWant ? " (for DLSS)" : "") + (MV.Debug ? " + DEBUG VIEW" : "") : "");
            Logger.LogInfo("RealismStack: " + _slots + " on " + _cam.name + " (" + StereoText(_cam) + ", depth mode " + _cam.depthTextureMode + ")");
        }

        // the passes in their order on a camera: AO (opaque), grade, VaM's FXAA, sharpen; re-added only when the set changes
        private void Attach(Camera cam, bool ao, bool grade, bool fxaa, bool sharp, bool contact, bool motion, bool motionDebug, List<Behaviour> ours, ref PostProcessingBehaviour ppb, ref string key)
        {
            string k = (ao ? "A" : "") + (grade ? "G" : "") + (fxaa ? "F" : "") + (sharp ? "S" : "") + (contact ? "C" : "") + (motion ? "M" : "") + (motionDebug ? "D" : "");
            if (k == key) return;
            Behaviour keep = null; // the motion pass stays when only another slot changes: DLSS would get a frame without vectors and show its raw low-resolution input
            foreach (var b in ours) if (motion && b is RealismMotionPass) keep = b; else if (b != null) DestroyImmediate(b);
            ours.Clear();
            if (ppb != null) { DestroyImmediate(ppb); ppb = null; }
            if (fxaa && cam.GetComponent<PostProcessingBehaviour>() != null) { Logger.LogWarning("RealismStack: the camera already has a PostProcessingBehaviour (not ours): no FXAA"); fxaa = false; }
            if (ao) ours.Add(cam.gameObject.AddComponent<RealismOpaquePass>());
            if (grade) ours.Add(cam.gameObject.AddComponent<RealismGradePass>());
            if (fxaa)
            {
                if (_profile == null)
                {
                    _profile = ScriptableObject.CreateInstance<PostProcessingProfile>();
                    var x = AntialiasingModel.Settings.defaultSettings; x.method = AntialiasingModel.Method.Fxaa;
                    _profile.antialiasing.settings = x; _profile.antialiasing.enabled = true;
                }
                ppb = cam.gameObject.AddComponent<PostProcessingBehaviour>(); ppb.profile = _profile;
            }
            if (sharp) ours.Add(cam.gameObject.AddComponent<RealismSharpenPass>());
            if (contact) ours.Add(cam.gameObject.AddComponent<RealismContactPass>());
            if (motion) ours.Add(keep != null ? keep : cam.gameObject.AddComponent<RealismMotionPass>());
            if (motion && _mvChecks.Count > 0) ours.Add(cam.gameObject.AddComponent<RealismMotionCheck>());
            if (motionDebug) ours.Add(cam.gameObject.AddComponent<RealismMotionDebug>()); // last: draws over the finished picture
            key = k;
        }

        private void Detach()
        {
            foreach (var b in _ours) if (b != null) Destroy(b);
            _ours.Clear();
            if (_ppb != null) Destroy(_ppb);
            _ppb = null; _attached = "";
            if (_depthSaved && _cam != null) _cam.depthTextureMode = _depthBefore;
            _depthSaved = false;
            Shader.DisableKeyword("VAMPERF_CONTACT");
            MV.On = false; MV.Prune(true);
        }

        private void OnDestroy() { AppDomain.CurrentDomain.SetData("VamPerf.Dlss.Post", null); Detach(); EnvRestore(); if (_hdri != null) _hdri.Dispose(); if (_profile != null) Destroy(_profile); if (_lutTex != null) Destroy(_lutTex); }

        // ---- v0.5 (user): another post-processing plugin in the scene -> our tone mapping / grading / LUT stand down ----
        private List<MVRPluginManager> _sharedPms;                                   // scene + session managers, looked up again after a load
        private readonly Dictionary<Atom, CustomUnityAssetLoader> _cuas = new Dictionary<Atom, CustomUnityAssetLoader>();
        private static int _walked, _walkedOn; private string _walkKey = "";
        private static string StackIn(IEnumerable<MVRScript> scripts)
        {
            foreach (var s in scripts) { _walked++; if (s == null || !s.isActiveAndEnabled) continue; _walkedOn++; var m = PostStacks.Match(s.GetType().FullName) ?? PostStacks.Match(s.storeId); if (m != null) return m; }
            return null;
        }

        private void CheckOtherStacks()
        {
            // nothing to stand down: no search over every object
            if (!_standDown.Value || (_tone.Value == Off && _testSet == null)) { if (_otherStack != null) { _otherStack = null; _dirty = true; } return; }
            string found = null;
            try
            {
                // VaM's plugin managers, not a search over every object (a FindObjectsOfType every 2 s = a hitch)
                var sc = SuperController.singleton;
                if (sc == null) return;
                if (_sharedPms == null) _sharedPms = VamPerf.Shared.AtomScripts.SceneAndSession();
                _walked = _walkedOn = 0;
                foreach (var a in sc.GetAtoms())
                {
                    if (a == null) continue;
                    found = StackIn(VamPerf.Shared.AtomScripts.Of(a));
                    // a stack that comes as an asset (Colortone: no script in its package) is loaded by a CustomUnityAsset atom
                    if (found == null && a.type == "CustomUnityAsset")
                    {
                        CustomUnityAssetLoader cua;
                        if (!_cuas.TryGetValue(a, out cua)) _cuas[a] = cua = a.GetComponentInChildren<CustomUnityAssetLoader>(true);
                        var url = cua != null && cua.isActiveAndEnabled ? cua.GetUrlJSONParam("assetUrl") : null;
                        found = url != null ? PostStacks.Match(url.val) : null;
                    }
                    if (found != null) break;
                }
                if (found == null) foreach (var pm in _sharedPms) if (pm != null && (found = StackIn(VamPerf.Shared.AtomScripts.Of(pm))) != null) break;
            }
            catch (Exception e) { Logger.LogWarning("RealismStack: post-stack check failed: " + e.Message); return; }
            string wk = _walked + "/" + _walkedOn + "/" + _sharedPms.Count;
            if (wk != _walkKey) { _walkKey = wk; Logger.LogInfo("RealismStack: post-stack check walks " + _walked + " plugin script(s), " + _walkedOn + " running, + " + _sharedPms.Count + " scene / session manager(s)"); }
            if (found == _otherStack) return;
            _otherStack = found;
            _dirty = true;
            if (!_standDown.Value || _tone.Value == Off) return;
            string note = found != null ? "VamPerf: our tone mapping is off while " + found + " grades this scene (AO and contact shadows stay)" : "VamPerf: our tone mapping is back (no other post-processing plugin in the scene)";
            Logger.LogInfo("RealismStack: " + note.Substring(9));
            _status.Part("ToneMapping", found != null ? VamPerf.Shared.ModuleStatus.StoodDown : VamPerf.Shared.ModuleStatus.Running, found != null ? found + " grades this scene; AO and contact shadows stay." : "");
            if (!UnityEngine.XR.XRSettings.enabled) NoteBox.Show(note, 5f);
        }

        // ---- v0.5 (user): LUTs (2D strips) from Custom/Images/LUT and the community packs ----
        private Texture2D LoadLut(string path)
        {
            path = (path ?? "").Trim();
            if (path.Length == 0) return null;
            if (path == _lutLoaded) return _lutTex;
            if (_lutTex != null) { Destroy(_lutTex); _lutTex = null; }
            _lutLoaded = path;
            try
            {
                byte[] png = MVR.FileManagement.FileManager.ReadAllBytes(path);
                // linear: the strip's values are read as stored (they are gamma-encoded colours; the shader handles that)
                var t = new Texture2D(2, 2, TextureFormat.RGB24, false, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear, hideFlags = HideFlags.DontSave | HideFlags.DontUnloadUnusedAsset, name = "VamPerfLut" };
                if (png == null || !t.LoadImage(png) || LutCatalog.StripSize(t.width, t.height) == 0)
                {
                    Logger.LogWarning("RealismStack: '" + path + "' is not a LUT strip (" + t.width + "x" + t.height + "; size x size*size expected, e.g. 1024x32): no LUT");
                    Destroy(t); return null;
                }
                t.wrapMode = TextureWrapMode.Clamp; t.filterMode = FilterMode.Bilinear;
                _lutTex = t;
                Logger.LogInfo("RealismStack: LUT " + LutCatalog.DisplayName(path) + " (" + t.width + "x" + t.height + ")");
                return t;
            }
            catch (Exception e) { Logger.LogWarning("RealismStack: LUT '" + path + "' not loaded: " + e.Message); return null; }
        }

        private List<string> ScanLuts()
        {
            var l = new List<string>();
            try
            {
                string own = Path.Combine(Directory.GetCurrentDirectory(), LutCatalog.OwnFolder.Replace('/', Path.DirectorySeparatorChar));
                if (Directory.Exists(own))
                    foreach (var f in Directory.GetFiles(own, "*.png", SearchOption.AllDirectories))
                        l.Add(LutCatalog.OwnFolder + "/" + f.Substring(own.Length).TrimStart('\\', '/').Replace('\\', '/'));
                foreach (var vp in MVR.FileManagement.FileManager.GetPackages())
                {
                    if (vp == null || !vp.Enabled || vp.FileEntries == null) continue;
                    foreach (var fe in vp.FileEntries) if (fe != null && LutCatalog.IsLutPath(fe.InternalSlashPath)) l.Add(fe.Uid);
                }
            }
            catch (Exception e) { Logger.LogWarning("RealismStack: LUT scan stopped: " + e.Message); }
            Logger.LogInfo("RealismStack: " + l.Count + " LUT file(s) found (Custom/Images/LUT and LUT folders of packages)");
            return l;
        }

        // Configuration Manager (F10): previous / next / none and the current LUT's name
        private void DrawLutPicker(ConfigEntryBase entry)
        {
            if (_lutList == null) _lutList = ScanLuts();
            int i = _lutList.IndexOf(_lut.Value);
            GUILayout.BeginVertical();
            GUILayout.Label(_lut.Value.Length == 0 ? "none" : LutCatalog.DisplayName(_lut.Value) + (i >= 0 ? "  (" + (i + 1) + " of " + _lutList.Count + ")" : ""));
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("<") && _lutList.Count > 0) _lut.Value = _lutList[i <= 0 ? _lutList.Count - 1 : i - 1];
            if (GUILayout.Button(">") && _lutList.Count > 0) _lut.Value = _lutList[i < 0 || i >= _lutList.Count - 1 ? 0 : i + 1];
            if (GUILayout.Button("None")) _lut.Value = "";
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        // ---- contact shadows: which lights (only each Person's 1-2 most important) ----------------------
        // per Person in view: lights ranked by intensity x range falloff (x spot cone) at the body centre (SmartShadows'
        // score); the top 1 (KeyLight) or 2 per Person, union over the Persons, at most 4 (the shader's slots). Positions
        // are read again before every render (RealismContactPass), so moving lights stay matched.
        private void SelectContactLights()
        {
            float now = Time.realtimeSinceStartup;
            if (now - _lightsAt > 2f) { _lightsAt = now; _lightList.Clear(); _lightList.AddRange(FindObjectsOfType<Light>()); }
            int per = _contactMode == "KeyLight" ? 1 : _contactMode == "All" ? 4 : 2;
            var union = new Dictionary<Light, float>();
            var scored = new List<KeyValuePair<Light, float>>();
            var sc = SuperController.singleton;
            Plane[] planes = GeometryUtility.CalculateFrustumPlanes(_cam.cullingMatrix); // VR: both eyes' frusta
            if (sc != null)
                foreach (var a in sc.GetAtoms())
                {
                    if (a.type != "Person" || !a.on || a.mainController == null) continue;
                    Vector3 c = a.mainController.transform.position + Vector3.up;
                    if (!GeometryUtility.TestPlanesAABB(planes, new Bounds(c, new Vector3(1f, 2f, 1f)))) continue;
                    scored.Clear();
                    foreach (var l in _lightList)
                    {
                        if (l == null || !l.isActiveAndEnabled || l.intensity <= 0f || l.renderMode == LightRenderMode.ForceVertex) continue;
                        float s = Score(l, c);
                        if (s > 0f) scored.Add(new KeyValuePair<Light, float>(l, s));
                    }
                    scored.Sort((x, y) => y.Value.CompareTo(x.Value));
                    for (int i = 0; i < scored.Count && i < per; i++)
                    {
                        float o;
                        union[scored[i].Key] = union.TryGetValue(scored[i].Key, out o) ? Mathf.Max(o, scored[i].Value) : scored[i].Value;
                    }
                }
            var pick = new List<KeyValuePair<Light, float>>(union);
            pick.Sort((x, y) => y.Value.CompareTo(x.Value));
            RS.ContactCount = Mathf.Min(4, pick.Count);
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < 4; i++)
            {
                RS.ContactLights[i] = i < RS.ContactCount ? pick[i].Key : null;
                if (i < RS.ContactCount) sb.Append(i > 0 ? ", " : "").Append(LightName(pick[i].Key)).Append(' ').Append(pick[i].Value.ToString("0.00", CultureInfo.InvariantCulture));
            }
            string log = sb.Length > 0 ? sb.ToString() : "none (no Person in view lit)";
            if (log != _contactLog) { _contactLog = log; Logger.LogInfo("RealismStack contact lights (" + _contactMode + (RS.ContactAll ? ": every light marches, these are listed" : "") + "): " + log); }
        }

        private static float Score(Light l, Vector3 p)
        {
            if (l.type == LightType.Directional) return l.intensity;
            if (l.type != LightType.Point && l.type != LightType.Spot) return 0f;
            Vector3 d = p - l.transform.position;
            float dist = d.magnitude;
            if (dist >= l.range) return 0f;
            if (l.type == LightType.Spot && Vector3.Angle(l.transform.forward, d) > l.spotAngle * 0.5f) return 0f;
            float x = dist / l.range, fall = 1f - x * x;
            return l.intensity * fall * fall;
        }

        private static string LightName(Light l) { var a = l.GetComponentInParent<Atom>(); return a != null ? a.uid : l.name; }

        // ---- environment light: one of VaM's own skies as the global sky (mset = Marmoset Skyshop, in VaM) ---------------
        private void EnvFromConfig()
        {
            string sky = "";
            var ctl = SkyshopLightController.singleton;
            _hdriPending = false;
            if (_testSet != null)
            {
                foreach (var t in _testSet.Split('+'))
                {
                    if (t.StartsWith("SKY", StringComparison.Ordinal) && int.TryParse(t.Substring(3), out int n))
                        if (ctl != null && ctl.skies != null && n >= 0 && n < ctl.skies.Length && ctl.skies[n] != null) sky = ctl.skies[n].name;
                    if (t.StartsWith("HDRI:", StringComparison.Ordinal)) // test: a starter or a user file by name (case does not matter on Windows)
                    {
                        string file = HdriPath(t.Substring(5) + ".hdr");
                        if (file == null) { Logger.LogWarning("RealismStack test: no HDRI " + t.Substring(5)); continue; }
                        HdriApply(file, "HDRI " + Path.GetFileName(file));
                        return;
                    }
                }
            }
            else if (_env.Value.StartsWith("HDRI", StringComparison.Ordinal))
            {
                // v0.6: a starter by preset ("HDRI Studio" = hdri\Studio.hdr next to the DLL) or the picked file
                string file = _env.Value == "HDRI file" ? HdriPath(_envHdri.Value) : HdriPath(_env.Value.Substring(5) + ".hdr");
                string what = _env.Value == "HDRI file" ? _envHdri.Value : _env.Value;
                if (file == null)
                {
                    if (_hdriWarned != what) { _hdriWarned = what; Logger.LogWarning("RealismStack HDRI: no file for '" + what + "'"); } // once per value
                    EnvApply(null, "", 0f, 0f, 0f); return;
                }
                HdriApply(file, "HDRI " + Path.GetFileName(file) + " yaw " + _envHdriYaw.Value.ToString("0.#", CultureInfo.InvariantCulture));
                return;
            }
            else if (_env.Value == "Custom") sky = _envSky.Value.Trim();
            else if (_env.Value == "VaM sky")
            {
                var vam = _envVamGlobal != null ? _envVamGlobal : (ctl != null && ctl.skyManager != null ? ctl.skyManager.GlobalSky : null);
                if (vam != null) sky = vam.name;
            }
            else EnvPresetSky.TryGetValue(_env.Value, out sky);
            mset.Sky found = null;
            if (!string.IsNullOrEmpty(sky) && ctl != null && ctl.skies != null) foreach (var s in ctl.skies) if (s != null && s.name == sky) found = s;
            if (!string.IsNullOrEmpty(sky) && found == null) { Logger.LogWarning("RealismStack environment: VaM has no sky '" + sky + "' (the survey line lists them)"); sky = ""; }
            EnvApply(found, sky ?? "", _envStrength.Value, _envDiffuse.Value, _envSpecular.Value);
            if (_hdri != null) { _hdri.Dispose(); _hdri = null; } // no HDRI wished: its sky and the decoded file go (re-look b)
        }

        // the HDRI's sky as the global sky once its worker is done (the current light stays meanwhile); the previous sky is
        // destroyed only after the switch
        private void HdriApply(string file, string label)
        {
            if (_hdri == null) _hdri = new HdriSky(Logger);
            var hs = _hdri.Get(file, _envHdriYaw.Value, Time.realtimeSinceStartup);
            if (hs == null) { _hdriPending = _hdri.Building; return; }
            EnvApply(hs, label, _envStrength.Value, _envDiffuse.Value, _envSpecular.Value);
            _hdri.ReleaseOld();
        }

        // a starter (hdri\<name> next to the DLL) or a file of the user's folder (Custom\Images\HDRI\...): full path, or null
        // (also for a name Windows does not allow, Path.Combine threw every frame)
        private string HdriPath(string name)
        {
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            string own = Path.Combine(Directory.GetCurrentDirectory(), HdriSky.OwnFolder.Replace('/', Path.DirectorySeparatorChar));
            foreach (var p in new[] { Path.Combine(Path.Combine(Path.GetDirectoryName(Info.Location), "hdri"), name), Path.Combine(own, name) })
                if (File.Exists(p)) return p;
            return null;
        }

        private System.Collections.Generic.List<string> ScanHdris()
        {
            var l = new System.Collections.Generic.List<string>();
            try
            {
                foreach (var dir in new[] { Path.Combine(Path.GetDirectoryName(Info.Location), "hdri"), Path.Combine(Directory.GetCurrentDirectory(), HdriSky.OwnFolder.Replace('/', Path.DirectorySeparatorChar)) })
                    if (Directory.Exists(dir)) foreach (var fl in Directory.GetFiles(dir, "*.hdr")) { string n = Path.GetFileName(fl); if (!l.Contains(n)) l.Add(n); }
            }
            catch (Exception) { }
            l.Sort(StringComparer.OrdinalIgnoreCase);
            return l;
        }

        private void DrawHdriPicker(ConfigEntryBase entry)
        {
            if (_hdriList == null) _hdriList = ScanHdris();
            int i = _hdriList.IndexOf(_envHdri.Value);
            GUILayout.BeginVertical();
            GUILayout.Label(_envHdri.Value.Length == 0 ? "none" : (_envHdri.Value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? _envHdri.Value : Path.GetFileNameWithoutExtension(_envHdri.Value)) + (i >= 0 ? "  (" + (i + 1) + " of " + _hdriList.Count + ")" : ""));
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("<") && _hdriList.Count > 0) _envHdri.Value = _hdriList[i <= 0 ? _hdriList.Count - 1 : i - 1];
            if (GUILayout.Button(">") && _hdriList.Count > 0) _envHdri.Value = _hdriList[i < 0 || i >= _hdriList.Count - 1 ? 0 : i + 1];
            if (GUILayout.Button("Rescan")) _hdriList = ScanHdris();
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        private void EnvApply(mset.Sky sky, string name, float master, float diffuse, float specular)
        {
            string key = sky == null || name.Length == 0 ? "" : string.Format(CultureInfo.InvariantCulture, "'{0}' strength {1:0.00} diffuse {2:0.00} specular {3:0.00}", name, master, diffuse, specular);
            if (key == _envApplied && sky == _envAppliedSky) return;
            EnvRestore();
            if (key.Length == 0) return;
            var ctl = SkyshopLightController.singleton;
            var mgr = ctl != null ? ctl.skyManager : null;
            if (mgr == null) { Logger.LogWarning("RealismStack environment: VaM's sky manager not found"); return; }
            _envVamGlobal = mgr.GlobalSky;
            // the scene's Camera Exposure (and light-map intensities) live on VaM's own sky only; skin / cloth read _ExposureIBL.w from
            // the global sky, so ours takes them over (scenes with a camera exposure of 1.2 came out ~17 % darker)
            var g = _envVamGlobal != null && _envVamGlobal != sky ? _envVamGlobal : null;
            float cam = g != null ? g.CamExposure : sky.CamExposure, dlm = g != null ? g.DiffIntensityLM : sky.DiffIntensityLM, slm = g != null ? g.SpecIntensityLM : sky.SpecIntensityLM;
            var was = SkyValues(sky);
            sky.MasterIntensity = master; sky.DiffIntensity = diffuse; sky.SpecIntensity = specular; sky.CamExposure = cam; sky.DiffIntensityLM = dlm; sky.SpecIntensityLM = slm;
            _envSaved[sky] = new[] { was, SkyValues(sky) };
            mgr.GlobalSky = sky;
            sky.Apply();
            _envApplied = key; _envAppliedSky = sky;
            Logger.LogInfo("RealismStack environment: " + key + ", camera exposure " + cam.ToString("0.00", CultureInfo.InvariantCulture) + " (VaM's sky was '" + (_envVamGlobal != null ? _envVamGlobal.name : "none") + "'; given back when Off)");
        }

        // VaM puts its own sky over ours when its World UI closes or a sky is picked, and its values into the shaders when a sky slider moves
        private void EnvKeep(SkyshopLightController ctl)
        {
            if (_envAppliedSky == null || ctl == null || ctl.skyManager == null) return;
            var now = ctl.skyManager.GlobalSky; var vam = _envVamGlobal;
            if (now == _envAppliedSky)
            {
                // Camera Exposure and the ambient value come from VaM's sky (EnvApply): applied again below only when the user moved them
                if (vam == null || vam == now || (vam.CamExposure == now.CamExposure && vam.DiffIntensityLM == now.DiffIntensityLM)) { now.Apply(); return; }
            }
            else if (now == null || now.name != ctl.skyName) return; // another plugin's sky: left to it
            else _envVamGlobal = now;
            _envAppliedSky = null; _dirty = true; // EnvFromConfig puts ours back
        }

        private static float[] SkyValues(mset.Sky s) { return new[] { s.MasterIntensity, s.DiffIntensity, s.SpecIntensity, s.CamExposure, s.DiffIntensityLM, s.SpecIntensityLM }; }

        // each value back only while it is still the one we wrote: a change in between (VaM's own sky sliders on "VaM sky") stays
        private static void PutBack(mset.Sky s, float[] was, float[] wrote)
        {
            var now = SkyValues(s);
            if (now[0] == wrote[0]) s.MasterIntensity = was[0];
            if (now[1] == wrote[1]) s.DiffIntensity = was[1];
            if (now[2] == wrote[2]) s.SpecIntensity = was[2];
            if (now[3] == wrote[3]) s.CamExposure = was[3];
            if (now[4] == wrote[4]) s.DiffIntensityLM = was[4];
            if (now[5] == wrote[5]) s.SpecIntensityLM = was[5];
        }

        private void EnvRestore()
        {
            if (_envApplied.Length == 0 && _envSaved.Count == 0) return;
            foreach (var kv in _envSaved) if (kv.Key != null) PutBack(kv.Key, kv.Value[0], kv.Value[1]);
            _envSaved.Clear();
            var ctl = SkyshopLightController.singleton;
            var mgr = ctl != null ? ctl.skyManager : null;
            if (mgr != null && _envVamGlobal != null) { mgr.GlobalSky = _envVamGlobal; _envVamGlobal.Apply(); }
            Logger.LogInfo("RealismStack environment: VaM's sky '" + (_envVamGlobal != null ? _envVamGlobal.name : "none") + "' and its values back");
            _envVamGlobal = null; _envApplied = ""; _envAppliedSky = null;
        }

        // VaM's own screen with the effects as set, then (next frame) with them off: the real camera, one frame apart
        private IEnumerator LivePair(float t)
        {
            string stem = Path.Combine(_outDir, "rs_live_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + t.ToString("0", CultureInfo.InvariantCulture));
            yield return new WaitForEndOfFrame();
            Capture(stem + "_on.png");
            SetAllEnabled(false);
            yield return new WaitForEndOfFrame();
            Capture(stem + "_off.png");
            SetAllEnabled(true);
        }

        private IEnumerator HairPair(float t)
        {
            string stem = Path.Combine(_outDir, "rs_hair_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + t.ToString("0.0", CultureInfo.InvariantCulture));
            yield return new WaitForEndOfFrame(); Capture(stem + "_with.png");
            MV.SkipHair = true; yield return new WaitForEndOfFrame(); Capture(stem + "_without.png");
            MV.SkipHair = false;
        }
        private IEnumerator MimicShots(float t)
        {
            string stem = Path.Combine(_outDir, "rs_mimic_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + t.ToString("0", CultureInfo.InvariantCulture));
            RealismPostMimic.Mode = 0; yield return new WaitForEndOfFrame(); Capture(stem + "_post.png");
            RealismPostMimic.Mode = 1; yield return new WaitForEndOfFrame(); Capture(stem + "_plain.png");
            RealismPostMimic.Mode = 2; yield return new WaitForEndOfFrame(); Capture(stem + "_loud.png");
            RealismPostMimic.Mode = 0;
        }
        private void SetAllEnabled(bool on)
        {
            foreach (var b in _ours) if (b != null) b.enabled = on;
            if (_ppb != null) _ppb.enabled = on;
            if (_contactOn) { if (on) Shader.EnableKeyword("VAMPERF_CONTACT"); else Shader.DisableKeyword("VAMPERF_CONTACT"); }
        }

        private void Capture(string file)
        {
            Texture2D tex = null;
            try { tex = ScreenCapture.CaptureScreenshotAsTexture(); File.WriteAllBytes(file, tex.EncodeToPNG()); Logger.LogInfo("RealismStack live shot " + Path.GetFileName(file)); }
            catch (Exception e) { Logger.LogWarning("RealismStack live shot failed: " + e.Message); }
            finally { if (tex != null) Destroy(tex); }
        }

        // VaM queues the skin (Graphics.DrawMesh) during the frame: a camera rendered by hand before that draws no skin
        private IEnumerator ShotsAtEndOfFrame(float t)
        {
            yield return new WaitForEndOfFrame();
            Shots(t);
        }

        // Two cameras copied from VaM's desktop camera at the same fixed poses (each Person's face 0.35 m, whole body 2.6 m):
        // one with the passes as set, one without, rendered in the same frame; then cost: 10 alternating renders each at the
        // face pose, each waited for on the GPU (1-pixel readback): median on - off = what the passes cost at 1920x1080.
        private void Shots(float t)
        {
            var sc = SuperController.singleton;
            if (sc == null || _cam == null) return;
            string stem = "rs_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + t.ToString("0", CultureInfo.InvariantCulture) + "_";
            GameObject goOn = null, goOff = null; RenderTexture rtOn = null, rtOff = null; Texture2D tex = null, px = null;
            try
            {
                Camera on = NewShotCam(ref goOn, ref rtOn, true), off = NewShotCam(ref goOff, ref rtOff, false);
                tex = new Texture2D(1920, 1080, TextureFormat.RGB24, false); px = new Texture2D(1, 1, TextureFormat.RGB24, false);
                Vector3 facePos = Vector3.zero, faceAim = Vector3.zero; bool haveFace = false; int persons = 0;
                foreach (var atom in sc.GetAtoms())
                {
                    if (atom.type != "Person" || !atom.on || persons >= 2) continue;
                    var cs = atom.GetComponentInChildren<DAZCharacterSelector>(true);
                    var bones = cs != null ? cs.rootBones : null;
                    var head = bones != null ? bones.GetDAZBone("head") : null; var le = bones != null ? bones.GetDAZBone("lEye") : null;
                    var re = bones != null ? bones.GetDAZBone("rEye") : null; var hip = bones != null ? bones.GetDAZBone("hip") : null;
                    if (head == null || le == null || re == null) continue;
                    persons++;
                    Vector3 eyes = (le.transform.position + re.transform.position) * 0.5f, fwd = eyes - head.transform.position; fwd.y = 0f;
                    if (fwd.sqrMagnitude < 1e-6f) fwd = head.transform.forward;
                    fwd.Normalize();
                    Vector3 aim = eyes - 0.035f * Vector3.up, pos = aim + 0.35f * fwd + 0.02f * Vector3.up;
                    if (!haveFace) { facePos = pos; faceAim = aim; haveFace = true; }
                    string who = atom.uid.Replace('#', '_').Replace(' ', '_');
                    Pair(on, off, rtOn, rtOff, tex, pos, aim, 40f, stem + "face_" + who);
                    Vector3 c = hip != null ? hip.transform.position : head.transform.position - 0.8f * Vector3.up;
                    Pair(on, off, rtOn, rtOff, tex, c + 2.6f * fwd + 0.2f * Vector3.up, c, 50f, stem + "body_" + who);
                }
                if (!haveFace || _attached.Length == 0 && !_contactOn) return;
                on.transform.SetPositionAndRotation(facePos, Quaternion.LookRotation(faceAim - facePos, Vector3.up));
                off.transform.SetPositionAndRotation(facePos, Quaternion.LookRotation(faceAim - facePos, Vector3.up));
                var ms = new List<double>[] { new List<double>(), new List<double>() };
                var sw = new System.Diagnostics.Stopwatch();
                for (int i = 0; i < 24; i++)
                {
                    int k = i % 2; var cam = k == 0 ? on : off; var rt = k == 0 ? rtOn : rtOff;
                    if (_contactOn) { if (k == 0) Shader.EnableKeyword("VAMPERF_CONTACT"); else Shader.DisableKeyword("VAMPERF_CONTACT"); }
                    sw.Reset(); sw.Start();
                    cam.Render();
                    RenderTexture.active = rt; px.ReadPixels(new Rect(0, 0, 1, 1), 0, 0); RenderTexture.active = null; // waits for the GPU
                    sw.Stop();
                    if (i >= 4) ms[k].Add(sw.Elapsed.TotalMilliseconds);
                }
                if (_contactOn) Shader.EnableKeyword("VAMPERF_CONTACT");
                double mOn = Median(ms[0]), mOff = Median(ms[1]);
                Logger.LogInfo(string.Format(CultureInfo.InvariantCulture, "RealismStack cost at {0:0} s (face view 1920x1080, MSAA {1}x, HDR {2}): render on {3:F2} ms, off {4:F2} ms, passes {5:+0.00;-0.00} ms ({6})",
                    t, Mathf.Max(1, QualitySettings.antiAliasing), on.allowHDR, mOn, mOff, mOn - mOff, _slots));
            }
            catch (Exception e) { Logger.LogWarning("RealismStack shots failed: " + e.Message); }
            finally
            {
                if (_contactOn) Shader.EnableKeyword("VAMPERF_CONTACT");
                RenderTexture.active = null;
                foreach (var o in new UnityEngine.Object[] { tex, px, goOn, goOff }) if (o != null) Destroy(o);
                foreach (var r in new[] { rtOn, rtOff }) if (r != null) { r.Release(); Destroy(r); }
            }
        }

        private Camera NewShotCam(ref GameObject go, ref RenderTexture rt, bool effects)
        {
            go = new GameObject(effects ? "VamPerfRSShotOn" : "VamPerfRSShotOff");
            var cam = go.AddComponent<Camera>();
            cam.CopyFrom(_cam);
            cam.stereoTargetEye = StereoTargetEyeMask.None; cam.nearClipPlane = 0.02f;
            cam.depthTextureMode = effects && (RS.AoOn || _contactOn || RS.DepthView) ? DepthTextureMode.Depth : DepthTextureMode.None;
            cam.enabled = false; // rendered only by hand
            rt = new RenderTexture(1920, 1080, 24) { antiAliasing = Mathf.Max(1, QualitySettings.antiAliasing) };
            cam.targetTexture = rt;
            if (effects) { var list = new List<Behaviour>(); PostProcessingBehaviour p = null; string k = ""; Attach(cam, RS.AoOn, RS.ToneOn || RS.DepthView || RS.ContactView, _aaOn, RS.Sharpen > 0f || RS.FinishOn, _contactOn, false, false, list, ref p, ref k); } // no motion pass: its copy of "before" runs once per frame on VaM's camera
            return cam;
        }

        private void Pair(Camera on, Camera off, RenderTexture rtOn, RenderTexture rtOff, Texture2D tex, Vector3 pos, Vector3 aim, float fov, string name)
        {
            var rot = Quaternion.LookRotation(aim - pos, Vector3.up);
            foreach (var c in new[] { on, off }) { c.transform.SetPositionAndRotation(pos, rot); c.fieldOfView = fov; }
            on.Render();
            if (_contactOn) Shader.DisableKeyword("VAMPERF_CONTACT");
            off.Render();
            if (_contactOn) Shader.EnableKeyword("VAMPERF_CONTACT");
            foreach (var kv in new[] { new KeyValuePair<RenderTexture, string>(rtOn, "_on.png"), new KeyValuePair<RenderTexture, string>(rtOff, "_off.png") })
            {
                RenderTexture.active = kv.Key; tex.ReadPixels(new Rect(0, 0, 1920, 1080), 0, 0); tex.Apply(); RenderTexture.active = null;
                File.WriteAllBytes(Path.Combine(_outDir, name + kv.Value), tex.EncodeToPNG());
            }
            Logger.LogInfo("RealismStack shot " + name + " (on/off)");
        }

        private static double Median(List<double> v)
        {
            if (v.Count == 0) return double.NaN;
            v.Sort();
            return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
        }

        private void Survey(Camera c)
        {
            var sb = new System.Text.StringBuilder("RealismStack survey: camera " + c.name + " (" + StereoText(c) + "), HDR " + c.allowHDR + ", MSAA " + c.allowMSAA +
                " (quality " + QualitySettings.antiAliasing + "x), depth mode " + c.depthTextureMode + ", path " + c.actualRenderingPath + ", components:");
            foreach (var b in c.GetComponents<Behaviour>()) sb.Append(' ').Append(b.GetType().Name).Append(b.enabled ? "" : "(off)");
            var fx = Shader.Find("Hidden/Post FX/FXAA");
            sb.Append("; VaM's FXAA shader ").Append(fx == null ? "missing" : fx.isSupported ? "ok" : "unsupported");
            Logger.LogInfo(sb.ToString());
            // VaM's skies (Environment.Sky / test SKY<n> take these): name, master / diffuse / specular intensity, cubes
            var ctl = SkyshopLightController.singleton;
            var mgr = ctl != null ? ctl.skyManager : null;
            var sk = new System.Text.StringBuilder("RealismStack survey: environment light _ExposureIBL " + Shader.GetGlobalVector("_ExposureIBL") + ", VaM's sky '" +
                (mgr != null && mgr.GlobalSky != null ? mgr.GlobalSky.name : "none") + "'; skies:");
            if (ctl != null && ctl.skies != null)
                for (int i = 0; i < ctl.skies.Length; i++)
                {
                    var s = ctl.skies[i];
                    if (s == null) continue;
                    sk.AppendFormat(CultureInfo.InvariantCulture, " [{0}] '{1}' master {2:0.00} diffuse {3:0.00} specular {4:0.00} spec cube {5}, sky cube {6};", i, s.name, s.MasterIntensity, s.DiffIntensity, s.SpecIntensity,
                        s.SpecularCube != null ? s.SpecularCube.name + " " + s.SpecularCube.width : "none", s.SkyboxCube != null ? s.SkyboxCube.name : "none");
                }
            Logger.LogInfo(sk.ToString());
        }
    }
    /// <summary>Read by the BepInEx Configuration Manager (F10) by name, if it is installed; our own class, no reference.</summary>
    internal sealed class ConfigurationManagerAttributes
    {
        public Action<ConfigEntryBase> CustomDrawer;
        public bool? HideDefaultButton;
    }

    /// <summary>A short note at the top of the desktop window (a few seconds; its own component: no OnGUI cost otherwise).</summary>
    internal sealed class NoteBox : MonoBehaviour
    {
        private string _text; private float _until; private GUIStyle _style;
        private static NoteBox _current;

        public static void Show(string text, float seconds)
        {
            if (_current == null) { var go = new GameObject("VamPerfRealismNote") { hideFlags = HideFlags.DontSave }; DontDestroyOnLoad(go); _current = go.AddComponent<NoteBox>(); }
            _current._text = text; _current._until = Time.realtimeSinceStartup + seconds;
        }

        private void OnGUI()
        {
            if (Time.realtimeSinceStartup > _until) { Destroy(gameObject); _current = null; return; }
            if (_style == null) { _style = new GUIStyle(GUI.skin.box) { fontSize = Mathf.Max(14, Screen.height / 60), wordWrap = true }; _style.normal.textColor = Color.white; }
            float w = Mathf.Min(Screen.width * 0.6f, 900f), h = _style.fontSize * 2.6f;
            var r = new Rect((Screen.width - w) / 2f, Screen.height * 0.04f, w, h);
            GUI.color = new Color(0f, 0f, 0f, 0.75f); GUI.DrawTexture(r, Texture2D.whiteTexture); GUI.color = Color.white; // VaM's IMGUI box is transparent
            GUI.Label(r, _text, _style);
        }
    }}
