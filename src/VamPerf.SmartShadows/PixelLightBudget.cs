using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BepInEx.Logging;
using UnityEngine;

namespace VamPerf.SmartShadows
{
    /// <summary>
    /// Part "PixelLightBudget" (v0.2 task 5). VaM makes its scene lights ForcePixel, so every light that reaches a Person runs
    /// a full per-pixel pass (with shadow sampling) over it. Here, per Person in view, only the MaxPixelLightsPerPerson lights
    /// with the highest contribution at that Person (intensity x range falloff x spot cone, ShadowBudget.Score; holders get a
    /// 25% bonus against flicker) stay as VaM set them; any other light that reaches a Person becomes ForceVertex at runtime
    /// (lit per vertex / SH, no shadow). Lights that reach no Person and directional lights are never touched. VaM's stored
    /// settings are never changed; RestoreAll gives every light back the render mode VaM wants. A light's render mode is global,
    /// so a demoted light is per-vertex for everything it lights (also the floor near the Person).
    /// </summary>
    internal sealed class PixelLightBudget
    {
        private sealed class Tracked { public Light L; public AdjustLightV2 Vam; public LightRenderMode Wanted; public bool Ours, Kept; }

        private readonly int _max;
        private readonly bool _logDecisions;
        private readonly ManualLogSource _log;
        private readonly Dictionary<int, Tracked> _lights = new Dictionary<int, Tracked>();
        private readonly List<KeyValuePair<float, bool>> _steps; // test: on/off at seconds after a load
        private float _next, _nextFind, _loadedAt;
        private int _stepNext;
        private bool _wasLoading = true, _active = true;
        private string _last = "";

        public PixelLightBudget(int maxPerPerson, bool logDecisions, ManualLogSource log, string testSteps)
        {
            _max = Mathf.Max(1, maxPerPerson);
            _logDecisions = logDecisions;
            _log = log;
            _steps = new List<KeyValuePair<float, bool>>();
            foreach (var s in (testSteps ?? "").Split(';'))
            {
                int c = s.IndexOf(':');
                if (c > 0 && float.TryParse(s.Substring(0, c).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float t))
                    _steps.Add(new KeyValuePair<float, bool>(t, s.Substring(c + 1).Trim().ToLowerInvariant() != "off"));
            }
            if (_steps.Count > 0) _active = false; // a test starts with VaM's lighting and switches by its steps
        }

        public void Tick()
        {
            float now = Time.realtimeSinceStartup;
            var sc = SuperController.singleton;
            if (sc == null || sc.isLoading) { _wasLoading = true; return; } // never during a load: lights are being (re)created
            if (_wasLoading) { _wasLoading = false; _loadedAt = now; _stepNext = 0; if (_steps.Count > 0) _active = false; }
            while (_stepNext < _steps.Count && now - _loadedAt >= _steps[_stepNext].Key)
            {
                _active = _steps[_stepNext++].Value;
                _log.LogInfo("pixel light budget test step " + System.DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + ": " + (_active ? "on" : "off"));
                _next = 0f;
            }
            if (now < _next) return;
            _next = now + 0.5f;
            if (now >= _nextFind) { Find(); _nextFind = now + 2f; }
            foreach (var t in _lights.Values) // what VaM wants right now: anything other than our ForceVertex is VaM's
            {
                if (t.L == null) continue;
                if (!(t.Ours && t.L.renderMode == LightRenderMode.ForceVertex)) { t.Wanted = t.L.renderMode; t.Ours = false; }
                else if (VamSetting(t) == "ForceVertex") { t.Wanted = LightRenderMode.ForceVertex; t.Ours = false; } // the user chose per-vertex meanwhile
            }

            var targets = _active ? ShadowBudget.Targets(ShadowBudget.EyeCamera()) : new List<Vector3>();
            var pixel = new List<Tracked>();
            foreach (var t in _lights.Values)
                if (t.L != null && t.L.enabled && t.L.gameObject.activeInHierarchy && t.L.type != LightType.Directional && t.Wanted != LightRenderMode.ForceVertex) pixel.Add(t);
            var keep = new HashSet<Tracked>();
            var reaches = new HashSet<Tracked>();
            foreach (var p in targets)
            {
                var one = new List<Vector3> { p };
                var scored = new List<KeyValuePair<float, Tracked>>();
                foreach (var t in pixel) { float s = ShadowBudget.Score(t.L, one); if (s > 0f) { reaches.Add(t); scored.Add(new KeyValuePair<float, Tracked>(s * (t.Kept ? 1.25f : 1f), t)); } }
                scored.Sort((a, b) => b.Key.CompareTo(a.Key));
                for (int i = 0; i < scored.Count && i < _max; i++) keep.Add(scored[i].Value);
            }
            var sb = new StringBuilder();
            foreach (var t in _lights.Values)
            {
                if (t.L == null) continue;
                bool demote = reaches.Contains(t) && !keep.Contains(t);
                t.Kept = keep.Contains(t);
                if (demote) { if (!t.Ours) { t.L.renderMode = LightRenderMode.ForceVertex; t.Ours = true; } }
                else if (t.Ours) { t.L.renderMode = t.Wanted; t.Ours = false; }
                if (reaches.Contains(t)) sb.Append(t.Kept ? '+' : '-').Append(ShadowBudget.Name(t.L)).Append(' ');
            }
            string d = sb.ToString();
            if (_logDecisions && d != _last) _log.LogInfo("pixel light budget (max " + _max + " per Person, " + targets.Count + " Person(s) in view): " + (d.Length > 0 ? d : "no change"));
            _last = d;
        }

        private void Find()
        {
            foreach (var l in Object.FindObjectsOfType<Light>())
            {
                if (l == null || l.GetComponentInParent<Atom>() == null) continue; // scene lights only (inside atoms)
                int id = l.GetInstanceID();
                if (!_lights.ContainsKey(id)) _lights[id] = new Tracked { L = l, Wanted = l.renderMode, Vam = l.GetComponentInParent<AdjustLightV2>() };
            }
            // only destroyed ones: a light that is switched off is not found above, but still carries our value
            var gone = new List<int>();
            foreach (var kv in _lights) if (kv.Value.L == null) gone.Add(kv.Key);
            foreach (var id in gone) _lights.Remove(id);
        }

        // VaM's own "Render Mode" setting of the light (what the scene saves); null when the light is not VaM's
        private static string VamSetting(Tracked t)
        {
            if (t.Vam == null) return null;
            var j = t.Vam.GetStringChooserJSONParam("renderType");
            return j != null ? j.val : null;
        }

        /// <summary>Give every light back the render mode VaM wants (part off / plugin destroyed).</summary>
        public void RestoreAll()
        {
            int n = 0;
            foreach (var t in _lights.Values) if (t.L != null && t.Ours) { t.L.renderMode = t.Wanted; t.Ours = false; n++; }
            _log.LogInfo("pixel light budget: restored " + n + " lights");
        }
    }
}
