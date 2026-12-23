using System;
using System.Collections.Generic;
using System.Globalization;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace VamPerf.SmartPhysics
{
    /// <summary>
    /// SmartPhysics (v0.2 tasks 10 + 11, off by default). Persons only; runtime only, nothing VaM saves is changed.
    /// - AutoFreeze: a Person out of view (its 2 x 2.6 x 2 m box outside the eye camera's frustum, widened by Margin) and not
    ///   held by the user (VaM's grab freeze / selection) for UnseenSeconds gets VaM's own runtime freeze (Atom.tempFreezePhysics,
    ///   never saved); back as soon as the widened box touches the view or the user grabs it. VaM uses the same flag for its
    ///   "isolate" feature: whenever any atom carries a freeze we did not set, AutoFreeze lets go of all of its own and waits.
    /// - PhysicsLOD: a Person farther than FarMeters from the eye camera (or out of view) and not held gets FarIterations solver
    ///   iterations on its rigidbodies (each rigidbody's own value is kept and restored when it comes near again).
    /// </summary>
    [BepInPlugin(Guid, "VamPerf SmartPhysics", "0.9.2")]
    public class SmartPhysicsPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.smartphysics";
        private sealed class P { public Atom A; public float UnseenSince = -1f; public bool Frozen, Lod; public readonly Dictionary<Rigidbody, int> Iter = new Dictionary<Rigidbody, int>(); }
        private readonly Dictionary<Atom, P> _persons = new Dictionary<Atom, P>();
        private bool _freeze, _lod, _wasLoading = true, _on = true;
        private float _unseenSec, _margin, _far, _next, _loadedAt;
        private int _farIter, _stepNext;
        private readonly List<KeyValuePair<float, bool>> _steps = new List<KeyValuePair<float, bool>>();
        private string[] _forceAway = new string[0];
        private string _last = "";

        private void Awake()
        {
            if (!Config.Bind("General", "Enabled", false, "Turn SmartPhysics on/off (off by default).").Value) { Logger.LogInfo("SmartPhysics disabled in config."); return; }
            _freeze = Config.Bind("Parts", "AutoFreeze", false, "Freeze the physics of Persons that are out of view and not held (VaM's own runtime freeze, never saved).").Value;
            _lod = Config.Bind("Parts", "PhysicsLOD", false, "Fewer solver iterations for far or unseen Persons that are not held.").Value;
            _unseenSec = Config.Bind("AutoFreeze", "UnseenSeconds", 3f, "Seconds out of view before a Person is frozen.").Value;
            _margin = Config.Bind("AutoFreeze", "MarginMeters", 1f, "The Person's box is widened by this much for the view test, so it unfreezes before it shows.").Value;
            _far = Config.Bind("PhysicsLOD", "FarMeters", 5f, "Distance from the eye camera beyond which a Person counts as far.").Value;
            _farIter = Config.Bind("PhysicsLOD", "FarIterations", 3, new ConfigDescription("Solver iterations for far Persons' rigidbodies (Unity's default 6; VaM's own values are restored when near).", new AcceptableValueRange<int>(1, 20))).Value;
            foreach (var s in Config.Bind("Test", "Steps", "", "Test only: on/off at seconds after a load, e.g. 20:on;40:off (starts off when set).").Value.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int c = s.IndexOf(':');
                if (c > 0 && float.TryParse(s.Substring(0, c).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float t)) _steps.Add(new KeyValuePair<float, bool>(t, s.Substring(c + 1).Trim().ToLowerInvariant() != "off"));
            }
            _forceAway = Config.Bind("Test", "TreatAsAway", "", "Test only: atom uids (comma list) treated as out of view and far, so a test scene with everyone in view can exercise both parts.").Value.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (_steps.Count > 0) _on = false;
            Logger.LogInfo("SmartPhysics on: AutoFreeze " + _freeze + ", PhysicsLOD " + _lod + " (far " + _far + " m -> " + _farIter + " iterations)");
        }

        private void Update()
        {
            if (!_freeze && !_lod) return;
            var sc = SuperController.singleton;
            if (sc == null || sc.isLoading) { if (!_wasLoading) ReleaseAll("scene load"); _wasLoading = true; return; }
            float now = Time.realtimeSinceStartup;
            if (_wasLoading) { _wasLoading = false; _loadedAt = now; _stepNext = 0; _persons.Clear(); if (_steps.Count > 0) _on = false; }
            while (_stepNext < _steps.Count && now - _loadedAt >= _steps[_stepNext].Key)
            {
                _on = _steps[_stepNext++].Value;
                Logger.LogInfo("smart physics test step " + DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + ": " + (_on ? "on" : "off"));
                if (!_on) ReleaseAll("test step off");
                _next = 0f;
            }
            if (!_on || now < _next) return;
            _next = now + 0.25f;
            var cam = EyeCamera();
            if (cam == null) return;
            Plane[] planes = GeometryUtility.CalculateFrustumPlanes(cam);
            bool foreignFreeze = false;
            foreach (var a in sc.GetAtoms())
            {
                if (a == null) continue;
                P mine;
                bool ours = _persons.TryGetValue(a, out mine) && mine.Frozen;
                if (a.tempFreezePhysics && !ours) foreignFreeze = true; // VaM's isolate feature (or another plugin) uses it
                if (a.type != "Person" || !a.on || a.mainController == null) continue;
                if (mine == null) _persons[a] = mine = new P { A = a };
            }
            var sb = new System.Text.StringBuilder();
            foreach (var p in _persons.Values)
            {
                if (p.A == null) continue;
                Vector3 c = p.A.mainController.transform.position + Vector3.up;
                bool away = Array.IndexOf(_forceAway, p.A.uid) >= 0;
                bool seen = !away && GeometryUtility.TestPlanesAABB(planes, new Bounds(c, new Vector3(2f, 2.6f, 2f) + 2f * _margin * Vector3.one));
                bool held = p.A.grabFreezePhysics || sc.GetSelectedAtom() == p.A;
                if (seen || held) p.UnseenSince = -1f; else if (p.UnseenSince < 0f) p.UnseenSince = now;
                bool freeze = _freeze && !foreignFreeze && p.UnseenSince >= 0f && now - p.UnseenSince >= _unseenSec;
                // VaM froze atoms itself (isolate): hand ours over without touching the flag, so its freeze stays
                if (foreignFreeze && p.Frozen) p.Frozen = false;
                else if (freeze != p.Frozen)
                {
                    if (freeze) { if (!p.A.tempFreezePhysics) { p.A.tempFreezePhysics = true; p.Frozen = true; } }
                    else { if (p.A.tempFreezePhysics) p.A.tempFreezePhysics = false; p.Frozen = false; }
                }
                bool far = away || !seen || (cam.transform.position - c).magnitude > _far;
                bool lod = _lod && far && !held;
                if (lod != p.Lod) SetLod(p, lod);
                if (p.Frozen || p.Lod) sb.Append(p.A.uid).Append(p.Frozen ? " frozen" : "").Append(p.Lod ? " lod" : "").Append("; ");
            }
            string d = sb.ToString();
            if (d != _last) { Logger.LogInfo("smart physics: " + (d.Length > 0 ? d : "all Persons at full physics") + (foreignFreeze ? " (VaM freeze in use: AutoFreeze paused)" : "")); _last = d; }
        }

        private void SetLod(P p, bool on)
        {
            var rbs = p.A.rigidbodies;
            if (on)
            {
                if (rbs != null) foreach (var rb in rbs) if (rb != null) { p.Iter[rb] = rb.solverIterations; if (rb.solverIterations > _farIter) rb.solverIterations = _farIter; }
            }
            else
            {
                foreach (var kv in p.Iter) if (kv.Key != null) kv.Key.solverIterations = kv.Value;
                p.Iter.Clear();
            }
            p.Lod = on;
        }

        private void ReleaseAll(string why)
        {
            int n = 0;
            foreach (var p in _persons.Values)
            {
                if (p.A == null) continue;
                if (p.Frozen) { if (p.A.tempFreezePhysics) p.A.tempFreezePhysics = false; p.Frozen = false; n++; }
                if (p.Lod) { SetLod(p, false); n++; }
                p.UnseenSince = -1f;
            }
            if (n > 0) Logger.LogInfo("smart physics: released " + n + " (" + why + ")");
            _last = "";
        }

        // desktop: VaM's monitor camera first (any other camera, e.g. a WindowCamera atom, also has stereoTargetEye Both by
        // Unity's default and would be taken for the view); VR: the stereo eye camera
        private static Camera EyeCamera()
        {
            var sc = SuperController.singleton;
            if (!UnityEngine.XR.XRSettings.enabled && sc != null && sc.MonitorCenterCamera != null && sc.MonitorCenterCamera.isActiveAndEnabled) return sc.MonitorCenterCamera;
            foreach (var c in Camera.allCameras) if (c.enabled && c.stereoEnabled) return c;
            return Camera.main;
        }

        private void OnDestroy() { ReleaseAll("plugin removed"); }
    }
}
