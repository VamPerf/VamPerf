using System;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using VamPerf.PackageIndex;

namespace VamPerf.PersonLOD
{
    /// <summary>
    /// Cheaper Persons without changing how they look where it matters. Runtime only: VaM's files, scenes and stored
    /// settings are never changed; everything VaM set comes back when a part is switched off or the plugin is destroyed.
    /// The module is off by default; each part has its own switch and can be changed while VaM runs.
    ///   TightBounds            : real bounding boxes on skin, clothing and hair, so lights that cannot reach a Person
    ///                            skip it (PersonBounds.cs).
    ///   TessellationByDistance : less skin tessellation when the Person is far, identical up close (TessDistance.cs).
    ///   HairLOD                : fewer, thicker hair strands when far; slower hair simulation when the hair is not drawn
    ///                            (HairLod.cs). Off by default until its effect is measured.
    /// </summary>
    [BepInPlugin(Guid, "VamPerf PersonLOD", "1.0.0")]
    public class PersonLodPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.personlod";
        private Harmony _harmony;
        private ConfigEntry<bool> _bounds, _tess, _hair, _smooth;
        private ConfigEntry<float> _smoothFactor, _smoothNear, _smoothFar;
        private ConfigEntry<float> _hairFar, _hairStrands, _hairCurve;
        private ConfigEntry<int> _hairHidden, _hairFarSteps;
        private ConfigEntry<float> _skinMargin, _itemMargin, _near, _far, _force, _logEvery;
        private ConfigEntry<string> _forceSteps;
        private float _nextLog;
        private VamPerf.Shared.ModuleStatus _status;   // hub: BepInEx\VamPerf\status\PersonLOD.json

        private void Awake()
        {
            _status = new VamPerf.Shared.ModuleStatus("PersonLOD", Info.Metadata.Version.ToString());
            if (!Config.Bind("General", "Enabled", false, "Turn PersonLOD on/off (needs a restart of VaM). Off = nothing is patched.").Value)
            {
                Logger.LogInfo("PersonLOD disabled in config.");
                _status.Set(VamPerf.Shared.ModuleStatus.Off, "Switched off in its settings.");
                return;
            }
            _bounds = Config.Bind("Parts", "TightBounds", true,
                "Give each Person's skin, clothing, hair scalps and simulated hair a real bounding box (the Person's bones + a margin) " +
                "instead of VaM's 10-20 km boxes. Lights and shadow maps that cannot reach a Person then skip it. The look does not change.");
            _tess = Config.Bind("Parts", "TessellationByDistance", true,
                "Less skin tessellation when a Person is far from the viewer; untouched (identical to VaM) up to NearMeters.");
            _hair = Config.Bind("Parts", "HairLOD", false,
                "Cheaper simulated hair when it is far from the viewer (fewer, thicker strands) or not drawn at all (slower simulation). " +
                "Off by default: far hair is re-arranged (same fullness, other strands) and the gain is not measured yet.");
            _skinMargin = Config.Bind("TightBounds", "SkinMarginCm", 30f, new ConfigDescription(
                "Margin around the box of the Person's bones for the skin, in cm (x the Person's scale).", new AcceptableValueRange<float>(10f, 200f)));
            _itemMargin = Config.Bind("TightBounds", "ItemMarginCm", 60f, new ConfigDescription(
                "Margin for clothing, hair scalps and simulated hair, in cm. Raise it for very long hair or wide, flowing clothing " +
                "if such an item loses light or disappears at the edge of the view.", new AcceptableValueRange<float>(10f, 500f)));
            _near = Config.Bind("TessellationByDistance", "NearMeters", 1.5f, new ConfigDescription(
                "Up to this distance from the viewer the skin keeps VaM's own tessellation.", new AcceptableValueRange<float>(0f, 20f)));
            _far = Config.Bind("TessellationByDistance", "FarMeters", 4f, new ConfigDescription(
                "From this distance on the skin is drawn without tessellation; in between it goes down smoothly.", new AcceptableValueRange<float>(0.1f, 50f)));
            _hairFar = Config.Bind("HairLOD", "FarMeters", 5f, new ConfigDescription(
                "Hair further than this from the viewer is drawn with the fractions below; nearer hair keeps VaM's own values. One switch " +
                "(a different strand count re-arranges the strands, so a gradual change would make the hair pop while you walk).", new AcceptableValueRange<float>(0.5f, 50f)));
            _hairStrands = Config.Bind("HairLOD", "MinStrandFraction", 0.5f, new ConfigDescription(
                "Far hair keeps this fraction of VaM's strands (hair multiplier); the strands get wider by the same factor, so the hair stays full.", new AcceptableValueRange<float>(0.1f, 1f)));
            _hairCurve = Config.Bind("HairLOD", "MinCurveFraction", 0.5f, new ConfigDescription(
                "Far hair keeps this fraction of VaM's points per strand (curve density).", new AcceptableValueRange<float>(0.1f, 1f)));
            _hairHidden = Config.Bind("HairLOD", "SimStepsHidden", 4, new ConfigDescription(
                "Hair that no camera and no shadow pass draws is simulated only every so-many physics steps (1 = every step). Works only together with TightBounds.", new AcceptableValueRange<int>(1, 16)));
            _hairFarSteps = Config.Bind("HairLOD", "SimStepsFar", 1, new ConfigDescription(
                "Hair beyond FarMeters is simulated only every so-many physics steps (1 = every step; higher values make far hair move in slow motion).", new AcceptableValueRange<int>(1, 8)));
            _smooth = Config.Bind("Parts", "SmoothPlainZones", false,
                "Close-up smoothing of the skin zones VaM does not tessellate (face, head, arms, hands, a male body): this part decides per Person how much, by distance; " +
                "the smoothing itself is drawn by VamPerf SkinShader (its own switch [Skin] SmoothPlainZones must be on too). Off by default.");
            _smoothFactor = Config.Bind("SmoothPlainZones", "Factor", 2.5f, new ConfigDescription(
                "Tessellation factor asked for at close range (1 = none; VaM's own tessellated zones use 3.35).", new AcceptableValueRange<float>(1f, 6f)));
            _smoothNear = Config.Bind("SmoothPlainZones", "NearMeters", 0.5f, new ConfigDescription(
                "Up to this distance from the viewer the full Factor is asked for.", new AcceptableValueRange<float>(0f, 5f)));
            _smoothFar = Config.Bind("SmoothPlainZones", "FarMeters", 1.2f, new ConfigDescription(
                "From this distance on no smoothing is asked for; in between it goes down in steps.", new AcceptableValueRange<float>(0.1f, 10f)));
            _force = Config.Bind("Debug", "ForceDistanceMeters", -1f, "Test: treat every Person as being this far away (negative = real distance).");
            _forceSteps = Config.Bind("Debug", "ForceDistanceSteps", "", "Test: 'seconds:meters+seconds:meters...' = ForceDistanceMeters changed at these seconds after a scene load (a walk-in without moving the camera).");
            _logEvery = Config.Bind("Debug", "LogStateSeconds", 0f, "Log every so many seconds what the parts are doing (0 = off).");
            Config.SettingChanged += (s, a) => Apply();   // every option can be changed while VaM runs

            Compat.Check(Logger);
            TessDistance.Log = Logger; HairLod.Log = Logger; StandDown.Log = Logger;
            StandDown.Words = Config.Bind("StandDown", "SkinScripts", StandDown.Words, "A Person with a plugin whose class or plugin name contains one of these words (comma between them) drives its own skin tessellation: TessellationByDistance and SmoothPlainZones leave that Person alone. SkinMicroDetail and Hunting-Succubus' body smoothers put VaM's tessellated shader on every skin zone and write its tessellation every frame.").Value;
            _harmony = new Harmony(Guid);
            PersonBounds.Status = _status;
            PersonBounds.Install(_harmony, Logger);
            Apply();
            Logger.LogInfo("PersonLOD on: TightBounds " + (_bounds.Value ? "on" : "off") + ", TessellationByDistance " + (_tess.Value ? "on" : "off") + ", HairLOD " + (_hair.Value ? "on" : "off") + ", SmoothPlainZones " + (_smooth.Value ? "on" : "off"));
            _status.Set(VamPerf.Shared.ModuleStatus.Running);
        }

        // config -> the parts; a part that was just switched off gives VaM's values back at once
        private void Apply()
        {
            if (PersonBounds.Failed) return;   // stopped for this session: no setting brings it back, and its status stays "failed"
            bool boundsWas = PersonBounds.On;
            PersonBounds.SkinMarginCm = _skinMargin.Value;
            PersonBounds.ItemMarginCm = _itemMargin.Value;
            PersonBounds.On = _bounds.Value;
            if (boundsWas && !PersonBounds.On) PersonBounds.RestoreAll();
            TessDistance.NearM = _near.Value;
            TessDistance.FarM = Mathf.Max(_far.Value, _near.Value + 0.01f);
            TessDistance.ForceDistanceM = _force.Value;
            bool tessWas = TessDistance.On;
            TessDistance.On = _tess.Value;
            if (tessWas && !TessDistance.On) TessDistance.RestoreAll();
            HairLod.FarM = _hairFar.Value;
            HairLod.MinStrandFraction = _hairStrands.Value;
            HairLod.MinCurveFraction = _hairCurve.Value;
            HairLod.SimStepsHidden = _hairHidden.Value;
            HairLod.SimStepsFar = _hairFarSteps.Value;
            HairLod.ForceDistanceM = _force.Value;
            bool hairWas = HairLod.On;
            HairLod.On = _hair.Value;
            if (hairWas && !HairLod.On) HairLod.RestoreAll();
            SmoothPlain.Factor = _smoothFactor.Value;
            SmoothPlain.NearM = _smoothNear.Value;
            SmoothPlain.FarM = Mathf.Max(_smoothFar.Value, _smoothNear.Value + 0.01f);
            SmoothPlain.ForceDistanceM = _force.Value;
            SmoothPlain.On = _smooth.Value;
            if (!SmoothPlain.On) SmoothPlain.Clear();
            _forcedNow = float.NaN;   // the timed test steps (ForceDistanceSteps) take over again in the next frame
            Report("TightBounds", PersonBounds.On, PersonBounds.SkinHook);
            Report("TessellationByDistance", TessDistance.On, PersonBounds.SkinHook);
            Report("HairLOD", HairLod.On, PersonBounds.HairHook);
            Report("SmoothPlainZones", SmoothPlain.On, PersonBounds.SkinHook, "Drawn by VamPerf SkinShader: its [Skin] SmoothPlainZones must be on too.");
        }

        private void Report(string part, bool on, bool hooked, string note = "")
        {
            if (!on) _status.Part(part, VamPerf.Shared.ModuleStatus.Off);
            else if (hooked) _status.Part(part, VamPerf.Shared.ModuleStatus.Running, note);
            else _status.Part(part, VamPerf.Shared.ModuleStatus.Failed, "VaM's draw method is not as expected in this build: this part does nothing.");
        }

        private float _nextLightNote;
        private string _lightNote = "";

        // TightBounds, known difference (seen in Scene B): Unity draws at most "Pixel Light Count" lights per
        // pixel on an object; ForcePixel lights always, Auto lights only while slots are left. With VaM's 10 km boxes every
        // light of the scene takes a slot on every Person, also lights that cannot reach it; with real boxes those lights
        // drop out and Auto lights near the Person can move up to per-pixel. Say so once per light setup.
        private void LightNote()
        {
            int force = 0, auto = 0;
            foreach (var l in FindObjectsOfType<Light>())
            {
                if (!l.isActiveAndEnabled || l.intensity <= 0f || l.type == LightType.Directional) continue;
                if (l.renderMode == LightRenderMode.ForcePixel) force++;
                else if (l.renderMode == LightRenderMode.Auto) auto++;
            }
            int slots = QualitySettings.pixelLightCount;
            string note = auto > 0 && force + auto > slots ? force + "/" + auto + "/" + slots : "";
            if (note == _lightNote) return;
            _lightNote = note;
            if (note != "")
                Logger.LogInfo("TightBounds note: this scene has " + force + " ForcePixel and " + auto + " Auto point/spot lights, Pixel Light Count is " + slots +
                    ". Lights that cannot reach a Person no longer take its pixel-light slots, so Auto lights near a Person may now be drawn per pixel (brighter, with their shadows) where VaM drew them as vertex lights.");
        }

        // test: the forced distance follows a list of steps timed from the end of the last scene load
        private void ForceSteps()
        {
            string text = _forceSteps.Value ?? "";
            if (text.Trim() == "") return;
            var sc = SuperController.singleton;
            bool loading = sc != null && sc.isLoading;
            if (_wasLoading && !loading) _loadedAt = Time.realtimeSinceStartup;
            _wasLoading = loading;
            if (_loadedAt < 0f || loading) return;
            float t = Time.realtimeSinceStartup - _loadedAt, d = _force.Value, at = -1f;
            foreach (string part in text.Split('+'))
            {
                string[] kv = part.Split(':');
                float sec, m;
                if (kv.Length != 2 || !float.TryParse(kv[0].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out sec) ||
                    !float.TryParse(kv[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out m)) continue;
                if (sec <= t && sec > at) { at = sec; d = m; }
            }
            if (d == _forcedNow) return;
            _forcedNow = d;
            TessDistance.ForceDistanceM = d; HairLod.ForceDistanceM = d; SmoothPlain.ForceDistanceM = d;
            Logger.LogInfo("test: forced distance " + d.ToString("0.00") + " m at " + t.ToString("0.0") + " s after the load");
        }
        private bool _wasLoading; private float _loadedAt = -1f, _forcedNow = float.NaN;

        private void Update()
        {
            if (_harmony == null) return;
            try { ForceSteps(); } catch { }
            if (Time.realtimeSinceStartup >= _nextLightNote)
            {
                _nextLightNote = Time.realtimeSinceStartup + 10f;
                // every 10 s: forget what VaM has destroyed since (scene load, character change), and the light note
                try { PersonBounds.Prune(); TessDistance.Prune(); HairLod.Prune(); SmoothPlain.Prune(); StandDown.Prune(); } catch { }
                if (PersonBounds.On) { try { LightNote(); } catch { } }
            }
            try { SmoothPlain.Publish(); } catch (Exception e) { SmoothPlain.On = false; SmoothPlain.Clear(); Logger.LogWarning("SmoothPlainZones stopped: " + e.Message); _status.Part("SmoothPlainZones", VamPerf.Shared.ModuleStatus.Failed, "Stopped after an error: " + e.Message); }
            if (_logEvery.Value <= 0f || Time.realtimeSinceStartup < _nextLog) return;
            _nextLog = Time.realtimeSinceStartup + _logEvery.Value;
            Logger.LogInfo("state: TightBounds " + (PersonBounds.On ? PersonBounds.State() : "off") + "; TessellationByDistance" + (TessDistance.On ? TessDistance.State() : " off") + "; SmoothPlainZones" + (SmoothPlain.On ? SmoothPlain.State() : " off") + "; HairLOD" + (HairLod.On ? HairLod.State() : " off"));
        }

        private void OnDestroy()
        {
            if (_harmony == null) return;
            try { PersonBounds.On = false; PersonBounds.RestoreAll(); } catch (Exception e) { Logger.LogWarning("restore bounds: " + e.Message); }
            try { TessDistance.On = false; TessDistance.RestoreAll(); } catch (Exception e) { Logger.LogWarning("restore tessellation: " + e.Message); }
            try { HairLod.On = false; HairLod.RestoreAll(); } catch (Exception e) { Logger.LogWarning("restore hair: " + e.Message); }
            try { SmoothPlain.On = false; SmoothPlain.Clear(); } catch { }
            _harmony.UnpatchSelf();
        }
    }
}
