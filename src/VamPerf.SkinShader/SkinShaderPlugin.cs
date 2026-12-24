using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
using UnityEngine;

namespace VamPerf.SkinShader
{
    /// <summary>
    /// Realism phase, SkinShader v1 (public research + VaM's own code). Our own shader
    /// (asset bundle built with Unity 2018.1.9f2) replaces VaM's skin shader on WHOLE Persons only: a Person qualifies
    /// when every skin zone uses VaM's plain GPU-skinned shader (no tessellation, no transparency), so no seams between
    /// shaders. The swap is in place on VaM's own per-Person material copies (all of VaM's textures and slider values
    /// stay; our settings are global shader values). Restore puts VaM's shader back exactly. Runtime only; off by default.
    /// </summary>
    [BepInPlugin(Guid, "VamPerf SkinShader", "1.0.0")]
    public class SkinShaderPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.skinshader";
        private const string SkinShaderName = "VamPerf/SkinPreIntegratedComputeBuff";
        private const string TessShaderName = "VamPerf/SkinPreIntegratedTessComputeBuff";   // v2: twin for VaM's tessellated skin
        private const string TessSourceName = "Custom/Subsurface/GlossNMTessMappedFixedComputeBuff";
        // the only VaM shaders ours was matched against ("any ...ComputeBuff without Tess/Transparent/..." also
        // accepted GlossCullComputeBuff, CullComputeBuff and whatever else VaM has; those zones would get an unmeasured look)
        private const string PlainSourceName = "Custom/Subsurface/GlossNMCullComputeBuff";
        // = the plain one + a detail normal map (_DetailMap, _DetailWeight; read from VaM's compiled shader); some male looks' Legs
        private const string DetailSourceName = "Custom/Subsurface/GlossNMDetailCullComputeBuff";
        private bool _detailZones;

        // v0.8: plugins that put their own skin shader on a Person every frame (SkinMicroDetail, BodySmoother: the right
        // session read their code, CC BY): such a Person keeps VaM's skin, ours would only fight them
        private BepInEx.Configuration.ConfigEntry<string> _skinScripts;
        private readonly Dictionary<Atom, string> _standDown = new Dictionary<Atom, string>();
        private float _standNext;
        private string SkinPlugin(Atom atom)
        {
            string words = _skinScripts != null ? _skinScripts.Value : "";
            if (string.IsNullOrEmpty(words.Trim())) return null;
            foreach (var s in VamPerf.Shared.AtomScripts.Of(atom)) // the atom's plugin manager, not a hierarchy search every 2 s
            {
                if (s == null || !s.enabled) continue;
                string name = s.GetType().Name + " " + (s.storeId ?? "");
                foreach (var w in words.Split(','))
                    if (w.Trim().Length > 0 && name.IndexOf(w.Trim(), System.StringComparison.OrdinalIgnoreCase) >= 0) return s.GetType().Name;
            }
            return null;
        }

        private sealed class Snap { public Shader Shader, Ours; public string Keywords; public string Where; public DAZSkinV2 Skin; public int Index; public Atom Atom; public bool Smoothed; public float Eye; }
        // a zone shows ours: its own target, or (a plain zone smoothed close up, v0.6) the tessellated twin
        // (the twin counts as ours on a plain zone also when it is not smoothed right now: VaM may have hidden the
        // zone while it was smoothed and put the twin back from its hide entry after the factor dropped)
        private bool IsOurs(Material m, Snap s) { return m.shader == s.Ours || (s.Ours == _shader && _tessShader != null && m.shader == _tessShader); }
        private Shader OursFor(Snap s) { return s.Smoothed && _tessShader != null ? _tessShader : s.Ours; }

        // the scene's Persons with their character selectors: rebuilt only when VaM's atom list changes or a load ends
        // (the scan used to copy the atom list and walk every Person's whole hierarchy once a second)
        private readonly List<KeyValuePair<Atom, DAZCharacterSelector>> _persons = new List<KeyValuePair<Atom, DAZCharacterSelector>>();
        private bool _personsDirty = true, _atomHook, _logDetails;
        private void OnAtomsChanged(List<string> uids) { _personsDirty = true; }
        // VaM's hide feature: MaterialOptions.materialToOriginalShader (material -> the shader to put back when it is shown again)
        private static readonly FieldInfo HideDictField = typeof(MaterialOptions).GetField("materialToOriginalShader", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private readonly Dictionary<Material, Snap> _swapped = new Dictionary<Material, Snap>();
        // VaM's shader of every material we ever took, kept after a hand-back: a plugin that saved OUR shader as its "original"
        // (SkinMicroDetail) puts ours back when it is removed; the next decision adopts it with VaM's shader from here
        private readonly Dictionary<Material, Shader> _vamShaderOf = new Dictionary<Material, Shader>();
        private readonly HashSet<int> _decided = new HashSet<int>();   // skins already swapped or left stock
        private readonly Dictionary<int, float> _waitingSince = new Dictionary<int, float>();
        private HashSet<string> _zones;
        private Shader _shader, _tessShader;
        private float _restoreAfter, _loadedAt, _nextScan;
        private bool _wasLoading = true, _restoreDone, _calibrate, _calStarted;
        private bool _showStock;                       // A/B toggle: every swapped zone shows VaM's shader (not saved)
        private bool _lowQuality;                      // VaM's Shader Quality below High: VaM's own skin is shown (FollowShaderQuality)
        private EyeOverlay _eyes;
        private ClothSwap _cloth; // v0.6 fabric shader on worn clothing (ClothSwap.cs); only while [Cloth] Fabric sheen > 0
        private Shader _clothShader;
        private float _clothAlphaAt = -1f; private bool _clothAlphaDone; // test: ClothAlphaCheckAfterSeconds
        private static readonly int EyeId = Shader.PropertyToID("_VamPerfEye");
        private static bool IsEye(string zone) { return zone == "Sclera" || zone == "Irises"; }
        private BepInEx.Configuration.ConfigEntry<bool> _followQuality;
        private readonly List<KeyValuePair<float, int>> _lodTest = new List<KeyValuePair<float, int>>();
        private int _lodTestNext;
        private BepInEx.Configuration.ConfigEntry<BepInEx.Configuration.KeyboardShortcut> _abKey;
        private readonly List<float> _abTest = new List<float>(); private int _abTestNext;
        // Test.EntryChanges: [Skin Upgrades] entries set like the settings window does (hand moves, preset choices)
        private readonly List<KeyValuePair<float, KeyValuePair<string, string>>> _entryTest = new List<KeyValuePair<float, KeyValuePair<string, string>>>(); private int _entryTestNext;
        private float _calibrateAfter;
        private string _calibrateMode = "Angle";
        private string _calibrateItem = ""; // v0.6 CalibrateMode Cloth: part of a worn item's name ("Scene B Top")
        private Texture2D _lut, _trans;
        private SkinUpgrades _upgrades; // the four skin-upgrade sliders (SkinUpgrades.cs)
        private ThicknessMap _thick;    // v0.3 thickness map for translucency (option in [Skin Upgrades])
        private SkinLive _live;         // v0.3 sweat / flush (sliders in [Skin Upgrades])
        private readonly List<SkinLive.Zone> _liveZones = new List<SkinLive.Zone>();
        private float _liveNext;
        private float _eyeLampAt = -1f; private bool _eyeLampDone; // v0.8 test: catchlight lamp
        private float _alphaHideFrom = -1f, _alphaHideTo = -1f; private int _alphaHideStep; // v0.8 test: Embody-style head hiding

        // our lookup tables are only referenced as global shader values; without the flag VaM's UnloadUnusedAssets on scene
        // load destroyed them and the shader read Unity's grey default (angle sweep: diffuse = 0.218 x albedo at any N.L)
        private void KeepTables()
        {
            if (_lut == null) { _lut = SkinLut.BuildDiffuse(); Logger.LogWarning("SkinShader: diffuse table was destroyed, rebuilt"); }
            if (_trans == null) { _trans = SkinLut.BuildTransmittance(); Logger.LogWarning("SkinShader: transmittance table was destroyed, rebuilt"); }
            if (Shader.GetGlobalTexture("_VamPerfSkinLUT") != _lut) Shader.SetGlobalTexture("_VamPerfSkinLUT", _lut);
            if (Shader.GetGlobalTexture("_VamPerfSkinTrans") != _trans) Shader.SetGlobalTexture("_VamPerfSkinTrans", _trans);
        }
        private readonly List<KeyValuePair<float, Dictionary<string, float>>> _sweep = new List<KeyValuePair<float, Dictionary<string, float>>>();
        private int _sweepNext;

        // "15:SpecScale=20,ColorMix=1;22:SpecScale=60" -> at 15 s and 22 s after a load set those _VamPerf* globals
        private void ParseSweep(string s)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            foreach (var step in (s ?? "").Split(new[] { ';' }, System.StringSplitOptions.RemoveEmptyEntries))
            {
                var tp = step.Split(':');
                if (tp.Length != 2 || !float.TryParse(tp[0].Trim(), System.Globalization.NumberStyles.Float, inv, out float t)) continue;
                var vals = new Dictionary<string, float>();
                foreach (var kv in tp[1].Split(','))
                {
                    var p = kv.Split('=');
                    if (p.Length == 2 && float.TryParse(p[1].Trim(), System.Globalization.NumberStyles.Float, inv, out float v)) vals[p[0].Trim()] = v;
                }
                _sweep.Add(new KeyValuePair<float, Dictionary<string, float>>(t, vals));
            }
            if (_sweep.Count > 0) Logger.LogInfo("SkinShader: sweep with " + _sweep.Count + " steps");
        }

        // Every Bind makes BepInEx rewrite the whole cfg (~20 times per start), unflushed; a power cut right after a VaM start
        // would zero-fill it (Enabled lost = mod off). Push it to the disk once all entries are bound.
        private VamPerf.Shared.ModuleStatus _status;
        private bool _on;

        private void Awake()
        {
            _status = new VamPerf.Shared.ModuleStatus("SkinShader", Info.Metadata.Version.ToString());
            try { Init(); if (_status.State == VamPerf.Shared.ModuleStatus.Off && _on) _status.Set(VamPerf.Shared.ModuleStatus.Running); }
            catch (System.Exception e) { _status.Set(VamPerf.Shared.ModuleStatus.Failed, "Start-up failed: " + e.Message); throw; }
            finally { SliderStore.FlushFile(Config.ConfigFilePath); }
            // from here on a changed entry is saved once, 0.3 s after the last change (a slider drag fires dozens of changes)
            if (_upgrades != null) _upgrades.StartDebouncedSaving();
        }

        private void OnApplicationQuit() { if (_upgrades != null) _upgrades.SaveNow(); }

        private void Init()
        {
            if (!Config.Bind("General", "Enabled", false, "Turn SkinShader on/off (off until verified).").Value)
            {
                Logger.LogInfo("SkinShader disabled in config.");
                _status.Set(VamPerf.Shared.ModuleStatus.Off, "Switched off in its settings.");
                return;
            }
            string zones = Config.Bind("Skin", "Zones", "Face,Lips,Ears,Head,Neck,Shoulders,Torso,Hips,Nipples,Forearms,Hands,Legs,Feet,Genitalia,Hidden",
                "Skin zones (VaM material names) that get the skin shader. A Person is only changed when ALL of these that it has " +
                "use VaM's plain GPU-skinned shader (no tessellation/transparency): no seams between shaders.").Value;
            ParseSweep(Config.Bind("Debug", "Sweep", "", "Test only: change globals over time after a load, e.g. 15:ShadowProbe=4;22:ShadowProbe=0 (sets _VamPerf<name>).").Value);
            _restoreAfter = Config.Bind("Test", "RestoreAfterSeconds", -1f, "Test only: seconds after a scene load to put VaM's shader back; negative = keep.").Value;
            foreach (var p in Config.Bind("Test", "ABToggleSeconds", "", "Test only: seconds after a load at which the A/B toggle is pressed (comma list), for unattended checks.").Value.Split(new[] { ',' }, System.StringSplitOptions.RemoveEmptyEntries))
                if (float.TryParse(p.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float abt)) _abTest.Add(abt);
            foreach (var p in Config.Bind("Test", "SmoothSteps", "", "Test only: publish VamPerf.Skin.Smooth the way PersonLOD does, at seconds after a load, e.g. 20:Person#2=3;35:Person#2=1 (what [Skin] SmoothPlainZones acts on).").Value.Split(new[] { ';' }, System.StringSplitOptions.RemoveEmptyEntries))
            {
                int c = p.IndexOf(':'), e = p.LastIndexOf('=');
                if (c > 0 && e > c && float.TryParse(p.Substring(0, c).Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float st)
                    && float.TryParse(p.Substring(e + 1).Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float sf))
                    _smoothTest.Add(new KeyValuePair<float, KeyValuePair<string, float>>(st, new KeyValuePair<string, float>(p.Substring(c + 1, e - c - 1).Trim(), sf)));
            }
            foreach (var p in Config.Bind("Test", "ShaderLodSteps", "", "Test only: set Shader.globalMaximumLOD (what VaM's Shader Quality sets: 250 / 400 / 600) at seconds after a load, e.g. 20:250,30:600; runtime only.").Value.Split(new[] { ',' }, System.StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = p.Split(':');
                if (kv.Length == 2 && float.TryParse(kv[0].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float lt) && int.TryParse(kv[1].Trim(), out int lod)) _lodTest.Add(new KeyValuePair<float, int>(lt, lod));
            }
            foreach (var step in Config.Bind("Test", "EntryChanges", "", "Test only: set [Skin Upgrades] entries the way the settings window does, at seconds after a load, e.g. 20:Subsurface softness=0.3;30:Preset=Cinematic;40:Save as My look=true.").Value.Split(new[] { ';' }, System.StringSplitOptions.RemoveEmptyEntries))
            {
                int c = step.IndexOf(':'), e = step.IndexOf('=');
                if (c > 0 && e > c && float.TryParse(step.Substring(0, c).Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float et))
                    _entryTest.Add(new KeyValuePair<float, KeyValuePair<string, string>>(et, new KeyValuePair<string, string>(step.Substring(c + 1, e - c - 1).Trim(), step.Substring(e + 1).Trim())));
            }
            _calibrate = Config.Bind("Test", "Calibrate", false, "Test only: controlled light sweep (one test light at known distances/angles, stock vs ours per step) -> skincal_*.csv.").Value;
            _calibrateAfter = Config.Bind("Test", "CalibrateAfterSeconds", 12f, "Test only: seconds after a scene load to start the light sweep.").Value;
            SkinCalibrateAngle.SliderSetsOverride = Config.Bind("Test", "CalibrateSliderSets", "", "Test only (CalibrateMode Angle): the patches + only these slider jobs on the test sphere, '/' between jobs, e.g. SubdermisColor=0;0;0/SubdermisColor=0.5;0.5;0.5; no shadow jobs. Empty = the built-in job list.").Value.Trim();
            SkinCalibrateAngle.ShadowSetsOverride = Config.Bind("Test", "CalibrateShadowSets", "", "Test only (CalibrateMode Angle): do only these shadow jobs on the test sphere, '/' between jobs, e.g. Shadow=selfpoint+ClonePoint=0+LightDist=1/Shadow=halfpoint+ClonePoint=0+LightDist=1+BlockFrom=0.87+CloneBias=0.014. Empty = the built-in job list.").Value.Trim();
            _calibrateMode = Config.Bind("Test", "CalibrateMode", "Angle", "Test only: Angle = light/view angle sweep on a test sphere with the Face material (skinang_*.csv); Distance = light distance/cone sweep on the chest (skincal_*.csv); Tess = v2 tessellation check on a coarse sphere with a tessellated zone's material (log only); Cloth = the Angle sphere with a worn item's material (CalibrateItem), VaM's clothing shader against ours.").Value;
            _clothAlphaAt = Config.Bind("Test", "ClothAlphaCheckAfterSeconds", -1f, "Test only: seconds after a load to measure VaM's clothing transparency rule (and ours) on the item named by CalibrateItem (clothalpha_*.csv); -1 = off.").Value;
            SkinCalibrateAngle.EnvDump = Config.Bind("Test", "CalibrateEnv", false, "Test only (CalibrateMode Angle / Cloth, backlog B4): the environment light alone (the scene's Skyshop sky, the test light off), VaM's shader and ours per pixel -> skinang_*_env.csv; only base + environment slider jobs.").Value;
            _calibrateItem = Config.Bind("Test", "CalibrateItem", "", "Test only (CalibrateMode Cloth): part of the worn item's name, e.g. Scene B Top.").Value.Trim();
            _logDetails = Config.Bind("Debug", "LogLights", false, "Diagnostics: at every swap log VaM's environment-light globals and every shadowing light as seen from that Person (searches all lights and bones: a small hitch after each load).").Value;
            _zones = new HashSet<string>();
            foreach (var z in zones.Split(',')) if (z.Trim().Length > 0) _zones.Add(z.Trim());
            // v0.6: VaM's built-in eye whites and irises use the same shader as the skin (GlossNMCull), so ours draws them too;
            // a Person whose eyes come from an eye item keeps that item as it is (its zones are hidden by VaM)
            if (Config.Bind("Eyes", "Enabled", false, "Our shader also on VaM's built-in eyes (eye whites and irises); off = VaM's eyes as they are. " +
                "The Wet eyes / Eye socket shadow sliders do not need it (they draw over VaM's own eyes). Its eye whites match VaM's (also under a sky since v0.7). Persons with an eye item keep theirs.").Value) { _zones.Add("Sclera"); _zones.Add("Irises"); }

            string path = Path.Combine(Path.GetDirectoryName(Info.Location), "vamperf_skinshader.bundle");
            var bundle = File.Exists(path) ? AssetBundle.LoadFromFile(path) : null;
            if (bundle == null) { Logger.LogError("SkinShader: cannot load " + path); _status.Set(VamPerf.Shared.ModuleStatus.Failed, "Its shader bundle (vamperf_skinshader.bundle) could not be loaded."); return; }
            bool tess = Config.Bind("Skin", "Tessellated", true, "v2: also replace VaM's tessellated skin (GlossNMTessMappedFixedComputeBuff, e.g. female torso/legs) with our tessellated twin, so such Persons get ours on all zones. Off = v1 behaviour (those Persons stay stock).").Value;
            _detailZones = Config.Bind("Skin", "DetailNormalZones", true, "Also replace VaM's GlossNMDetailCullComputeBuff (its skin shader with a second, detail normal map: e.g. the Legs of some male looks), so such Persons get ours on all zones (checked on two such looks: faces 1.003 / 1.005 x VaM's). Off = those Persons stay stock (as v0.7).").Value;
            _skinScripts = Config.Bind("StandDown", "SkinScripts", "SkinMicroDetail,BodySmoother", "A Person with a plugin whose class or plugin name contains one of these words keeps VaM's skin (such plugins put their own skin shader on every frame; ours would fight them). Empty = never stand down.");
            Shader eyeWet = null, eyeSocket = null, clothShader = null;
            foreach (var s in bundle.LoadAllAssets<Shader>()) { if (s.name == SkinShaderName) _shader = s; else if (s.name == TessShaderName && tess) _tessShader = s; else if (s.name == "VamPerf/EyeWetComputeBuff") eyeWet = s; else if (s.name == "VamPerf/EyeSocketComputeBuff") eyeSocket = s; else if (s.name == "VamPerf/ClothComputeBuff") clothShader = s; }
            if (_tessShader != null && !_tessShader.isSupported) { Logger.LogError("SkinShader: " + TessShaderName + " not supported, tessellated skin stays stock"); _tessShader = null; }
            if (tess && _tessShader == null) Logger.LogWarning("SkinShader: " + TessShaderName + " missing in the bundle, tessellated skin stays stock");
            if (_shader == null || !_shader.isSupported) { Logger.LogError("SkinShader: " + SkinShaderName + " missing or not supported"); _shader = null; _status.Set(VamPerf.Shared.ModuleStatus.Failed, "Its skin shader is missing or not supported by this graphics card."); return; }
            _on = true;

            // v0.6 eyes, step 2: overlay draws of VaM's own cornea / eye white (EyeOverlay.cs); nothing is drawn at 0
            if (eyeWet != null && eyeSocket != null && eyeWet.isSupported && eyeSocket.isSupported)
            {
                var wetE = Config.Bind("Eyes", "Wet eyes", 0f, new BepInEx.Configuration.ConfigDescription(
                    "The tear film: catchlights of the lights and the sky on the eye (over iris, pupil and the white), 0 = VaM's eyes.", new BepInEx.Configuration.AcceptableValueRange<float>(0f, 1f)));
                var sockE = Config.Bind("Eyes", "Eye socket shadow", 0f, new BepInEx.Configuration.ConfigDescription(
                    "The eye white a little darker towards the corners and under the lids, 0 = VaM's eyes.", new BepInEx.Configuration.AcceptableValueRange<float>(0f, 1f)));
                var lampE = Config.Bind("Eyes", "Catchlight size", 20f, new BepInEx.Configuration.ConfigDescription(
                    "How big each light is taken to be (lamp diameter, cm) for its catchlight in Wet eyes: bigger = a larger, softer reflection. Unity's lights have no size of their own.", new BepInEx.Configuration.AcceptableValueRange<float>(0f, 100f)));
                _eyes = new EyeOverlay(Logger, eyeWet, eyeSocket);
                var ah = Config.Bind("Test", "AlphaHideSeconds", "", "Test only: 'from:to' seconds after a load: the Face zones on our skin get Alpha Adjust -1 (as Embody does while possessed), then 0 again. Empty = off.").Value.Split(':');
                if (ah.Length == 2) { float.TryParse(ah[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _alphaHideFrom); float.TryParse(ah[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _alphaHideTo); }
                _eyeLampAt = Config.Bind("Test", "EyeLampSeconds", -1f, "Test only: seconds after a load to put a lamp (point light, intensity 3, no shadow) 1 m in front of the first Person's eyes for the catchlight check; it stays until the next load. -1 = off.").Value;
                System.EventHandler apply = (o, e) => { if (_eyes != null) _eyes.Set(wetE.Value, sockE.Value, lampE.Value); };
                wetE.SettingChanged += apply; sockE.SettingChanged += apply; lampE.SettingChanged += apply;
                apply(null, null);
            }
            else Logger.LogWarning("SkinShader eyes: the eye overlay shaders are not in this bundle: eye sliders off");

            // v0.6 cloth: our fabric shader on worn clothing, only while Fabric sheen > 0 (ClothSwap.cs)
            if (clothShader != null && clothShader.isSupported)
            {
                var sheenE = Config.Bind("Cloth", "Fabric sheen", 0f, new BepInEx.Configuration.ConfigDescription(
                    "Soft sheen of fabric fibres at grazing angles on worn clothing (not on hair, lashes, brows or eye items). 0 = VaM's own clothing shader.", new BepInEx.Configuration.AcceptableValueRange<float>(0f, 1f)));
                var exE = Config.Bind("Cloth", "Exclude", ClothRules.DefaultExclude, "Items with one of these words (or its plural) in their name keep VaM's clothing shader; comma-separated, any case. Default: hair, lash, eyelash, brow, eyebrow, eye, tear.");
                _clothShader = clothShader;
                _cloth = new ClothSwap(Logger, clothShader) { Force = Config.Bind("Test", "ClothForceOurs", false, "Test only: the fabric shader on clothing also at Fabric sheen 0 (to compare its base with VaM's clothing shader).").Value };
                System.EventHandler applyC = (o, e) => { if (_cloth != null) _cloth.Set(sheenE.Value, exE.Value); };
                sheenE.SettingChanged += applyC; exE.SettingChanged += applyC;
                applyC(null, null);
            }
            else Logger.LogWarning("SkinShader cloth: the fabric shader is not in this bundle: Fabric sheen off");

            var t0 = System.Diagnostics.Stopwatch.StartNew();
            var lut = _lut = SkinLut.BuildDiffuse();
            Shader.SetGlobalTexture("_VamPerfSkinLUT", lut);
            var sb = new System.Text.StringBuilder("SkinShader LUT (N.L=1 | N.L=0 | N.L=-0.3):");
            foreach (float v in new[] { 0f, 0.1f, 0.25f, 0.5f, 1f })
            {
                Color a = SkinLut.DiffuseAt(1f, v), b = SkinLut.DiffuseAt(0.5f, v), c = SkinLut.DiffuseAt(0.35f, v);
                sb.AppendFormat(System.Globalization.CultureInfo.InvariantCulture, " v={0}: ({1:F2},{2:F2},{3:F2}) | ({4:F2},{5:F2},{6:F2}) | ({7:F2},{8:F2},{9:F2});",
                    v, a.r, a.g, a.b, b.r, b.g, b.b, c.r, c.g, c.b);
            }
            Logger.LogInfo(sb.ToString());
            Shader.SetGlobalTexture("_VamPerfSkinTrans", _trans = SkinLut.BuildTransmittance());
            Shader.SetGlobalFloat("_VamPerfCurvToV", 0.001f / SkinLut.MaxInvRadiusPerMm); // curvature (1/m) -> diffuse table v (skin upgrades SSS / TRANS)
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnUnitySceneLoaded;
            Shader.SetGlobalFloat("_VamPerfShadowUV", Config.Bind("Skin", "ShadowMapRadius", 0.0248f, "VaM-like shadow filter: grid radius as a fraction of the shadow map at shadow strength 1, scaled by each light's strength like VaM (stock penumbra half-width 0.0226 of the map for spot and point at any resolution, on a test sphere; our 4x4 grid spans 0.91 of its radius -> 0.0248).").Value);
            // Point-light receiver offset in our cube-shadow compare = base + per-bias x the light's shadow bias (fitted
            // against VaM's skin: 0.6 cm in Scene B, bias 0; 1.2 cm in Scene A, bias 0.014). New key names on purpose:
            // builds up to v0.3 wrote "PointShadowOffsetCm = 1.2" into the cfg, and a new default never reaches an existing key.
            // v0.8: looks with a high Specular Intensity (to offset VaM's own Fresnel dimming) blow the two-lobe "Skin specular" out (e.g.
            // one such look's face 1.61 x VaM's with Cinematic); 0 = off (v0.7 behaviour)
            var specCap = Config.Bind("Skin", "SkinSpecularCap", 0.25f, "Skin specular (two-lobe) takes at most this much of VaM's spec map x Specular Intensity (per channel maximum). Stops chrome-white faces in looks with a high Specular Intensity; Scene A's Persons stay below 0.25. 0 = no cap (as v0.7); default 0.25 since v0.8.");
            Shader.SetGlobalFloat("_VamPerfSpec2Cap", Mathf.Max(0f, specCap.Value));
            specCap.SettingChanged += (o, e) => Shader.SetGlobalFloat("_VamPerfSpec2Cap", Mathf.Max(0f, specCap.Value)); // live from the settings window
            var alphaHide = Config.Bind("Skin", "HonorAlphaAdjust", true, "Our skin hides a zone while another plugin sets its Alpha Adjust to -1, as Embody (AcidBubbles) does to hide a possessed head from the VR / monitor camera (the face keeps its shadow). Off = such plugins cannot hide our skin (Embody logs \"Missing replacement shader\" and the face stays visible).");
            Shader.SetGlobalFloat("_VamPerfAlphaHide", alphaHide.Value ? 1f : 0f);
            alphaHide.SettingChanged += (o, e) => Shader.SetGlobalFloat("_VamPerfAlphaHide", alphaHide.Value ? 1f : 0f);
            Shader.SetGlobalFloat("_VamPerfPointBias", Config.Bind("Skin", "PointShadowOffsetBaseCm", 0.6f, "Stock match: receiver offset (cm) towards a point light in our shadow compare, the part that does not depend on the light. Fitted against VaM's skin (Scene B, lights with shadow bias 0). Debug.Sweep name: PointBias.").Value);
            Shader.SetGlobalFloat("_VamPerfPointBiasSlope", Config.Bind("Skin", "PointShadowOffsetPerBiasCm", 43f, "Stock match: extra receiver offset (cm) per unit of the point light's own shadow bias (0.014 x 43 = +0.6 cm in Scene A). Measured at bias 0 and 0.014 only. Debug.Sweep name: PointBiasSlope.").Value);
            Shader.SetGlobalFloat("_VamPerfShadowProbe", Config.Bind("Skin", "ShadowProbeTaps", 0, "Test (not yet verified against stock): 0 = every shadow sample takes all 16 taps; 4 or 8 = take that many first and the rest only where they disagree (faster; a thin occluder between the first taps can be missed).").Value);
            Logger.LogInfo("SkinShader: loaded " + _shader.name + ", lookup tables in " + t0.ElapsedMilliseconds + " ms, color space " +
                QualitySettings.activeColorSpace + ", shadows " + QualitySettings.shadows + " distance " + QualitySettings.shadowDistance + " projection " + QualitySettings.shadowProjection);
            _upgrades = new SkinUpgrades(Config, Path.Combine(Paths.ConfigPath, "dev.vamperf.skinshader.sliders.txt"), Logger);
            _thick = new ThicknessMap(Logger);
            _live = new SkinLive(Logger);
            var lv = Config.Bind("Test", "LiveLevels", "", "Test only: sweat,flush levels (0..1) used instead of the motion model, e.g. 1,1 or 1 1 (the Sweat / Flush sliders still scale them).").Value.Split(new[] { ',', ' ' }, System.StringSplitOptions.RemoveEmptyEntries);
            if (lv.Length == 2 && float.TryParse(lv[0].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float ls)
                && float.TryParse(lv[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float lf)) _live.Forced = new Vector2(ls, lf);
            // F9: VaM reads F1 (monitor UI), F2/F8/F11 only in Oculus sample scripts (decompiled); F9 is free
            _abKey = Config.Bind(SkinUpgrades.Section, "A/B stock vs ours", new BepInEx.Configuration.KeyboardShortcut(KeyCode.F9),
                "Press to show VaM's own skin shader on every Person we changed, in the same frame; press again for ours. Not saved (each VaM start shows ours).");
            _smoothOn = Config.Bind("Skin", "SmoothPlainZones", false, "Close up, smooth the zones VaM does not tessellate (face, arms, the male body) with VaM's Phong tessellation, as far as PersonLOD's SmoothPlainZones part asks per Person (v0.6; off).");
            if (_smoothOn.Value && _tessShader == null) Logger.LogWarning("SkinShader: SmoothPlainZones needs the tessellated twin ([Skin] Tessellated = true and the shader in the bundle): no close-up smoothing");
            _followQuality = Config.Bind("Skin", "FollowShaderQuality", true,
                "VaM's Shader Quality below High (VaM's settings, or a plugin such as GiveMeFPS): VaM's own skin is shown at that quality " +
                "(our skin shaders have no cheaper version); ours again at High. Off = ours at every quality.");
        }


        // v0.6 close-up smoothing of PLAIN zones (two modules): the PersonLOD part SmoothPlainZones
        // publishes AppDomain "VamPerf.Skin.Smooth" (atom uid -> factor, 1 = off); here a Person's plain zones go to our
        // tessellated twin (VaM's Phong tessellation, same lighting) while the factor > 1.15, back at <= 1.05; _Tess = factor on
        // their runtime copies. The IDs we drive go out as "VamPerf.Skin.SmoothedMaterials" so its TessDistance leaves them alone.
        private static readonly int TessId = Shader.PropertyToID("_Tess"), TessPhongId = Shader.PropertyToID("_TessPhong");
        private float _smoothNext;
        private BepInEx.Configuration.ConfigEntry<bool> _smoothOn;
        private HashSet<int> _smoothedPublished; // what "VamPerf.Skin.SmoothedMaterials" holds (null = nothing)
        private readonly List<KeyValuePair<float, KeyValuePair<string, float>>> _smoothTest = new List<KeyValuePair<float, KeyValuePair<string, float>>>();
        private int _smoothTestNext;

        private void SmoothTick()
        {
            var d = _smoothOn.Value ? System.AppDomain.CurrentDomain.GetData("VamPerf.Skin.Smooth") as Dictionary<string, float> : null;
            var skins = new HashSet<DAZSkinV2>();
            var ids = new HashSet<int>();
            MaterialOptions[] opts = null; Atom optsOf = null;
            foreach (var kv in _swapped)
            {
                var m = kv.Key; var s = kv.Value;
                if (optsOf != s.Atom) { opts = null; optsOf = s.Atom; }
                if (m == null || s.Ours != _shader || IsEye(s.Where.Substring(s.Where.LastIndexOf('/') + 1))) continue; // plain skin zones only
                float f = 1f;
                if (d == null || s.Atom == null || !d.TryGetValue(s.Atom.uid, out f)) f = 1f;
                bool want = s.Smoothed ? f > 1.05f : f > 1.15f;
                if (want) { m.SetFloat(TessId, f); m.SetFloat(TessPhongId, 0.75f); ids.Add(m.GetInstanceID()); }
                bool oursNow = IsOurs(m, s);
                s.Smoothed = want;
                if (!oursNow && m.shader != s.Shader && !_showStock && !_lowQuality && s.Atom != null)
                {
                    // VaM hides the zone right now: its hide entry gets the shader of this state
                    Dictionary<Material, Shader> dict;
                    var orig = HiddenOriginal(s.Atom, m, ref opts, out dict);
                    if (orig != null && (orig == _shader || orig == _tessShader)) dict[m] = OursFor(s);
                }
                if (!oursNow || _showStock || _lowQuality) continue; // VaM's shader (A/B, quality) or VaM hiding the zone: shader later
                Shader target = OursFor(s);
                if (m.shader == target) continue;
                int q = m.renderQueue;
                m.shader = target;
                m.renderQueue = q;
                SyncHideEntry(s.Atom, m, ref opts);
                if (s.Skin != null) skins.Add(s.Skin);
            }
            foreach (var skin in skins) if (skin != null) skin.FlushBuffers(); // VaM binds the skinning buffers again
            if (_smoothedPublished == null ? ids.Count > 0 : !_smoothedPublished.SetEquals(ids)) // the set, not its size
            {
                _smoothedPublished = ids.Count > 0 ? ids : null;
                System.AppDomain.CurrentDomain.SetData("VamPerf.Skin.SmoothedMaterials", _smoothedPublished);
                Logger.LogInfo("SkinShader: close-up smoothing on " + ids.Count + " plain zones");
            }
        }
        // VaM's Shader Quality below High -> VaM's own skin (checked once a second)
        private void FollowQuality()
        {
            bool low = _followQuality != null && _followQuality.Value && SkinPresets.BelowHighShaderQuality(Shader.globalMaximumLOD);
            if (low == _lowQuality) return;
            _lowQuality = low;
            ShowStock(_showStock || _lowQuality);
            Logger.LogInfo(low ? "SkinShader: VaM's shader quality is below High (shader LOD " + Shader.globalMaximumLOD + "): VaM's own skin until it is High again"
                               : "SkinShader: shader quality High again: our skin" + (_showStock ? " after the A/B press back" : " is back"));
            AbBanner.Show(gameObject, low ? "Skin: VaM's own (shader quality below High)" : _showStock ? "Skin: VaM's own shader (A/B)" : "Skin: VamPerf");
        }

        private void Update()
        {
            if (_upgrades != null) _upgrades.Tick(); // the debounced settings save
            if (_shader == null) return;
            var sc = SuperController.singleton;
            if (sc == null || sc.isLoading)
            {
                if (!_wasLoading && _swapped.Count > 0) RestoreAll("scene load");
                if (!_wasLoading && _cloth != null) _cloth.Restore("scene load");
                _wasLoading = true;
                SetSkinReady(false);
                return;
            }
            float now = Time.realtimeSinceStartup;
            if (_alphaHideFrom >= 0f && !_wasLoading && _loadedAt > 0f && _alphaHideStep < 2 && now - _loadedAt >= (_alphaHideStep == 0 ? _alphaHideFrom : _alphaHideTo))
            {
                float v = _alphaHideStep == 0 ? -1f : 0f; int n = 0;
                foreach (var kv in _swapped) if (kv.Key != null && kv.Value.Where.EndsWith("/Face")) { kv.Key.SetFloat("_AlphaAdjust", v); n++; }
                Logger.LogInfo("SkinShader test: Alpha Adjust " + v + " on " + n + " Face zone(s)");
                _alphaHideStep++;
            }
            if (_eyes != null && _eyeLampAt >= 0f && !_wasLoading && _loadedAt > 0f && now - _loadedAt >= _eyeLampAt && !_eyeLampDone) { _eyeLampDone = true; _eyes.PlaceTestLamp(); }
            if (_wasLoading) { _wasLoading = false; _loadedAt = now; _eyeLampDone = false; _restoreDone = false; _decided.Clear(); _waitingSince.Clear(); _sweepNext = 0; _abTestNext = 0; _lodTestNext = 0; _smoothTestNext = 0; _entryTestNext = 0; _calStarted = false; _personsDirty = true; _standDown.Clear(); _standNext = 0f; KeepTables(); if (_eyes != null) _eyes.Prune(); } // VaM unloads unused assets during its own scene loads
            while (_entryTestNext < _entryTest.Count && now - _loadedAt >= _entryTest[_entryTestNext].Key)
            {
                var kv = _entryTest[_entryTestNext++].Value;
                int sl = kv.Key.IndexOf('/'); // "Section/Entry" for entries outside [Skin Upgrades] (e.g. Eyes/Wet eyes)
                var def = sl > 0 ? new BepInEx.Configuration.ConfigDefinition(kv.Key.Substring(0, sl), kv.Key.Substring(sl + 1)) : new BepInEx.Configuration.ConfigDefinition(SkinUpgrades.Section, kv.Key);
                if (!Config.ContainsKey(def)) { Logger.LogWarning("SkinShader test: no entry '" + kv.Key + "' in [" + SkinUpgrades.Section + "]"); continue; }
                Logger.LogInfo("SkinShader test: " + kv.Key + " = " + kv.Value);
                Config[def].SetSerializedValue(kv.Value); // fires SettingChanged like the settings window
            }
            bool abTest = _abTestNext < _abTest.Count && now - _loadedAt >= _abTest[_abTestNext];
            if (abTest) _abTestNext++;
            if (abTest || (_abKey != null && _abKey.Value.IsDown()))
            {
                _showStock = !_showStock;
                ShowStock(_showStock || _lowQuality);
                Logger.LogInfo("SkinShader: A/B -> " + (_showStock ? "VaM's stock shader" : "ours") + (_lowQuality ? " (VaM's skin stays: shader quality below High)" : "") + (abTest ? " (test)" : ""));
                AbBanner.Show(gameObject, _lowQuality ? "Skin: VaM's own (shader quality below High)" : _showStock ? "Skin: VaM's own shader (A/B)" : "Skin: VamPerf");
            }
            while (_smoothTestNext < _smoothTest.Count && now - _loadedAt >= _smoothTest[_smoothTestNext].Key)
            {
                var st = _smoothTest[_smoothTestNext++].Value; // a NEW dictionary each change, as PersonLOD publishes it
                var old = System.AppDomain.CurrentDomain.GetData("VamPerf.Skin.Smooth") as Dictionary<string, float>;
                var nd = old != null ? new Dictionary<string, float>(old) : new Dictionary<string, float>();
                nd[st.Key] = st.Value;
                System.AppDomain.CurrentDomain.SetData("VamPerf.Skin.Smooth", nd);
                Logger.LogInfo("SkinShader test: VamPerf.Skin.Smooth " + st.Key + " = " + st.Value);
            }
            while (_lodTestNext < _lodTest.Count && now - _loadedAt >= _lodTest[_lodTestNext].Key)
            {
                Shader.globalMaximumLOD = _lodTest[_lodTestNext++].Value; // test: what VaM's Shader Quality does
                Logger.LogInfo("SkinShader test: Shader.globalMaximumLOD = " + Shader.globalMaximumLOD);
                FollowQuality();
            }
            if (!_atomHook) { _atomHook = true; sc.onAtomUIDsChangedHandlers += OnAtomsChanged; }
            if (_cloth != null)
            {
                try { _cloth.Tick(now, _showStock || _lowQuality); }
                catch (System.Exception e)
                {
                    // the fabric shader off for the session, VaM's clothing back
                    Logger.LogError("SkinShader cloth: stopped after an error, VaM's clothing shader back: " + e);
                _status.Part("FabricSheen", VamPerf.Shared.ModuleStatus.Failed); _status.Note("Fabric sheen stopped after an error; VaM's clothing shader is back.");
                    try { _cloth.Restore("error"); } catch (System.Exception e2) { Logger.LogError("SkinShader cloth: restore failed: " + e2.Message); }
                    _cloth = null;
                }
            }
            if (_clothAlphaAt >= 0f && !_clothAlphaDone && now - _loadedAt >= _clothAlphaAt)
            {
                _clothAlphaDone = true;
                Atom wearer; var am = WornItemMaterial(sc, _calibrateItem, out wearer);
                if (am == null) Logger.LogError("cloth alpha check: no worn item named like '" + _calibrateItem + "' with VaM's clothing shader");
                else StartCoroutine(ClothAlphaCheck.Run(am, Shader.Find(ClothSwap.VamClothShader), _clothShader, wearer.transform.position + Vector3.up * 2.5f + Vector3.right * 1f, Path.Combine(Paths.BepInExRootPath, "VamPerf"), Logger));
            }
            if (_calibrate && !_calStarted && _swapped.Count > 0 && now - _loadedAt >= _calibrateAfter)
            {
                _calStarted = true;
                // v2: both Persons can be swapped now; the face/distance sweeps keep using the one WITHOUT tessellated zones
                // (Scene A's man, as in all earlier runs), the tessellation check uses a tessellated zone (torso preferred)
                var tessAtoms = new HashSet<Atom>();
                foreach (var s in _swapped.Values) if (s.Ours == _tessShader && _tessShader != null) tessAtoms.Add(s.Atom);
                Atom man = null;
                foreach (var s in _swapped.Values) { if (man == null || (tessAtoms.Contains(man) && !tessAtoms.Contains(s.Atom))) man = s.Atom; }
                string outDir = Path.Combine(Paths.BepInExRootPath, "VamPerf");
                if (_calibrateMode == "Distance") StartCoroutine(SkinCalibrate.Run(this, man, outDir, Logger));
                else if (_calibrateMode == "Tess")
                {
                    Material tm = null; Snap ts = null;
                    foreach (var kv in _swapped)
                        if (kv.Key != null && kv.Value.Ours == _tessShader && (tm == null || kv.Value.Where.EndsWith("/Torso"))) { tm = kv.Key; ts = kv.Value; }
                    StartCoroutine(SkinCalibrateTess.Run(ts != null ? ts.Atom : null, tm, ts != null ? ts.Shader : null, ts != null ? ts.Keywords : "", _tessShader, outDir, Logger));
                }
                else if (_calibrateMode == "Cloth")
                {
                    // v0.6 cloth match: the item's runtime material (VaM's clothing shader) on the test sphere; ours = the fabric
                    // shader when the bundle has it (at Fabric sheen 0 = its base), else the skin shader
                    Atom wearer; var cm = WornItemMaterial(sc, _calibrateItem, out wearer);
                    if (cm == null) Logger.LogError("cloth calibrate: no worn item named like '" + _calibrateItem + "' with VaM's clothing shader");
                    else
                    {
                        SkinCalibrateAngle.FixedUvs = OpaqueUvs(cm, 3);
                        StartCoroutine(SkinCalibrateAngle.Run(wearer, cm, Shader.Find(ClothSwap.VamClothShader), string.Join(" ", cm.shaderKeywords), _clothShader != null ? _clothShader : _shader, outDir, Logger));
                    }
                }
                else
                {
                    Material face = null; Snap fs = null;
                    foreach (var kv in _swapped) if (kv.Key != null && kv.Value.Atom == man && kv.Value.Where.EndsWith("/Face")) { face = kv.Key; fs = kv.Value; break; }
                    StartCoroutine(SkinCalibrateAngle.Run(man, face, fs != null ? fs.Shader : null, fs != null ? fs.Keywords : "", _shader, outDir, Logger));
                }
            }
            for (int k = 0; k < _sweep.Count; k++)
                if (_sweepNext == k && now - _loadedAt >= _sweep[k].Key)
                {
                    foreach (var kv in _sweep[k].Value) // slider names move the slider (transient), anything else sets _VamPerf<name>
                    {
                        if (_upgrades == null || !_upgrades.SetTransient(kv.Key, kv.Value)) Shader.SetGlobalFloat("_VamPerf" + kv.Key, kv.Value);
                        if (kv.Key == "SkinDebug") // the debug views live in the probe variants (test builds with -Probe): switch them with it
                        {
                            Shader.SetGlobalFloat("_VamPerfSpecScale", 1f);
                            if (kv.Value > 0f) Shader.EnableKeyword("VAMPERF_PROBE"); else Shader.DisableKeyword("VAMPERF_PROBE");
                        }
                    }
                    Logger.LogInfo("SkinShader: sweep step " + k + " at " + _sweep[k].Key + " s");
                    _sweepNext++;
                }
            if (_restoreAfter >= 0f && !_restoreDone && now - _loadedAt >= _restoreAfter) { RestoreAll("test"); _restoreDone = true; SetSkinReady(true); return; } // test: nothing of ours left to wait for
            if (_live != null && _upgrades != null && !_restoreDone && now >= _liveNext) // sweat / flush, 10 times a second
            {
                _liveNext = now + 0.1f;
                _liveZones.Clear();
                if (_upgrades.Sweat > 0f || _upgrades.Flush > 0f)
                    foreach (var kv in _swapped)
                        if (kv.Key != null) _liveZones.Add(new SkinLive.Zone { M = kv.Key, A = kv.Value.Atom, Name = kv.Value.Where.Substring(kv.Value.Where.LastIndexOf('/') + 1) });
                try { _live.Tick(now, _upgrades.Sweat, _upgrades.Flush, _upgrades.LiveSpeed, _liveZones); }
                catch (System.Exception e) { Logger.LogError("SkinShader: sweat / flush stopped after an error: " + e); _status.Part("SweatFlush", VamPerf.Shared.ModuleStatus.Failed); _status.Note("Sweat / flush stopped after an error."); try { _live.ClearAll(); } catch { } _live = null; } // nothing stale stays published
            }
            if (_smoothOn != null && (_smoothOn.Value || _smoothedPublished != null) && _tessShader != null && !_restoreDone && now >= _smoothNext) { _smoothNext = now + 0.25f; try { SmoothTick(); } catch (System.Exception e) { Logger.LogError("SkinShader: close-up smoothing stopped after an error: " + e); _smoothOn = null; } } // off: one more tick puts the plain shader back (an error: no more smoothing this session; the restore at load / exit puts VaM's shader back)
            if (_restoreDone || now < _nextScan) return;
            if (_thick != null && _upgrades != null) // thickness map: follows its option; bakes each swapped skin type once
            {
                _thick.On = _upgrades.ThicknessMapOn;
                if (_thick.On) foreach (var snap in _swapped.Values) if (snap.Skin != null) _thick.Ensure(snap.Skin);
            }
            _nextScan = now + 1f;
            FollowQuality();
            if (_personsDirty)
            {
                _personsDirty = false;
                _persons.Clear();
                foreach (var atom in sc.GetAtoms())
                {
                    if (atom == null || atom.type != "Person") continue;
                    var sel = atom.GetComponentInChildren<DAZCharacterSelector>(true);
                    if (sel != null) _persons.Add(new KeyValuePair<Atom, DAZCharacterSelector>(atom, sel));
                }
                // materials of removed Persons (destroyed by VaM): nothing of ours is left on them, forget them (B6)
                List<Material> dead = null;
                foreach (var m in _swapped.Keys) if (m == null) (dead ?? (dead = new List<Material>())).Add(m);
                if (dead != null) foreach (var m in dead) _swapped.Remove(m);
                List<Material> gone = null;
                foreach (var m in _vamShaderOf.Keys) if (m == null) (gone ?? (gone = new List<Material>())).Add(m);
                if (gone != null) foreach (var m in gone) _vamShaderOf.Remove(m);
            }
            // per Person: the skin VaM draws now (DAZCharacter.skin; a changed character or gender has a new one) -> no search
            bool ready = true, checkPlugins = now >= _standNext;
            if (checkPlugins) _standNext = now + 2f;
            foreach (var p in _persons)
            {
                if (p.Key == null || p.Value == null) { _personsDirty = true; continue; }
                if (!p.Key.on) continue;
                var ch = p.Value.selectedCharacter;
                var skin = ch != null ? ch.skin : null;
                if (checkPlugins)
                {
                    string other = SkinPlugin(p.Key), was;
                    _standDown.TryGetValue(p.Key, out was);
                    if (other != was)
                    {
                        if (other != null)
                        {
                            _standDown[p.Key] = other;
                            bool ours = false;
                            if (skin != null) _decided.Remove(skin.GetInstanceID()); // this skin and every one we hand back: decided again when the plugin is gone
                            foreach (var s in _swapped.Values) if (s.Atom == p.Key) { ours = true; if (s.Skin != null) _decided.Remove(s.Skin.GetInstanceID()); }
                            Logger.LogInfo("SkinShader: '" + p.Key.uid + "' runs " + other + " (it sets its own skin shader): VaM's skin, left to it");
                            if (ours) RestoreAll(other + " on " + p.Key.uid, p.Key);
                        }
                        else
                        {
                            _standDown.Remove(p.Key);
                            Logger.LogInfo("SkinShader: '" + p.Key.uid + "' no longer runs " + was + ": decided again");
                        }
                    }
                }
                bool leftToIt = _standDown.ContainsKey(p.Key); // not "decided": a skin worn meanwhile gets its decision afterwards
                if (skin != null && !leftToIt) Consider(p.Key, skin, now);
                if (skin == null || !(leftToIt || _decided.Contains(skin.GetInstanceID()) || WaitedOut(skin.GetInstanceID(), now))) ready = false;
            }
            MarkEyes();
            SetSkinReady(ready);
        }

        // no skin effects on the eyes: a flag on VaM's runtime copies. Unity may drop a value the shader does not declare at a shader change, so it is
        // written again after ours (A/B, quality) and once a second (VaM's own hide + show)
        private void MarkEyes() { foreach (var kv in _swapped) if (kv.Value.Eye > 0f && kv.Key != null) kv.Key.SetFloat(EyeId, kv.Value.Eye); }

        // a skin still undecided this long after the load (not GPU-skinned, no GPU materials) does not hold SmartLoading's
        // loading screen: the decision itself still waits its 20 s
        private const float ReadyGraceSeconds = 3f;
        private bool WaitedOut(int id, float now) { float t; return _waitingSince.TryGetValue(id, out t) && now - t >= ReadyGraceSeconds; }

        // v0.4: VamPerf SmartLoading keeps the loading screen up until this is true (every Person's skin swapped or left
        // stock on purpose); false while VaM loads; absent (null) while SkinShader does not run
        private static object _skinReady;
        private static void SetSkinReady(bool ready)
        {
            if (_skinReady is bool b && b == ready) return;
            _skinReady = ready;
            System.AppDomain.CurrentDomain.SetData("VamPerf.Skin.Ready", ready);
        }

        // test only (cloth checks): the first material of a worn item whose name contains part, on VaM's clothing shader or ours
        private static Material WornItemMaterial(SuperController sc, string part, out Atom wearer)
        {
            wearer = null;
            if (string.IsNullOrEmpty(part)) return null;
            foreach (var a in sc.GetAtoms())
            {
                if (a == null || a.type != "Person") continue;
                foreach (var wrap in a.GetComponentsInChildren<DAZSkinWrap>())
                {
                    if (wrap == null || !wrap.isActiveAndEnabled || wrap.GPUmaterials == null || wrap.name.IndexOf(part, System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                    foreach (var m in wrap.GPUmaterials)
                        if (m != null && m.shader != null && (m.shader.name == ClothSwap.VamClothShader || m.shader.name == "VamPerf/ClothComputeBuff")) { wearer = a; return m; }
                }
            }
            return null;
        }

        // test only (CalibrateMode Cloth): n texture points of the material's _MainTex where it is opaque (alpha >= 0.99 with
        // opaque neighbours), at the 25 / 50 / 75 % brightness of those points; read through a 64x64 blit (textures VaM loads are
        // not readable). Falls back to the centre.
        private static Vector2[] OpaqueUvs(Material m, int n)
        {
            const int S = 64;
            var tex = m.GetTexture("_MainTex");
            var res = new List<Vector2>();
            if (tex != null)
            {
                var rt = RenderTexture.GetTemporary(S, S, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                var read = new Texture2D(S, S, TextureFormat.RGBA32, false);
                var prev = RenderTexture.active;
                try
                {
                    Graphics.Blit(tex, rt); RenderTexture.active = rt;
                    read.ReadPixels(new Rect(0, 0, S, S), 0, 0); read.Apply(false);
                    var px = read.GetPixels();
                    var ok = new List<KeyValuePair<float, Vector2>>();
                    for (int y = 2; y < S - 2; y++)
                        for (int x = 2; x < S - 2; x++)
                        {
                            bool opaque = true;
                            for (int dy = -1; dy <= 1 && opaque; dy++) for (int dx = -1; dx <= 1; dx++) if (px[(y + dy) * S + x + dx].a < 0.99f) { opaque = false; break; }
                            if (!opaque) continue;
                            var c = px[y * S + x];
                            ok.Add(new KeyValuePair<float, Vector2>(0.3f * c.r + 0.59f * c.g + 0.11f * c.b, new Vector2((x + 0.5f) / S, (y + 0.5f) / S)));
                        }
                    ok.Sort((p, q) => p.Key.CompareTo(q.Key));
                    for (int i = 0; i < n && ok.Count > 0; i++) res.Add(ok[(int)((i + 1f) / (n + 1f) * (ok.Count - 1))].Value);
                }
                finally { RenderTexture.active = prev; RenderTexture.ReleaseTemporary(rt); Destroy(read); }
            }
            if (res.Count == 0) res.Add(new Vector2(0.5f, 0.5f));
            return res.ToArray();
        }

        private Shader TargetFor(string vamShader) { return vamShader == PlainSourceName || (_detailZones && vamShader == DetailSourceName) ? _shader : vamShader == TessSourceName ? _tessShader : null; }

        // a zone VaM is hiding (MaterialOptions.SetMaterialHide: its hide shader is on the material, the real shader waits in
        // the hide entry): returns that real shader and the entry's dictionary, or null if the material is not hidden
        // VaM's hide entry for a material (whether or not it is hidden right now), or null: MaterialOptions.SetMaterialHide adds it at
        // the first hide and never updates it, so whoever changes the shader of a material with an entry must change the entry too
        internal static Dictionary<Material, Shader> HideEntry(Atom atom, Material m, ref MaterialOptions[] options)
        {
            if (HideDictField == null || atom == null || m == null) return null;
            if (options == null) options = atom.GetComponentsInChildren<MaterialOptions>(true);
            foreach (var mo in options)
            {
                var d = HideDictField.GetValue(mo) as Dictionary<Material, Shader>;
                if (d != null && d.ContainsKey(m)) return d;
            }
            return null;
        }

        // after every shader we set on a shown zone: a later hide + show brings back this shader
        private static void SyncHideEntry(Atom atom, Material m, ref MaterialOptions[] options)
        {
            var d = HideEntry(atom, m, ref options);
            if (d != null) d[m] = m.shader;
        }

        internal static Shader HiddenOriginal(Atom atom, Material m, ref MaterialOptions[] options, out Dictionary<Material, Shader> dict)
        {
            dict = null;
            if (HideDictField == null) return null;
            if (options == null) options = atom.GetComponentsInChildren<MaterialOptions>(true);
            foreach (var mo in options)
            {
                var d = HideDictField.GetValue(mo) as Dictionary<Material, Shader>;
                if (d != null && mo.hideShader != null && m.shader == mo.hideShader && d.TryGetValue(m, out var orig) && orig != null) { dict = d; return orig; }
            }
            return null;
        }

        // swap a whole Person's skin, or decide to leave it stock; wait while VaM's GPU materials are not set up yet
        private void Consider(Atom atom, DAZSkinV2 skin, float now)
        {
            int id = skin.GetInstanceID();
            if (_decided.Contains(id)) return;
            var names = skin.materialNames;
            var mats = skin.GPUmaterials;
            if (names == null || mats == null || skin.numMaterials == 0)
            {
                // no GPU materials (yet): wait like a skin not yet switched to VaM's GPU copies, then leave it stock
                if (!_waitingSince.ContainsKey(id)) _waitingSince[id] = now;
                else if (now - _waitingSince[id] >= 20f) { _decided.Add(id); _waitingSince.Remove(id); Logger.LogInfo("SkinShader: " + atom.uid + " stays stock: its skin has no GPU materials"); }
                return;
            }
            var slots = new List<int>();
            string reason = null;
            var targets = new List<Shader>();
            var vamShaders = new List<Shader>();                          // what goes back on restore
            var hideDicts = new List<Dictionary<Material, Shader>>();     // not null: the zone is hidden by VaM right now
            MaterialOptions[] options = null;
            for (int i = 0; i < skin.numMaterials && i < names.Length && i < mats.Length; i++)
            {
                if (!_zones.Contains(names[i]) || mats[i] == null) continue;
                Shader vam = mats[i].shader;
                Dictionary<Material, Shader> hideDict = null;
                if (vam == _shader || (_tessShader != null && vam == _tessShader)) // ours, unmanaged (put back by another plugin): adopt it
                {
                    Shader known;
                    vam = _vamShaderOf.TryGetValue(mats[i], out known) && known != null ? known : Shader.Find(vam == _shader ? PlainSourceName : TessSourceName);
                    if (vam == null) continue;
                }
                // VaM's plain skin shader gets ours, its tessellated one our tessellated twin (v2); nothing else was matched
                Shader target = TargetFor(vam.name);
                if (target == null)
                {
                    // a zone VaM is hiding counts by the shader VaM will put back (one hidden zone used to
                    // keep the whole Person stock)
                    var orig = HiddenOriginal(atom, mats[i], ref options, out hideDict);
                    if (orig != null) { vam = orig; target = TargetFor(vam.name); }
                }
                if (target == null && IsEye(names[i])) continue; // an eye zone ours cannot take stays VaM's alone (no seam to the skin)
                if (target == null)
                {
                    string sh = vam.name;
                    if (!sh.EndsWith("ComputeBuff"))
                    {
                        if (!_waitingSince.ContainsKey(id)) _waitingSince[id] = now;
                        if (now - _waitingSince[id] < 20f) return; // VaM switches to its GPU copies a moment after the load
                        reason = names[i] + " is not GPU-skinned (" + sh + ")";
                    }
                    else reason = names[i] + " uses " + sh + (sh == TessSourceName ? " (tessellated twin off or missing)" : " (ours was not matched against it)");
                    break;
                }
                slots.Add(i); targets.Add(target); vamShaders.Add(vam); hideDicts.Add(hideDict);
            }
            _decided.Add(id);
            _waitingSince.Remove(id);
            if (reason == null && slots.Count == 0) return;
            if (reason != null) { Logger.LogInfo("SkinShader: " + atom.uid + " stays stock (whole Person only): " + reason); return; }
            int nTess = 0, nHidden = 0;
            for (int k = 0; k < slots.Count; k++)
            {
                int i = slots[k];
                var m = mats[i];
                if (_swapped.ContainsKey(m)) continue;
                bool hidden = hideDicts[k] != null;
                _vamShaderOf[m] = vamShaders[k];
                _swapped[m] = new Snap { Shader = vamShaders[k], Ours = targets[k], Keywords = string.Join(" ", m.shaderKeywords),
                    Where = atom.uid + "/" + names[i], Skin = skin, Index = i, Atom = atom, Eye = !IsEye(names[i]) ? 0f : names[i] == "Irises" ? 2f : 1f };
                if (targets[k] == _tessShader) { nTess++; LogTess(atom.uid + "/" + names[i], m); }
                if (hidden) { hideDicts[k][m] = targets[k]; nHidden++; continue; } // VaM puts ours on when the zone is shown again
                int q = m.renderQueue;
                m.shader = _showStock || _lowQuality ? vamShaders[k] : targets[k]; // A/B showing stock, or shader quality below High: VaM's
                m.renderQueue = q;
                SyncHideEntry(atom, m, ref options);
            }
            // the skinning buffers bound to the materials do not survive a shader swap (chain tests 1-5: the zone drew nothing);
            // VaM binds them again after this, as after its own hide swap (DAZCharacterMaterialOptions.SetMaterialHide)
            skin.FlushBuffers();
            Logger.LogInfo("SkinShader: " + atom.uid + " -> ours on " + slots.Count + " zones (" + nTess + " tessellated, " + nHidden + " hidden by VaM)");
            if (_logDetails) { LogSky(); LogLights(atom); }
        }


        // the scene's shadowing lights as seen from this Person's head (VaM-like filter: its world width = map fraction x the
        // light's shadow-map width there; spot: 2 d tan(angle/2), point cube face: 2 d)
        private void LogLights(Atom atom)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            // his forehead (4.5 cm above the eyes) and the other Persons' heads: is one of them on the ray to a light, how far?
            Vector3 forehead = atom.transform.position;
            var cs = atom.GetComponentInChildren<DAZCharacterSelector>(true);
            if (cs != null && cs.rootBones != null)
            {
                var le = cs.rootBones.GetDAZBone("lEye"); var re = cs.rootBones.GetDAZBone("rEye");
                if (le != null && re != null) forehead = (le.transform.position + re.transform.position) * 0.5f + Vector3.up * 0.045f;
            }
            var others = new List<KeyValuePair<string, Vector3>>();
            foreach (var a in SuperController.singleton.GetAtoms())
            {
                if (a == atom || a.type != "Person" || !a.on) continue;
                var ocs = a.GetComponentInChildren<DAZCharacterSelector>(true);
                var ob = ocs != null && ocs.rootBones != null ? ocs.rootBones.GetDAZBone("head") : null;
                if (ob != null) others.Add(new KeyValuePair<string, Vector3>(a.uid, ob.transform.position));
            }
            float uvr = Shader.GetGlobalFloat("_VamPerfShadowUV");
            Logger.LogInfo(string.Format(inv, "SkinShader: shadow globals _ShadowPointBiasBase {0:G4} _ShadowPointKernel {1:G4} _ShadowFilterLevel {2:G4}; QualitySettings shadowResolution {3}, shadows {4}",
                Shader.GetGlobalFloat("_ShadowPointBiasBase"), Shader.GetGlobalFloat("_ShadowPointKernel"), Shader.GetGlobalFloat("_ShadowFilterLevel"), QualitySettings.shadowResolution, QualitySettings.shadows));
            foreach (var l in FindObjectsOfType<Light>())
            {
                if (!l.isActiveAndEnabled || l.shadows == LightShadows.None || l.type == LightType.Directional) continue;
                Vector3 toL = l.transform.position - forehead;
                float d = toL.magnitude; toL /= d;
                float map = l.type == LightType.Spot ? 2f * d * Mathf.Tan(l.spotAngle * 0.5f * Mathf.Deg2Rad) : 2f * d;
                var occ = new System.Text.StringBuilder();
                foreach (var o in others)
                {
                    Vector3 v = o.Value - forehead; float t = Vector3.Dot(v, toL); float lat = (v - toL * t).magnitude;
                    occ.AppendFormat(inv, "; {0}'s head centre {1:F1} cm along the ray, {2:F1} cm beside it", o.Key, t * 100f, lat * 100f);
                }
                Logger.LogInfo(string.Format(inv, "SkinShader: light {0} ({1}) {2}{3}, range {4:F1}, shadows {5} strength {6:F2} bias {7:F3} normalBias {8:F3} near {9:F2} res {10}/{11}, {12:F2} m from {13}'s forehead -> VaM-like kernel +-{14:F1} cm there{15}",
                    l.name, l.transform.parent != null ? l.transform.parent.name : "-", l.type, l.type == LightType.Spot ? " " + l.spotAngle.ToString("F0", inv) + " deg" : "",
                    l.range, l.shadows, l.shadowStrength, l.shadowBias, l.shadowNormalBias, l.shadowNearPlane, l.shadowResolution, l.shadowCustomResolution, d, atom.uid, uvr * map * 100f, occ));
            }
        }
        // VaM's tessellation settings on a zone that gets our twin (property block of VaM's shader: _Tess, _TessTex, _TessPhong)
        private void LogTess(string where, Material m)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var t = m.HasProperty("_TessTex") ? m.GetTexture("_TessTex") : null;
            Logger.LogInfo(string.Format(inv, "SkinShader: tessellated {0}: _Tess {1:G4} _TessPhong {2:G4} _TessTex {3}", where,
                m.HasProperty("_Tess") ? m.GetFloat("_Tess") : float.NaN, m.HasProperty("_TessPhong") ? m.GetFloat("_TessPhong") : float.NaN,
                t != null ? t.name + " " + t.width + "x" + t.height : "none (white default)"));
        }

        // VaM's environment light (Marmoset Skyshop globals) that our shader now uses like VaM's own skin does
        private void LogSky()
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new System.Text.StringBuilder("SkinShader: sky");
            sb.AppendFormat(inv, " _ShadowPointBiasBase={0:F4} _ShadowPointKernel={1:F3}", Shader.GetGlobalFloat("_ShadowPointBiasBase"), Shader.GetGlobalFloat("_ShadowPointKernel"));
            foreach (var n in new[] { "_ExposureIBL", "_UniformOcclusion", "_SH0" })
            {
                var v = Shader.GetGlobalVector(n);
                sb.AppendFormat(inv, " {0}=({1:F3},{2:F3},{3:F3},{4:F3})", n, v.x, v.y, v.z, v.w);
            }
            var cube = Shader.GetGlobalTexture("_SpecCubeIBL");
            var m = Shader.GetGlobalMatrix("_SkyMatrix");
            sb.AppendFormat(inv, " _SpecCubeIBL={0} _SkyMatrix diag=({1:F2},{2:F2},{3:F2})",
                cube != null ? cube.name + " " + cube.width : "none", m.m00, m.m11, m.m22);
            Logger.LogInfo(sb.ToString());
        }

        /// <summary>Put VaM's shader back on every material we changed and check it is exactly as before.</summary>
        private void RestoreAll(string why, Atom only = null) // only: that Person's zones (a stand-down), the rest stays ours
        {
            if (only == null && _live != null) _live.ClearAll(); // our _VamPerfLive off VaM's material copies first
            int ok = 0, bad = 0, hidden = 0, hideFixed = 0, foreign = 0;
            MaterialOptions[] opts = null; Atom optsOf = null;
            var atoms = new HashSet<Atom>();
            var skins = new HashSet<DAZSkinV2>();
            var done = new List<Material>();
            foreach (var kv in _swapped)
            {
                var m = kv.Key; var s = kv.Value;
                if (only != null && s.Atom != only) continue;
                done.Add(m);
                if (m == null) continue; // VaM destroyed the material: nothing of ours left
                if (IsEye(s.Where.Substring(s.Where.LastIndexOf('/') + 1))) m.SetFloat(EyeId, 0f); // our eye flag off VaM's copy
                if (s.Skin != null) skins.Add(s.Skin);
                if (s.Atom != null) atoms.Add(s.Atom);
                if (m.shader == s.Shader) { ok++; continue; } // the A/B toggle shows VaM's shader already
                // VaM's hide shader is on: nothing of ours on the material, VaM's hide entry is handed back below (B5: this
                // used to be logged as a mismatch)
                if (!IsOurs(m, s))
                {
                    // VaM's hide shader (its hide entry is handed back below) or another plugin's shader (left to it, nothing of ours on it)
                    if (optsOf != s.Atom) { opts = null; optsOf = s.Atom; }
                    Dictionary<Material, Shader> hd;
                    if (s.Atom != null && HiddenOriginal(s.Atom, m, ref opts, out hd) != null) hidden++; else foreign++;
                    continue;
                }
                int q = m.renderQueue; // the current one: VaM's Render Queue slider may have changed it since the swap
                m.shader = s.Shader;
                m.renderQueue = q;
                string kw = string.Join(" ", m.shaderKeywords);
                if (m.shader == s.Shader && m.renderQueue == q && kw == s.Keywords) ok++;
                else { bad++; Logger.LogError("SkinShader: restore MISMATCH on " + s.Where + ": shader " + m.shader.name + " queue " + m.renderQueue + " keywords [" + kw + "]"); }
            }
            // VaM's hide feature remembers "the shader before hiding" per material: if that is ours, make it VaM's again
            if (HideDictField != null)
                foreach (var atom in atoms)
                    if (atom != null)
                        foreach (var mo in atom.GetComponentsInChildren<MaterialOptions>(true))
                        {
                            var dict = HideDictField.GetValue(mo) as Dictionary<Material, Shader>;
                            if (dict == null) continue;
                            foreach (var m in new List<Material>(dict.Keys))
                                if (_swapped.TryGetValue(m, out var s2) && (dict[m] == s2.Ours || (s2.Ours == _shader && _tessShader != null && dict[m] == _tessShader))) { dict[m] = s2.Shader; hideFixed++; }
                        }
            foreach (var skin in skins) if (skin != null) skin.FlushBuffers(); // VaM binds the skinning buffers again
            if (only == null && _smoothedPublished != null) { _smoothedPublished = null; System.AppDomain.CurrentDomain.SetData("VamPerf.Skin.SmoothedMaterials", null); }
            Logger.LogInfo("SkinShader: restored " + ok + " materials (" + why + "), " + bad + " mismatches, " + hidden + " zones hidden by VaM, " + hideFixed + " hide entries handed back" + (foreign > 0 ? ", " + foreign + " zones carry another plugin's shader (left to it)" : ""));
            if (hidden > hideFixed) Logger.LogError("SkinShader: " + (hidden - hideFixed) + " hidden zone(s) without a hide entry of ours: check them when VaM shows them again");
            if (only == null) _swapped.Clear(); else foreach (var m in done) _swapped.Remove(m);
        }

        /// <summary>Test only (SkinCalibrate): switch the swapped materials between our shader and VaM's, keep them tracked.</summary>
        internal void UseOurs(bool ours) { ShowStock(!ours, false); } // no log line per calibration step

        /// <summary>A/B: every swapped zone to VaM's shader (stock) or ours, all in this frame. Zones VaM is hiding (its hide
        /// shader on) get the new shader in VaM's hide entry instead; VaM binds the skinning buffers again after the swap.</summary>
        private void ShowStock(bool stock, bool log = true)
        {
            var skins = new HashSet<DAZSkinV2>();
            int n = 0, bad = 0, left = 0;
            MaterialOptions[] opts = null; Atom optsOf = null;
            foreach (var kv in _swapped)
            {
                var m = kv.Key; var s = kv.Value;
                if (optsOf != s.Atom) { opts = null; optsOf = s.Atom; }
                if (m == null) continue;
                if (!IsOurs(m, s) && m.shader != s.Shader)
                {
                    // hidden by VaM right now: VaM puts the shader in its hide entry back when it shows the zone again, so that entry
                    // gets the shader of this switch (the zone came back with the other shader than the rest)
                    left++;
                    if (s.Atom != null) { Dictionary<Material, Shader> dict; if (HiddenOriginal(s.Atom, m, ref opts, out dict) != null) dict[m] = stock ? s.Shader : OursFor(s); }
                    continue;
                }
                int q = m.renderQueue; // the current one, as RestoreAll
                m.shader = stock ? s.Shader : OursFor(s);
                m.renderQueue = q;
                SyncHideEntry(s.Atom, m, ref opts);
                if (s.Skin != null) skins.Add(s.Skin);
                n++;
                // self-check, as RestoreAll: stock = VaM's snapshot (shader, keywords), the queue kept
                if (stock && (m.shader != s.Shader || m.renderQueue != q || string.Join(" ", m.shaderKeywords) != s.Keywords))
                { bad++; Logger.LogError("SkinShader: A/B mismatch on " + s.Where + ": shader " + m.shader.name + " queue " + m.renderQueue); }
            }
            foreach (var skin in skins) if (skin != null) skin.FlushBuffers();
            MarkEyes();
            if (log || bad > 0) Logger.LogInfo("SkinShader: A/B " + (stock ? "VaM's shader" : "ours") + " on " + n + " zones" + (stock ? ", " + bad + " mismatches with VaM's snapshot" : "") + (left > 0 ? ", " + left + " hidden by VaM (their hide entries follow)" : ""));
        }

        private void OnUnitySceneLoaded(UnityEngine.SceneManagement.Scene s, UnityEngine.SceneManagement.LoadSceneMode m) { KeepTables(); }

        private void OnDestroy()
        {
            if (_upgrades != null) _upgrades.SaveNow();
            System.AppDomain.CurrentDomain.SetData("VamPerf.Skin.Ready", null); _skinReady = null;
            System.AppDomain.CurrentDomain.SetData("VamPerf.Skin.SmoothedMaterials", null);
            if (_atomHook && SuperController.singleton != null) SuperController.singleton.onAtomUIDsChangedHandlers -= OnAtomsChanged;
            UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnUnitySceneLoaded;
            if (_swapped.Count > 0) RestoreAll("plugin destroyed");
            if (_live != null) _live.ClearAll(); // the exertion map goes also when no skin was swapped
            if (_upgrades != null) _upgrades.DisableAll();
            if (_thick != null) { _thick.Dispose(); _thick = null; }
            if (_eyes != null) { _eyes.Dispose(); _eyes = null; }
            if (_cloth != null) { _cloth.Restore("plugin destroyed"); _cloth = null; }
        }
    }

    /// <summary>Two seconds of text at the top of the desktop window after an A/B press, so it is clear which skin is showing
    /// Its own component, added on a press and removed again: no OnGUI cost while nothing is shown.
    /// Desktop window only (Unity's OnGUI is not drawn in a headset).</summary>
    internal sealed class AbBanner : MonoBehaviour
    {
        private string _text; private float _until; private GUIStyle _style;

        internal static void Show(GameObject host, string text)
        {
            var b = host.GetComponent<AbBanner>() ?? host.AddComponent<AbBanner>();
            b._text = text; b._until = Time.realtimeSinceStartup + 2f;
        }

        private void Update() { if (Time.realtimeSinceStartup > _until) Destroy(this); }

        private void OnGUI()
        {
            if (Event.current.type != EventType.Repaint) return;
            if (_style == null) _style = new GUIStyle(GUI.skin.label) { fontSize = 22, fontStyle = FontStyle.Bold, alignment = TextAnchor.UpperCenter };
            var r = new Rect(0f, 24f, Screen.width, 40f);
            _style.normal.textColor = Color.black; GUI.Label(new Rect(r.x + 1f, r.y + 1f, r.width, r.height), _text, _style);
            _style.normal.textColor = Color.white; GUI.Label(r, _text, _style);
        }
    }
}
