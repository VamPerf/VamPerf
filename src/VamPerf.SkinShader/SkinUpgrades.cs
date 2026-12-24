using System;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace VamPerf.SkinShader
{
    /// <summary>
    /// Skin upgrades : four 0..1 sliders, global for every
    /// Person, live. Each slider sets its shader global and, while it is above 0, its own shader keyword (so each effect
    /// costs only while it is on). Presets (SkinPresets / SkinLook): choosing one sets the sliders; moving a slider by hand
    /// stores the values as "Custom" and selects it; "My look" changes only by "Save as My look". Every change is saved at
    /// once: BepInEx writes the cfg (flushed to disk here) and SliderStore keeps a write-through copy (values, preset, My
    /// look, Custom), used when the cfg comes back empty after a power
    /// cut. Debug.Sweep moves the sliders transiently (globals + keywords only, nothing saved). The entries show as sliders /
    /// a list in BepInEx Configuration Manager (BepInEx org, LGPL-3.0, installed separately; we do not ship or reference it).
    /// </summary>
    internal sealed class SkinUpgrades
    {
        internal const string Section = "Skin Upgrades";
        private static readonly string[] AllKeywords = { SliderStore.KwSss, SliderStore.KwRedEdge, SliderStore.KwTrans, SliderStore.KwSpec2 };
        internal const string KwPores = "VAMPERF_PORES"; // v0.3 pores slider (not part of the presets: they stay as the user tuned them)
        private ConfigEntry<float> _pores, _sweat, _flush, _liveSpeed;
        private ConfigEntry<bool> _thickMap, _transBlock;
        internal const float TransBlockMeters = 0.04f; // how far past the skin the light's shadow map is asked: a thin part's own shadow (nose, ear, finger) is skipped
        internal bool ThicknessMapOn { get { return _thickMap.Value; } }
        internal float Sweat { get { return SliderStore.Snap(_sweat.Value); } }
        internal float Flush { get { return SliderStore.Snap(_flush.Value); } }
        internal float LiveSpeed { get { return _liveSpeed.Value; } }
        private readonly ConfigFile _cfg;
        private readonly string _copyPath;
        private readonly ManualLogSource _log;
        private readonly ConfigEntry<float> _sss, _red, _trans, _spec2, _thin, _m1, _m2;
        private readonly ConfigEntry<string> _preset, _myLook, _custom;
        private readonly ConfigEntry<bool> _saveMyLook;
        // two-lobe specular strength x VaM's spec map: same reflected light as VaM's sheen on the test sphere at light angles
        // 0-40 deg, slider 1 (plan Task 5, sphere spec2a: gain 1 gave 0.012 of it; Fresnel F0 0.028 -> ~14x VaM's at 140 deg)
        internal const float Spec2Gain = 84f;
        private SliderValues _applied;
        private readonly Reentry _setting = new Reentry(); // we are setting entries ourselves (preset, start): not a hand move

        internal SkinUpgrades(ConfigFile cfg, string copyPath, ManualLogSource log)
        {
            _cfg = cfg; _copyPath = copyPath; _log = log;
            string cfgText = null;
            try { cfgText = System.IO.File.ReadAllText(cfg.ConfigFilePath); } catch (Exception) { } // before our Bind adds the section
            bool hadSection = SliderStore.HasSection(cfgText, Section);
            var r01 = new AcceptableValueRange<float>(0f, 1f);
            const string tail = " 0 = VaM's stock look and cost; live, saved at once. (Settings window: BepInEx Configuration Manager, installed separately, LGPL-3.0; its default key F1 is also VaM's monitor key, so give it another, e.g. F10.)";
            _preset = cfg.Bind(Section, "Preset", SkinPresets.Stock, new ConfigDescription("Look: Stock (VaM's skin), Natural, Soft, Cinematic, My look (yours, kept until you tick 'Save as My look' again) or Custom (your last hand-tuned values: moving any slider selects it).",
                new AcceptableValueList<string>(SkinPresets.Names)));
            _sss = cfg.Bind(Section, "Subsurface softness", 0f, new ConfigDescription("Soft skin: light scatters under the skin (smoother shading, red wraps around curves)." + tail, r01));
            _red = cfg.Bind(Section, "Red shadow edges", 0f, new ConfigDescription("Red light reaches further into shadow edges, as under real skin." + tail, r01));
            _trans = cfg.Bind(Section, "Translucency", 0f, new ConfigDescription("Light shines through thin parts (ears, nose, fingers) when lit from behind." + tail, r01));
            _spec2 = cfg.Bind(Section, "Skin specular", 0f, new ConfigDescription("Two-layer skin sheen (two Beckmann lobes, Kelemen/Szirmay-Kalos) instead of VaM's single sharp highlight." + tail, r01));
            _thin = cfg.Bind(Section, "TranslucencyThinness", 1f, new ConfigDescription("Translucency only: how readily curved parts count as thin (higher = more of the skin lets light through).", new AcceptableValueRange<float>(0.1f, 4f)));
            _m1 = cfg.Bind(Section, "SkinSpecularRoughness1", 0.3f, new ConfigDescription("Skin specular only: Beckmann roughness of the sharper of the two lobes (starting value 0.3).", new AcceptableValueRange<float>(0.05f, 1f)));
            _m2 = cfg.Bind(Section, "SkinSpecularRoughness2", 0.6f, new ConfigDescription("Skin specular only: Beckmann roughness of the broader lobe (starting value 0.6).", new AcceptableValueRange<float>(0.05f, 1f)));
            _myLook = cfg.Bind(Section, "My look values", "", "Your saved look (Sss, RedEdges, Trans, Spec2, Thin), set only by 'Save as My look'; choose Preset = My look to get it back.");
            _custom = cfg.Bind(Section, "Custom values", "", "Your last hand-tuned values, stored automatically whenever you move a slider; choose Preset = Custom to get them back.");
            _saveMyLook = cfg.Bind(Section, "Save as My look", false, "Tick to store the current sliders as My look (it unticks itself).");
            _pores = cfg.Bind(Section, "Pores", 0f, new ConfigDescription("Micro detail: fine pores in the skin's sheen (highlights break up like real skin; fades out at distance). 0 = off and no cost. Not part of the presets.", r01));
            _thickMap = cfg.Bind(Section, "Translucency thickness map", false, "Translucency only: use the real skin thickness (baked once per character mesh, a short hitch: ears, nose, fingers glow, thick parts do not) instead of the curvature guess. Changes how translucency looks in every preset that uses it.");
            _transBlock = cfg.Bind(Section, "Translucency blocked by walls", false, "Translucency only: a wall, another Person or an object between a lamp and the ear, nose or finger stops the glow (off: light from behind shines through everything). Point and spot lights with shadows; blockers closer than 4 cm to the skin are missed. Changes how translucency looks in every preset that uses it.");
            _sweat = cfg.Bind(Section, "Sweat", 0f, new ConfigDescription("Sweat / wetness: the skin gets wetter (glossier, sharper highlights, slightly darker), slowly over time and faster while a Person moves; mostly face, neck, chest and back. This sets the maximum. 0 = off and no cost. Not part of the presets.", r01));
            _flush = cfg.Bind(Section, "Flush", 0f, new ConfigDescription("Flush: cheeks, ears, neck and chest redden while a Person moves and fade when they rest. This sets the maximum. 0 = off and no cost. Not part of the presets.", r01));
            _liveSpeed = cfg.Bind(Section, "Sweat and flush speed", 1f, new ConfigDescription("How fast sweat and flush build up and fade (1 = sweat over minutes, flush over seconds; 2 = twice as fast).", new AcceptableValueRange<float>(0.1f, 10f)));

            // Start writes only the cfg (BepInEx saves; the plugin flushes it at the end of Awake), never the copy: the copy
            // changes only on the user's own moves, so a test cfg with slider values cannot end up in it.
            SliderValues cur = null;
            _setting.Run(() =>
            {
                var saved = SliderStore.Load(copyPath);
                if (SliderStore.ShouldRecover(hadSection, saved == null ? null : saved.Current))
                {
                    SetEntries(saved.Current); // BepInEx saves the cfg
                    if (saved.MyLook != null) _myLook.Value = SkinPresets.Format(saved.MyLook);
                    if (saved.Custom != null) _custom.Value = SkinPresets.Format(saved.Custom);
                    if (saved.Preset != null && Array.IndexOf(SkinPresets.Names, saved.Preset) >= 0) _preset.Value = saved.Preset;
                    SetExtras(saved.Extras);
                    SliderStore.FlushFile(cfg.ConfigFilePath);
                    log.LogWarning("skin upgrades: the config came back without slider values; recovered them from the flushed copy " + copyPath);
                }
                var look = Look();
                if (look.MyLook == null && look.Current.AnyOn) look.MyLook = SkinPresets.Copy(look.Current); // first start with presets: your values become My look
                look.FixLabel(); // label = what is set
                Store(look);
                if (_saveMyLook.Value) _saveMyLook.Value = false; // a tick left over from a crash is not a request
                cur = look.Current;
            });

            foreach (var e in new[] { _sss, _red, _trans, _spec2, _thin }) e.SettingChanged += OnLookChanged;
            foreach (var e in new[] { _m1, _m2, _pores, _sweat, _flush, _liveSpeed }) e.SettingChanged += OnTuningChanged;
            _transBlock.SettingChanged += OnTuningChanged;
            _preset.SettingChanged += OnPresetChanged;
            _saveMyLook.SettingChanged += OnSaveMyLook;
            SetTuning();
            Apply(cur, "start, preset " + _preset.Value);
        }

        internal SliderValues Current { get { return _applied; } }

        // advanced values the keyword blocks read (not sliders)
        private void SetTuning()
        {
            Shader.SetGlobalFloat("_VamPerfTransThin", _thin.Value);
            Shader.SetGlobalFloat("_VamPerfTransBlock", _transBlock.Value ? TransBlockMeters : 0f);
            Shader.SetGlobalFloat("_VamPerfSpec2M1", _m1.Value);
            Shader.SetGlobalFloat("_VamPerfSpec2M2", _m2.Value);
            Shader.SetGlobalFloat("_VamPerfSpec2Gain", Spec2Gain);
            SetPores(_pores.Value);
        }

        private float _poresTransient = -1f; // Debug.Sweep value (not saved); -1 = the config's
        private void SetPores(float v)
        {
            if (_poresTransient >= 0f) v = _poresTransient;
            v = SliderStore.Snap(v); // a drag "to 0" that stops at 0.003 is off (no keyword, no cost)
            Shader.SetGlobalFloat("_VamPerfPores", v);
            if (v > 0f) Shader.EnableKeyword(KwPores); else Shader.DisableKeyword(KwPores);
        }

        private SliderValues FromEntries()
        {
            return new SliderValues { Sss = _sss.Value, RedEdges = _red.Value, Trans = _trans.Value, Spec2 = _spec2.Value, Thin = _thin.Value };
        }

        private void SetEntries(SliderValues v)
        {
            _sss.Value = v.Sss; _red.Value = v.RedEdges; _trans.Value = v.Trans; _spec2.Value = v.Spec2; _thin.Value = v.Thin;
        }

        private SkinLook Look()
        {
            return new SkinLook { Current = FromEntries(), Preset = _preset.Value, MyLook = SkinPresets.Parse(_myLook.Value), Custom = SkinPresets.Parse(_custom.Value) };
        }

        // entries = the state (call inside _setting.Run); BepInEx skips values that did not change
        private void Store(SkinLook look)
        {
            SetEntries(look.Current);
            _myLook.Value = look.MyLook == null ? "" : SkinPresets.Format(look.MyLook);
            _custom.Value = look.Custom == null ? "" : SkinPresets.Format(look.Custom);
            _preset.Value = look.Preset;
        }

        // a slider (or the thinness) moved by hand: these values are Custom now; My look stays as saved
        private void OnLookChanged(object sender, EventArgs e)
        {
            if (_setting.Active) return;
            var look = Look();
            look.HandMove(look.Current);
            _setting.Run(() => Store(look));
            SetTuning();
            Apply(look.Current, "changed by hand, preset Custom");
            Persist();
        }

        private void OnSaveMyLook(object sender, EventArgs e)
        {
            if (_setting.Active || !_saveMyLook.Value) return;
            var look = Look();
            look.SaveMyLook();
            _setting.Run(() => { Store(look); _saveMyLook.Value = false; });
            _log.LogInfo("skin upgrades: current values saved as My look");
            Persist();
        }

        private void OnTuningChanged(object sender, EventArgs e)
        {
            SetTuning();
            Persist();
        }

        private void OnPresetChanged(object sender, EventArgs e)
        {
            if (_setting.Active) return;
            string name = _preset.Value;
            var look = Look();
            if (!look.Choose(name))
            {
                _log.LogInfo("skin upgrades: preset " + name + " has no values yet (Custom: move a slider; My look: tick 'Save as My look')");
                look.FixLabel(); // the list goes back to what is set
                _setting.Run(() => Store(look));
                Persist();
                return;
            }
            _setting.Run(() => Store(look));
            SetTuning();
            Apply(look.Current, "preset " + name);
            Persist();
        }

        // Saving: a slider drag in the settings window fires dozens of change events, and each used to rewrite the cfg
        // two or three times, flush it twice and write the copy. Now ONE save 0.3 s after the last change: the plugin
        // calls StartDebouncedSaving() at the end of its start (BepInEx then no longer saves on every set; any entry of the
        // plugin that changes is saved by us), Tick() every frame and SaveNow() when it shuts down. Until
        // StartDebouncedSaving is called everything saves at once, as before. A power cut within 0.3 s of a change loses
        // that change only.
        private readonly Debounce _save = new Debounce(0.3f);
        private bool _debounced;

        internal void StartDebouncedSaving()
        {
            if (_debounced) return;
            _cfg.Save();
            SliderStore.FlushFile(_cfg.ConfigFilePath);
            _cfg.SaveOnConfigSet = false;
            _cfg.SettingChanged += (o, e) => _save.Touch(Time.realtimeSinceStartup); // every entry of the plugin, not only ours
            _debounced = true;
        }

        internal void Tick() { if (_debounced && _save.Due(Time.realtimeSinceStartup)) PersistNow(true); }

        /// <summary>Shutdown / module off: write what is pending.</summary>
        internal void SaveNow() { if (_debounced && _save.Take()) PersistNow(true); }

        private void Persist()
        {
            if (_debounced) _save.Touch(Time.realtimeSinceStartup); else PersistNow(false);
        }

        private void PersistNow(bool saveCfg)
        {
            try
            {
                if (saveCfg) _cfg.Save();
                SliderStore.FlushFile(_cfg.ConfigFilePath);
                SliderStore.Save(_copyPath, FromEntries(), _preset.Value, SkinPresets.Parse(_myLook.Value), SkinPresets.Parse(_custom.Value), Extras());
                if (saveCfg) _log.LogInfo("skin upgrades: settings saved (cfg + flushed copy)");
            }
            catch (Exception ex) { _log.LogError("skin upgrades: could not save the settings: " + ex.Message); }
        }

        // tuning values outside the four sliders: in the flushed copy too, so a zero-filled cfg does not lose them
        private System.Collections.Generic.Dictionary<string, float> Extras()
        {
            return new System.Collections.Generic.Dictionary<string, float>
            {
                { "Roughness1", _m1.Value }, { "Roughness2", _m2.Value }, { "Pores", _pores.Value }, { "Sweat", _sweat.Value }, { "Flush", _flush.Value },
                { "LiveSpeed", _liveSpeed.Value }, { "ThicknessMap", _thickMap.Value ? 1f : 0f }, { "TransBlock", _transBlock.Value ? 1f : 0f },
            };
        }

        private void SetExtras(System.Collections.Generic.Dictionary<string, float> x)
        {
            float v;
            if (x.TryGetValue("Roughness1", out v)) _m1.Value = v; // each entry's own range clamps the value
            if (x.TryGetValue("Roughness2", out v)) _m2.Value = v;
            if (x.TryGetValue("Pores", out v)) _pores.Value = v;
            if (x.TryGetValue("Sweat", out v)) _sweat.Value = v;
            if (x.TryGetValue("Flush", out v)) _flush.Value = v;
            if (x.TryGetValue("LiveSpeed", out v)) _liveSpeed.Value = v;
            if (x.TryGetValue("ThicknessMap", out v)) _thickMap.Value = v >= 0.5f;
            if (x.TryGetValue("TransBlock", out v)) _transBlock.Value = v >= 0.5f;
        }

        /// <summary>Debug.Sweep: move one slider by name (Sss, RedEdges, Trans, Spec2) without saving anything.</summary>
        internal bool SetTransient(string name, float value)
        {
            var v = new SliderValues { Sss = _applied.Sss, RedEdges = _applied.RedEdges, Trans = _applied.Trans, Spec2 = _applied.Spec2, Thin = _applied.Thin };
            float c = Mathf.Clamp01(value);
            switch (name)
            {
                case "Sss": v.Sss = c; break;
                case "RedEdges": v.RedEdges = c; break;
                case "Trans": v.Trans = c; break;
                case "Spec2": v.Spec2 = c; break;
                case "Pores": _poresTransient = c; SetPores(c); return true;
                default: return false;
            }
            Apply(v, "sweep (not saved)");
            return true;
        }

        internal void DisableAll()
        {
            foreach (string k in AllKeywords) Shader.DisableKeyword(k);
            Shader.DisableKeyword(KwPores);
        }

        private void Apply(SliderValues v, string why)
        {
            var s = SliderStore.Snapped(v); // below 0.005 = off: the shader gets 0 and the keyword goes
            Shader.SetGlobalFloat("_VamPerfSSS", s.Sss);
            Shader.SetGlobalFloat("_VamPerfRedEdges", s.RedEdges);
            Shader.SetGlobalFloat("_VamPerfTrans", s.Trans);
            Shader.SetGlobalFloat("_VamPerfSpec2", s.Spec2);
            string[] on = SliderStore.Keywords(v);
            foreach (string k in AllKeywords) { if (Array.IndexOf(on, k) >= 0) Shader.EnableKeyword(k); else Shader.DisableKeyword(k); }
            _applied = v;
            _log.LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "skin upgrades ({0}): Sss {1:0.00} RedEdges {2:0.00} Trans {3:0.00} Spec2 {4:0.00} thin {5:0.00} -> keywords [{6}]",
                why, v.Sss, v.RedEdges, v.Trans, v.Spec2, v.Thin, string.Join(",", on)));
        }
    }
}
