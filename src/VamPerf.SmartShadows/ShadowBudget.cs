using System;
using System.Collections.Generic;
using System.Text;
using BepInEx.Logging;
using UnityEngine;

namespace VamPerf.SmartShadows
{
    /// <summary>
    /// Part 2: shadow budget per light. The shadow test showed the cost is the number of shadow-map renders (point =
    /// 6 cube faces, spot = 1, directional = cascades), not their resolution. Every 0.5 s the shadow-casting lights
    /// are ranked by their contribution to the Persons in view (intensity x range falloff x spot cone); the best ones
    /// keep their shadows within the budget (in shadow renders), the others get Light.shadows = None at runtime only.
    /// VaM's stored settings (AdjustLightV2 "shadowsOn") are never touched; what VaM wants is tracked and restored.
    /// Hysteresis: a light keeps its shadow until another one scores 25% higher.
    /// </summary>
    internal sealed class ShadowBudget
    {
        // Wanted = what VaM set; Ours = the light currently carries our value Set (None)
        private sealed class Tracked { public Light L; public LightShadows Wanted, Set; public bool Ours; public float Score; public bool KeepOn; public JSONStorableBool On; public AdjustLightV2 Adj; }
        // VaM's own "Shadows" switch saves light.shadows here when it goes off: while we hold None it would save our None
        private static readonly System.Reflection.FieldInfo SaveType = typeof(AdjustLightV2).GetField("saveShadowType", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        private readonly int _minBudget;
        private readonly bool _logDecisions;
        private readonly ManualLogSource _log;
        private readonly Dictionary<int, Tracked> _lights = new Dictionary<int, Tracked>();
        private float _nextEval, _nextFind;
        private string _lastDecision = "";
        private int _budget;          // current budget in shadow renders; int.MaxValue = all shadows
        private int _used, _nextUpCost; // after Evaluate: renders in use, cost of the best light that is off (0 = none)
        private readonly FrameGovernor _gov;
        private float _fullMean;   // FramePacing.Measure with all shadows (mean ms, or missed % on paced frames), taken at a scene's first step down
        private bool _fullPaced;   // which of the two _fullMean is (never compare ms with %)
        private bool _downBlocked; // stepping down did not lower the cost in this scene (a 4-Person scene: 9.80 ms with and without)

        /// <param name="minBudget">fixed budget, or with adaptive the floor it may step down to</param>
        public ShadowBudget(int minBudget, bool adaptive, float targetMs, bool logDecisions, ManualLogSource log)
        {
            _minBudget = Math.Max(1, minBudget);
            _budget = adaptive ? int.MaxValue : _minBudget;
            _logDecisions = logDecisions;
            _log = log;
            if (adaptive) _gov = new FrameGovernor(targetMs, logDecisions, log);
        }

        public void Tick()
        {
            float now = Time.realtimeSinceStartup;
            var scLoad = SuperController.singleton;
            bool loading = scLoad == null || scLoad.isLoading;
            if (_gov != null)
            {
                // a scene load (and the seconds after it: shader compiles, texture uploads) is not steady-state cost
                if (loading) { _gov.Reset(now + 10f); _budget = int.MaxValue; _fullMean = 0f; _downBlocked = false; }
                else if (now >= _gov.WarmUntil) _gov.Sample();
            }
            if (_gov != null && !loading && now >= _gov.WarmUntil && now >= _gov.NextDecision)
            {
                int step = _gov.Decide(now);
                bool canStep = _budget > _minBudget && _used > 0;
                float measure = FramePacing.Measure(_gov.Paced, _gov.LastMean, _gov.LastMedian);
                if (step < 0 && !_downBlocked && FramePacing.CheckDropNow(_budget != int.MaxValue, _gov.Paced, canStep) && _fullMean > 0f && _fullPaced == _gov.Paced && !FramePacing.Helped(_fullMean, measure))
                {
                    // still too slow, and the dropped shadows did not make frames >= 5% cheaper (paced desktop frames: the median, checked
                    // after the first drop): they were not the cost here, so do not pay with a visible change
                    if (_logDecisions) _log.LogInfo("adaptive: dropping shadows did not lower the cost (" + (_gov.Paced ? "median " + _fullMean.ToString("F2") + " -> " +
                        measure.ToString("F2") + " ms" : "mean " + _fullMean.ToString("F2") + " -> " + measure.ToString("F2") + " ms") + "): all shadows back, no budget until the next scene");
                    _budget = int.MaxValue; _downBlocked = true;
                    _gov.Changed(now, true);
                }
                else if (step < 0 && !_downBlocked && canStep)
                {
                    if (_budget == int.MaxValue || _fullPaced != _gov.Paced) { _fullMean = measure; _fullPaced = _gov.Paced; } // (re-)baseline in the current unit
                    _budget = Math.Max(_minBudget, _used - 1); // drop the light with the lowest value per render
                    _gov.Changed(now, false);
                    if (_logDecisions) _log.LogInfo("adaptive: frame cost high (" + _gov.LastP95.ToString("F2") + " ms p95, mean " + _gov.LastMean.ToString("F2") +
                        (_gov.Paced ? ", median " + _gov.LastMedian.ToString("F2") + " ms at a pace of " + _gov.PacedMs.ToString("F2") : "") + "), budget -> " + _budget);
                }
                else if (step > 0 && _budget != int.MaxValue)
                {
                    _budget = _nextUpCost > 0 ? _used + _nextUpCost : int.MaxValue; // bring back exactly the next light
                    _gov.Changed(now, true);
                    if (_logDecisions) _log.LogInfo("adaptive: headroom (" + _gov.LastP95.ToString("F2") + " ms p95), budget -> " + (_budget == int.MaxValue ? "all" : _budget.ToString()));
                }
            }
            if (now < _nextEval) return;
            _nextEval = now + 0.5f;
            var sc = SuperController.singleton;
            if (sc == null || sc.isLoading) return; // never during a load: lights are being (re)created
            if (now >= _nextFind) { Find(); _nextFind = now + 2f; }
            Evaluate();
        }

        private void Find()
        {
            foreach (var l in UnityEngine.Object.FindObjectsOfType<Light>())
            {
                if (l == null || l.GetComponentInParent<Atom>() == null) continue; // scene lights only (inside atoms)
                int id = l.GetInstanceID();
                if (!_lights.ContainsKey(id)) { var adj = l.GetComponent<AdjustLightV2>(); _lights[id] = new Tracked { L = l, Wanted = l.shadows, Adj = adj, On = adj != null ? adj.GetBoolJSONParam("shadowsOn") : null }; }
            }
            // only destroyed ones: a light that is switched off is not found above, but still carries our value
            var gone = new List<int>();
            foreach (var kv in _lights) if (kv.Value.L == null) gone.Add(kv.Key);
            foreach (var id in gone) _lights.Remove(id);
        }

        private void Evaluate()
        {
            // what VaM wants right now: anything other than the value we set is VaM's
            foreach (var t in _lights.Values)
            {
                if (t.L == null) continue;
                if (t.On != null && !t.On.val)
                {
                    // the user switched this light's shadows off in VaM: never switch them back on; repair what VaM saved
                    if (t.Ours && SaveType != null && (LightShadows)SaveType.GetValue(t.Adj) == LightShadows.None) SaveType.SetValue(t.Adj, t.Wanted);
                    t.Wanted = LightShadows.None; t.Ours = false; continue;
                }
                if (!(t.Ours && t.L.shadows == t.Set)) { t.Wanted = t.L.shadows; t.Ours = false; }
            }

            var cam = EyeCamera();
            var targets = Targets(cam);
            var candidates = new List<Tracked>();
            foreach (var t in _lights.Values)
            {
                if (t.L == null || t.Wanted == LightShadows.None || !t.L.enabled || !t.L.gameObject.activeInHierarchy) continue;
                t.Score = Score(t.L, targets);
                candidates.Add(t);
            }
            // The light with the highest contribution always keeps its shadow. The rest is filled by contribution per
            // shadow render (cheap spots before expensive weak point lights); holders get a 25% bonus (hysteresis).
            Tracked best = null;
            foreach (var t in candidates) if (best == null || t.Score > best.Score) best = t;
            candidates.Sort((a, b) => Density(b).CompareTo(Density(a)));
            int used = best != null ? Cost(best.L) : 0;
            var on = new HashSet<Tracked>();
            if (best != null) on.Add(best);
            foreach (var t in candidates)
            {
                if (t == best) continue;
                int cost = Cost(t.L);
                if (used + cost <= _budget) { on.Add(t); used += cost; }
            }
            _used = used;
            _nextUpCost = 0;
            foreach (var t in candidates) if (!on.Contains(t)) { _nextUpCost = Cost(t.L); break; } // candidates are in value-per-render order
            var sb = new StringBuilder();
            foreach (var t in candidates)
            {
                bool keep = on.Contains(t);
                t.KeepOn = keep;
                var want = keep ? t.Wanted : LightShadows.None;
                if (want != t.Wanted) { if (!t.Ours || t.Set != want) { t.L.shadows = want; t.Set = want; t.Ours = true; } }
                else if (t.Ours) { t.L.shadows = t.Wanted; t.Ours = false; }
                sb.AppendFormat("{0}{1}({2},{3}{4},{5:F2}/{6}) ", keep ? "+" : "-", Name(t.L), t.L.type, t.Wanted,
                    t.Ours ? ">" + t.Set : "", t.Score, Cost(t.L));
            }
            string decision = sb.ToString();
            if (_logDecisions && decision != _lastDecision) _log.LogInfo("shadow budget " + used + "/" + (_budget == int.MaxValue ? "all" : _budget.ToString()) + ": " + decision);
            _lastDecision = decision;
        }

        /// <summary>Give every light back exactly what VaM wants (part switched off / plugin destroyed).</summary>
        public void RestoreAll()
        {
            int n = 0;
            foreach (var t in _lights.Values)
                if (t.L != null && t.Ours) { t.L.shadows = t.Wanted; t.Ours = false; n++; }
            _log.LogInfo("shadow budget: restored " + n + " lights");
        }

        // contribution per shadow render, with the hysteresis bonus for current holders
        private static float Density(Tracked t) => t.Score * (t.KeepOn ? 1.25f : 1f) / Cost(t.L);

        private static int Cost(Light l)
        {
            switch (l.type)
            {
                case LightType.Point: return 6;
                case LightType.Directional: return Math.Max(1, QualitySettings.shadowCascades);
                default: return 1;
            }
        }

        // contribution to the Persons the eye camera can see; no visible Person -> plain intensity (keeps ordering stable)
        internal static float Score(Light l, List<Vector3> targets)
        {
            if (targets.Count == 0) return l.intensity;
            float s = 0f;
            foreach (var p in targets)
            {
                if (l.type == LightType.Directional) { s += l.intensity; continue; }
                Vector3 d = p - l.transform.position;
                float dist = d.magnitude;
                if (dist >= l.range) continue;
                if (l.type == LightType.Spot && Vector3.Angle(l.transform.forward, d) > l.spotAngle * 0.5f) continue;
                float x = dist / l.range;
                float fall = (1f - x * x); fall *= fall;
                s += l.intensity * fall;
            }
            return s;
        }

        // body centres (main controller + 1 m) of Persons inside the eye camera's view
        internal static List<Vector3> Targets(Camera cam)
        {
            var list = new List<Vector3>();
            var sc = SuperController.singleton;
            if (sc == null) return list;
            Plane[] planes = cam != null ? GeometryUtility.CalculateFrustumPlanes(cam) : null;
            foreach (var a in sc.GetAtoms())
            {
                if (a.type != "Person" || !a.on || a.mainController == null) continue;
                Vector3 c = a.mainController.transform.position + Vector3.up;
                if (planes == null || GeometryUtility.TestPlanesAABB(planes, new Bounds(c, new Vector3(1f, 2f, 1f)))) list.Add(c);
            }
            return list;
        }

        // desktop: VaM's monitor camera first (a WindowCamera atom's camera also has stereoTargetEye Both by Unity's default
        // and could be taken for the view); VR: the stereo eye camera
        internal static Camera EyeCamera()
        {
            var sc = SuperController.singleton;
            if (!UnityEngine.XR.XRSettings.enabled && sc != null && sc.MonitorCenterCamera != null && sc.MonitorCenterCamera.isActiveAndEnabled) return sc.MonitorCenterCamera;
            foreach (var c in Camera.allCameras) if (c.enabled && c.stereoEnabled) return c;
            foreach (var c in Camera.allCameras) if (c.enabled && c.stereoTargetEye != StereoTargetEyeMask.None) return c;
            return Camera.main;
        }

        internal static string Name(Light l)
        {
            var a = l.GetComponentInParent<Atom>();
            return a != null ? a.uid : l.name;
        }
    }
}
