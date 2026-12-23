using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BepInEx.Configuration;
using UnityEngine;

namespace VamPerf.Stability
{
    /// <summary>
    /// PhysicsSettle + ExplosionGuard (+ the motion log that measures both). Persons only.
    ///
    /// What VaM does itself (1.22.0.13, SuperController.LoadCo): a "Scene Load" reset flag holds every atom's soft parts
    /// (soft-body joints, auto colliders, cloth and hair simulation: collisions off, joints put back) while the scene is
    /// restored; PhysX runs again as soon as the atoms are restored, and 20 frames later the flag is raised: soft parts
    /// and their colliders switch on at once.
    /// PhysicsSettle: our own flag through the same mechanism (SuperController.ResetSimulation(AsyncFlag) +
    /// Atom.ResetSimulation(AsyncFlag) for atoms created during the load) keeps that state HoldSeconds longer, and from
    /// the end of the load every Person's rigidbodies are limited to a speed that rises from SoftStartSpeed to
    /// SoftFullSpeed over SoftSeconds after the release (then no limit).
    /// ExplosionGuard: every physics step, a Person with a body part above MaxSpeed for two steps in a row (or a
    /// not-a-number velocity) gets Atom.ResetPhysics(fullReset: true, fullResetControls: false) = VaM's own reset
    /// (collisions of that atom off for 5 frames, bodies put back to their controls, controls untouched). VaM's own
    /// corruption check reacts only to not-a-number values, and then also switches the atom's collision off for good.
    /// </summary>
    internal sealed class PhysicsCalm
    {
        private sealed class P
        {
            public Atom A; public Rigidbody[] Rb; public Vector3[] Start; public Rigidbody Hip;
            public Rigidbody[] Live = new Rigidbody[0]; // not kinematic, on a switched-on object (refreshed every second)
            public bool[] Main; // the body parts a control drives (FreeControllerV3.followWhenOffRB): the Person's pose. The other rigidbodies (soft-body joints, auto colliders) are placed by VaM's scripts.
            public readonly ExplosionWatch Watch = new ExplosionWatch();
            public bool ToldGaveUp;
            public float Peak, PeakAt, PeakDisp, LastBusy; // motion window summary
        }

        private readonly bool _settle, _guard, _log;
        private readonly float _hold, _softSeconds, _softStart, _softFull, _angPerSpeed, _maxSpeed, _logSeconds;
        private readonly string _overlap;
        private readonly List<KeyValuePair<float, string>> _kicks = new List<KeyValuePair<float, string>>();
        private readonly Dictionary<Atom, P> _persons = new Dictionary<Atom, P>();
        private readonly HashSet<Atom> _held = new HashSet<Atom>();
        private AsyncFlag _flag;
        private float _releaseAt = -1f, _softT = -1f, _nextScan, _loadedAt = -1f;
        private int _kickNext;
        private bool _afterLoad;
        // motion window
        private System.Text.StringBuilder _csv; // the open motion window's rows, written in one go when it closes (no file handle held)
        private string _csvFile;
        private string _event;
        private float _winT = -1f;
        private int _resetsTotal;

        public bool Holding { get { return _flag != null; } }

        public PhysicsCalm(ConfigFile cfg, bool settle, bool guard, bool motionLog)
        {
            _settle = settle; _guard = guard;
            _hold = cfg.Bind("PhysicsSettle", "HoldSeconds", 0.5f, new ConfigDescription("How long after a scene load the soft parts (soft-body joints, auto colliders, cloth, hair) stay in VaM's reset state, so the bodies come to rest on their controls first.", new AcceptableValueRange<float>(0f, 5f))).Value;
            _softSeconds = cfg.Bind("PhysicsSettle", "SoftSeconds", 1.5f, new ConfigDescription("After the release, body speed is limited for this long (rising from SoftStartSpeed to SoftFullSpeed). 0 = no limit.", new AcceptableValueRange<float>(0f, 10f))).Value;
            _softStart = cfg.Bind("PhysicsSettle", "SoftStartSpeed", 0.3f, new ConfigDescription("Speed limit (m/s) of every body part of a Person during the hold and at the release.", new AcceptableValueRange<float>(0.01f, 10f))).Value;
            _softFull = cfg.Bind("PhysicsSettle", "SoftFullSpeed", 3f, new ConfigDescription("Speed limit (m/s) at the end of SoftSeconds; no limit after that.", new AcceptableValueRange<float>(0.1f, 50f))).Value;
            _angPerSpeed = cfg.Bind("PhysicsSettle", "AngularPerSpeed", 6f, new ConfigDescription("Turn-rate limit in rad/s per m/s of the speed limit.", new AcceptableValueRange<float>(0.5f, 50f))).Value;
            _maxSpeed = cfg.Bind("ExplosionGuard", "MaxSpeed", 25f, new ConfigDescription("A body part faster than this (m/s) for two physics steps in a row counts as an explosion. VaM itself limits a controlled body part to 10 m/s.", new AcceptableValueRange<float>(5f, 200f))).Value;
            _log = motionLog;
            _logSeconds = cfg.Bind("Debug", "MotionLogSeconds", 8f, "Length of each motion log window.").Value;
            _overlap = cfg.Bind("Test", "OverlapAtLoadEnd", "", "Test only: 'PersonA>PersonB' (or 'PersonA/PersonB') = when a load ends, PersonA (controls and body) is put exactly onto PersonB.").Value.Trim();
            foreach (string s in cfg.Bind("Test", "Kick", "", "Test only: 'seconds:atomUid:speed;...' = that many seconds after a load, every body part of that Person gets a random velocity of that size (m/s).").Value.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int c = s.IndexOf(':');
                float t;
                if (c > 0 && float.TryParse(s.Substring(0, c).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out t)) _kicks.Add(new KeyValuePair<float, string>(t, s.Substring(c + 1).Trim()));
            }
        }

        // Test: the first Person is put exactly onto the second (controls and bodies moved by the distance between the hips), as if
        // the scene had been saved with the two inside each other.
        private void Overlap(string spec)
        {
            string[] ab = spec.Split('>', '/');
            P a = null, b = null;
            if (ab.Length == 2) foreach (var p in _persons.Values) { if (p.A.uid == ab[0].Trim()) a = p; else if (p.A.uid == ab[1].Trim()) b = p; }
            if (a == null || b == null || a.Hip == null || b.Hip == null) { StabilityPlugin.Log.LogWarning("test overlap: needs 'PersonA>PersonB', both with a hip: '" + spec + "'"); return; }
            Vector3 d = b.Hip.position - a.Hip.position;
            if (a.A.freeControllers != null) foreach (var fc in a.A.freeControllers) if (fc != null && fc.control != null) fc.control.position += d;
            foreach (var r in a.Rb) if (r != null) r.position += d;
            StabilityPlugin.Log.LogInfo("test overlap " + StabilityPlugin.Stamp() + ": '" + a.A.uid + "' moved by " + StabilityPlugin.F(d.magnitude, "F2") + " m onto '" + b.A.uid + "'");
        }

        public void OnLoadStart(SuperController sc)
        {
            CloseWindow("load start");
            _afterLoad = false; _softT = -1f; _releaseAt = -1f;
            _persons.Clear();
            if (!_settle) return;
            ReleaseAll();
            _flag = new AsyncFlag("VamPerf physics settle");
            sc.ResetSimulation(_flag, true);                     // VaM hands the flag to every atom there is now
            foreach (Atom a in sc.GetAtoms()) if (a != null) _held.Add(a);
            HoldNewAtoms(sc);
        }

        // Atoms created during the load know only VaM's own load flag: give them ours too, before VaM raises its own.
        private void HoldNewAtoms(SuperController sc)
        {
            if (_flag == null) return;
            foreach (Atom a in sc.GetAtoms())
                if (a != null && _held.Add(a)) a.ResetSimulation(_flag);
        }

        public void OnLoadEnd(SuperController sc, float now)
        {
            HoldNewAtoms(sc);
            _releaseAt = now + _hold;
            _loadedAt = now; _kickNext = 0; _afterLoad = true;
            ScanPersons(sc);
            if (_overlap.Length > 0) Overlap(_overlap);
            if (_log) OpenWindow("load");
            if (_flag != null) StabilityPlugin.Log.LogInfo("physics settle " + StabilityPlugin.Stamp() + ": holding " + _held.Count + " atoms for " + StabilityPlugin.F(_hold, "F2") + " s, " + _persons.Count + " Persons limited to " + StabilityPlugin.F(_softStart, "F2") + " m/s");
        }

        public void Update(SuperController sc, bool loading, float now)
        {
            if (loading) { HoldNewAtoms(sc); return; }
            if (_flag != null && _releaseAt >= 0f && now >= _releaseAt)
            {
                _flag.Raise(); _flag = null; _held.Clear();
                _softT = _softSeconds > 0f ? 0f : -1f;
                StabilityPlugin.Log.LogInfo("physics settle " + StabilityPlugin.Stamp() + ": released" + (_softSeconds > 0f ? ", speed limit rising to " + StabilityPlugin.F(_softFull, "F1") + " m/s over " + StabilityPlugin.F(_softSeconds, "F1") + " s" : ""));
            }
            if (now >= _nextScan) { _nextScan = now + 1f; ScanPersons(sc); }
            while (_afterLoad && _kickNext < _kicks.Count && now - _loadedAt >= _kicks[_kickNext].Key) Kick(sc, _kicks[_kickNext++].Value);
        }

        private void ScanPersons(SuperController sc)
        {
            foreach (Atom a in sc.GetAtoms())
            {
                if (a == null || a.type != "Person" || _persons.ContainsKey(a)) continue;
                var rb = a.rigidbodies;
                if (rb == null || rb.Length == 0) continue;
                var p = new P { A = a, Rb = rb, Start = new Vector3[rb.Length], Main = new bool[rb.Length] };
                if (a.freeControllers != null)
                    foreach (var fc in a.freeControllers)
                    {
                        int at = fc != null && fc.followWhenOffRB != null ? Array.IndexOf(rb, fc.followWhenOffRB) : -1;
                        if (at >= 0) p.Main[at] = true;
                    }
                p.Watch.StepsNeeded = 2;
                foreach (var r in rb) if (r != null && r.name == "hip") { p.Hip = r; break; }
                p.Live = Filter(rb);
                _persons[a] = p;
            }
            foreach (var p in _persons.Values) if (p.A != null) p.Live = Filter(p.Rb); // kinematic / switched-off parts change over time
            List<Atom> dead = null;
            foreach (var kv in _persons) if (kv.Key == null) (dead ?? (dead = new List<Atom>())).Add(kv.Key);
            if (dead != null) foreach (var d in dead) _persons.Remove(d);
        }

        private static Rigidbody[] Filter(Rigidbody[] all)
        {
            var live = new List<Rigidbody>(all.Length);
            foreach (var r in all) if (r != null && !r.isKinematic && r.gameObject.activeInHierarchy) live.Add(r);
            return live.ToArray();
        }

        public void FixedUpdate(SuperController sc)
        {
            if (sc == null || _persons.Count == 0) return;
            bool loading = sc.isLoading;
            float limit = -1f;
            if (_settle && !loading)
            {
                if (_flag != null) limit = _softStart;
                else if (_softT >= 0f)
                {
                    limit = SoftStart.Limit(_softT, _softSeconds, _softStart, _softFull);
                    _softT = limit < 0f ? -1f : _softT + Time.fixedDeltaTime;
                }
            }
            bool logging = _csv != null;
            bool guard = _guard && !loading && _flag == null && !sc.IsSimulationResetting();
            if (limit < 0f && !logging && !guard) return;
            float lim2 = limit * limit, angLim = limit * _angPerSpeed, ang2 = angLim * angLim, max2 = _maxSpeed * _maxSpeed;
            float now = Time.time;
            foreach (var p in _persons.Values)
            {
                if (p.A == null || !p.A.on) continue;
                if (limit < 0f && !logging)
                {
                    // guard alone (the normal case): one cheap pass over the live body parts; the careful pass below runs only when
                    // something is above the limit or not a number
                    bool suspect = false;
                    try
                    {
                        Rigidbody[] live = p.Live;
                        for (int i = 0; i < live.Length; i++) { float q = live[i].velocity.sqrMagnitude; if (!(q <= max2)) { suspect = true; break; } }
                    }
                    catch (Exception) { p.Live = Filter(p.Rb); suspect = true; } // a body part was destroyed since the last scan
                    if (!suspect) { p.Watch.Step(now, false, false); continue; }
                }
                float top2 = 0f, sum = 0f, disp2 = 0f;
                int n = 0;
                bool nan = false;
                var rbs = p.Rb;
                for (int i = 0; i < rbs.Length; i++)
                {
                    Rigidbody r = rbs[i];
                    if (r == null || r.isKinematic) continue;
                    Vector3 v = r.velocity;
                    float s2 = v.sqrMagnitude;
                    if (float.IsNaN(s2) || float.IsInfinity(s2)) { if (r.gameObject.activeInHierarchy) nan = true; continue; }
                    if (limit > 0f)
                    {
                        if (s2 > lim2) { v *= limit / Mathf.Sqrt(s2); r.velocity = v; s2 = lim2; }
                        Vector3 w = r.angularVelocity;
                        float w2 = w.sqrMagnitude;
                        if (w2 > ang2) r.angularVelocity = w * (angLim / Mathf.Sqrt(w2));
                    }
                    // a rigidbody on a switched-off object keeps whatever velocity it was given and never moves: not a sign of anything
                    if (s2 > top2 && (s2 <= max2 || r.gameObject.activeInHierarchy)) top2 = s2;
                    if (logging && p.Main[i])
                    {
                        sum += Mathf.Sqrt(s2); n++;
                        float d2 = (r.position - p.Start[i]).sqrMagnitude;
                        if (d2 > disp2) disp2 = d2;
                    }
                }
                if (guard)
                {
                    if (p.Watch.Step(now, top2 > max2, nan))
                    {
                        _resetsTotal++;
                        string why = nan ? "a velocity that is not a number" : "a body part at " + StabilityPlugin.F(Mathf.Sqrt(top2), "F1") + " m/s";
                        StabilityPlugin.Log.LogWarning("explosion guard " + StabilityPlugin.Stamp() + ": '" + p.A.uid + "' had " + why + " -> VaM's physics reset (controls stay), reset " + p.Watch.Resets + " for this Person");
                        StabilityPlugin.Banner("Physics of '" + p.A.uid + "' was reset (it was flying apart).", 4f);
                        p.A.ResetPhysics(true, false);
                        p.ToldGaveUp = false;
                    }
                    else if (p.Watch.GaveUp && !p.ToldGaveUp)
                    {
                        p.ToldGaveUp = true;
                        StabilityPlugin.Log.LogWarning("explosion guard " + StabilityPlugin.Stamp() + ": '" + p.A.uid + "' keeps exploding after " + p.Watch.MaxResets + " resets: left alone for " + StabilityPlugin.F(p.Watch.GiveUpSeconds, "F0") + " s (move it, or switch its collision off)");
                        StabilityPlugin.Banner("'" + p.A.uid + "' keeps flying apart: move it away from what it touches.", 8f);
                    }
                }
                if (logging)
                {
                    float top = Mathf.Sqrt(top2), disp = Mathf.Sqrt(disp2);
                    if (top > p.Peak) { p.Peak = top; p.PeakAt = _winT; }
                    if (disp > p.PeakDisp) p.PeakDisp = disp;
                    if (top > 0.1f) p.LastBusy = _winT;
                    _csv.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0},{1:F3},{2},{3:F3},{4:F3},{5:F4},{6:F4},{7:F2},{8}", _event, _winT, p.A.uid.Replace(',', ';'), top,
                        n > 0 ? sum / n : 0f, disp, p.Hip != null ? (p.Hip.position - p.Start[Array.IndexOf(rbs, p.Hip)]).magnitude : 0f, limit, p.Watch.Resets));
                }
            }
            if (logging)
            {
                _winT += Time.fixedDeltaTime;
                if (_winT >= _logSeconds) CloseWindow("done");
            }
        }

        private void Kick(SuperController sc, string spec)
        {
            int c = spec.LastIndexOf(':');
            float speed;
            if (c <= 0 || !float.TryParse(spec.Substring(c + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out speed)) { StabilityPlugin.Log.LogWarning("test kick: bad value '" + spec + "'"); return; }
            string uid = spec.Substring(0, c);
            ScanPersons(sc);
            foreach (var p in _persons.Values)
            {
                if (p.A == null || p.A.uid != uid) continue;
                if (_log) OpenWindow("kick");
                var rnd = new System.Random(12345);
                int n = 0;
                foreach (var r in p.Rb)
                {
                    if (r == null || r.isKinematic || !r.gameObject.activeInHierarchy) continue;
                    var d = new Vector3((float)rnd.NextDouble() - 0.5f, (float)rnd.NextDouble() - 0.5f, (float)rnd.NextDouble() - 0.5f);
                    if (d.sqrMagnitude < 1e-4f) d = Vector3.up;
                    r.velocity = d.normalized * speed;
                    n++;
                }
                StabilityPlugin.Log.LogInfo("test kick " + StabilityPlugin.Stamp() + ": '" + uid + "' " + n + " body parts at " + StabilityPlugin.F(speed, "F0") + " m/s");
                return;
            }
            StabilityPlugin.Log.LogWarning("test kick: no Person '" + uid + "'");
        }

        private void OpenWindow(string ev)
        {
            CloseWindow("next window");
            try
            {
                string file = Path.Combine(StabilityPlugin.OutDir, "motion_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + "_" + ev + ".csv");
                _csv = new System.Text.StringBuilder(200000); _csvFile = file;
                _csv.AppendLine("event,t,atom,max_speed,mean_speed,max_disp,hip_disp,limit,resets");
            }
            catch (Exception e) { StabilityPlugin.Log.LogWarning("motion log not opened: " + e.Message); _csv = null; return; }
            _event = ev; _winT = 0f;
            foreach (var p in _persons.Values)
            {
                p.Peak = p.PeakAt = p.PeakDisp = 0f; p.LastBusy = -1f;
                for (int i = 0; i < p.Rb.Length; i++) p.Start[i] = p.Rb[i] != null ? p.Rb[i].position : Vector3.zero;
            }
        }

        private void CloseWindow(string why)
        {
            if (_csv == null) return;
            try { File.WriteAllText(_csvFile, _csv.ToString()); } catch (Exception e) { StabilityPlugin.Log.LogWarning("motion log not written: " + e.Message); }
            _csv = null;
            foreach (var p in _persons.Values)
            {
                if (p.A == null) continue;
                StabilityPlugin.Log.LogInfo(string.Format(CultureInfo.InvariantCulture, "motion after {0} ({1:F1} s, {2}): '{3}' peak {4:F2} m/s at {5:F2} s, largest move of a body part {6:F1} cm, last above 0.1 m/s at {7}, resets {8}",
                    _event, _winT, why, p.A.uid, p.Peak, p.PeakAt, p.PeakDisp * 100f, p.LastBusy < 0f ? "never" : p.LastBusy.ToString("F2", CultureInfo.InvariantCulture) + " s", p.Watch.Resets));
            }
        }

        public void Close() { CloseWindow("quit"); ReleaseAll(); }

        public void ReleaseAll()
        {
            if (_flag != null) { _flag.Raise(); _flag = null; }
            _held.Clear();
            _softT = -1f;
        }
    }
}
