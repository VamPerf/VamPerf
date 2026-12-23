using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;

namespace VamPerf.CpuBoost
{
    /// <summary>
    /// CpuBoost, part "PersonSleep" (EXPERIMENT, off). In the 6-Person scene a woman costs ~2.7 ms and a man
    /// ~1.6 ms of main-thread work per frame; beyond the soft body the rest is a fixed PhysX cost per ragdoll that no switch
    /// removes. So a Person nobody can see is put to sleep whole: VaM's runtime-only Atom.tempOff (never saved, nothing in VaM sets it) +
    /// VaM's own SyncOnToggleObjects / SyncRigidbodyInterpolation = what switching the atom off does, without touching its saved "on".
    /// Sleeps only when ALL hold for HoldSeconds: PersonWatch says idle (not possessed / grabbed / hand inside / touching another Person)
    /// and unseen (widened view of every camera drawing Persons, its shadow, no visible mirror), outside the wider wake cone
    /// (WakeViewWiden) and farther than NearMeters from the viewer, no plugin script on it, its body controls still (nothing poses it:
    /// Timeline, VaM's animation, a plugin on another atom). Wakes in the frame the wake cone reaches it, or when it becomes busy, a
    /// control moves, a mirror shows, or a scene loads; after waking its bodies' speeds are limited for SettleSeconds (0.3 -> 3 m/s,
    /// as Stability's PhysicsSettle) so nothing jolts. Every Person is woken on disable, error and exit.
    /// [Test] SleepCycles 'start:count:sleep:awake' forces count sleep / wake cycles on every Person (rules ignored) and logs, per cycle,
    /// how far each body control's body moved and the fastest body after the wake; TestDry = the same measurement without sleeping.
    /// </summary>
    internal sealed class PersonSleep
    {
        public float HoldSeconds = 3f, WakeViewWiden = 2f, NearMeters = 2f, SettleSeconds = 1.5f;
        public string TestCycles = ""; public bool TestDry;
        // plugins: NoPlugins = any plugin keeps the Person awake; SafeList = only plugins named in SafePlugins may run on a sleeping Person;
        // AnyPlugin = plugins never block. Audio plugins (AudioPlugins) and a playing AudioSource ALWAYS keep it awake (its sound must not stop).
        public string PluginRule = "NoPlugins";
        public string SafePlugins = "Glance,Gaze,ColliderEditor,BetterBends,AppearanceSwapper,VUML,VamTimeline";
        public string AudioPlugins = "VAMMoan,LipSync,Moan,Voice,Audio,Sound";

        private sealed class S
        {
            public Atom A; public bool Asleep; public float StillSince = -1f, WokeAt = -1f; public string Why = "";
            public Vector3[] CtlPos; public Quaternion[] CtlRot; public FreeControllerV3[] Ctl;
            public Rigidbody[] Bodies;                 // non-kinematic bodies at sleep time: settled after the wake
            public Rigidbody[] Pose; public Vector3[] PoseAt; public float PeakSpeed; // test: control bodies before the sleep, fastest body after it
        }
        private readonly Dictionary<Atom, S> _s = new Dictionary<Atom, S>();
        private readonly ManualLogSource _log; private readonly PersonWatch _watch;
        private readonly MethodInfo _syncOn, _syncInterp;
        private readonly Plane[] _planes = new Plane[6]; private Camera[] _cams = new Camera[16];
        private readonly GameObject _fixedGo;
        private int _lastVersion = -1;
        public int Sleeping { get; private set; }

        public PersonSleep(ManualLogSource log, PersonWatch watch)
        {
            _log = log; _watch = watch;
            _syncOn = VamPerf.PackageIndex.Compat.Find(log, typeof(Atom), "SyncOnToggleObjects", typeof(void));
            _syncInterp = VamPerf.PackageIndex.Compat.Find(log, typeof(Atom), "SyncRigidbodyInterpolation", typeof(void));
            if (_syncOn == null || _syncInterp == null) throw new System.Exception("VaM's Atom.SyncOnToggleObjects / SyncRigidbodyInterpolation are not as expected");
            _fixedGo = new GameObject("VamPerfPersonSleep"); Object.DontDestroyOnLoad(_fixedGo);
            _fixedGo.AddComponent<Fixed>().Owner = this;   // ParseTest runs at the first Tick: the object initializer sets TestCycles after this constructor
        }

        private sealed class Fixed : MonoBehaviour { public PersonSleep Owner; private void FixedUpdate() { if (Owner != null) Owner.Settle(); } }

        public void Tick(float now)
        {
            if (!_parsed) { _parsed = true; ParseTest(); }
            var sc = SuperController.singleton;
            if (sc == null) return;
            if (sc.isLoading) { if (_s.Count > 0) WakeAll("scene load"); _test = -1; _wasLoading = true; return; }
            if (_cycles > 0) { TestTick(now); return; }
            _watch.Tick(now);
            // every frame: a sleeping Person wakes the moment the wake cone reaches it (a VR head turns faster than PersonWatch's 4 / s)
            int nc = Camera.allCamerasCount;
            if (_cams.Length < nc) _cams = new Camera[nc * 2];
            nc = Camera.GetAllCameras(_cams);
            foreach (var s in _s.Values)
            {
                if (!s.Asleep || s.A == null) continue;
                var w = _watch.Find(s.A);
                if (w == null) { Wake(s, "gone from the scene list"); continue; }
                string by = WideSeen(w, nc, sc);
                if (by != null) Wake(s, "wake cone of " + by);
                else if (Moved(s)) Wake(s, "a control moved");
            }
            if (_watch.Version == _lastVersion) return;
            _lastVersion = _watch.Version;
            Sleeping = 0;
            foreach (var w in _watch.Persons)
            {
                if (w.Atom == null) continue;
                S s;
                if (!_s.TryGetValue(w.Atom, out s)) { s = new S { A = w.Atom }; _s[w.Atom] = s; }
                if (s.Asleep)
                {
                    if (!w.Idle) Wake(s, w.Busy); else if (w.Seen) Wake(s, "in view of " + w.SeenBy);
                    if (s.Asleep) Sleeping++;
                    continue;
                }
                string no = !w.Idle ? w.Busy : w.Seen ? "seen by " + w.SeenBy : WideSeen(w, nc, sc) != null ? "inside the wake cone" : Plugins(w.Atom);
                if (no != null) { s.StillSince = -1f; s.Why = no; continue; }   // the hold starts only once it is eligible
                if (Moved(s) || s.StillSince < 0f) { s.StillSince = now; s.Why = "settling"; continue; }
                if (now - s.StillSince >= HoldSeconds && now - s.WokeAt >= HoldSeconds) { Sleep(s, "idle, unseen, still " + HoldSeconds + " s"); if (s.Asleep) Sleeping++; }
            }
            // gone Persons
            List<Atom> gone = null;
            foreach (var kv in _s) if (kv.Key == null || _watch.Find(kv.Key) == null) (gone ?? (gone = new List<Atom>())).Add(kv.Key);
            if (gone != null) foreach (var a in gone) { if (_s[a].Asleep) Wake(_s[a], "gone"); _s.Remove(a); }
        }

        private string Plugins(Atom a)
        {
            foreach (var s in PersonWatch.Scripts(a))
            {
                if (s == null || !s.enabled) continue;
                string n = s.GetType().Name + " " + (s.storeId ?? "");
                if (Named(n, AudioPlugins)) return "runs an audio plugin (" + s.GetType().Name + ")";
                if (PluginRule == "NoPlugins" || (PluginRule == "SafeList" && !Named(n, SafePlugins))) return "runs a plugin (" + s.GetType().Name + ")";
            }
            foreach (var src in a.GetComponentsInChildren<AudioSource>(false)) if (src != null && src.isPlaying) return "plays sound (" + src.name + ")";
            return null;
        }
        private static bool Named(string n, string words)
        {
            foreach (var w in (words ?? "").Split(',')) if (w.Trim().Length > 0 && n.IndexOf(w.Trim(), System.StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        // test: what VaM's switch takes with it (its onToggleObjects): each plugin script and AudioSource inside or outside, and the plugins' state
        private void Diagnose(string when)
        {
            foreach (var s in _s.Values)
            {
                var a = s.A; if (a == null) continue;
                var tog = a.onToggleObjects ?? new Transform[0];
                var sb = new System.Text.StringBuilder("CpuBoost PersonSleep TEST " + when + " '" + a.uid + "': switch objects [");
                foreach (var t in tog) sb.Append(t != null ? t.name : "?").Append(' ');
                sb.Append("]; plugins:");
                foreach (var p in PersonWatch.Scripts(a))
                    sb.Append(" ").Append(p.GetType().Name).Append(Inside(p.transform, tog) ? "(INSIDE" : "(outside").Append(p.enabled ? ", enabled" : ", disabled").Append(p.isActiveAndEnabled ? ", active)" : ", NOT active)");
                sb.Append("; audio:");
                foreach (var src in a.GetComponentsInChildren<AudioSource>(true)) sb.Append(" ").Append(src.name).Append(Inside(src.transform, tog) ? "(INSIDE)" : "(outside)");
                _log.LogInfo(sb.ToString());
            }
        }
        private static bool Inside(Transform t, Transform[] tog) { foreach (var x in tog) if (x != null && (t == x || t.IsChildOf(x))) return true; return false; }

        // the wider wake cone + a near zone around the viewer
        private string WideSeen(PersonWatch.Info w, int nc, SuperController sc)
        {
            Vector3 eye = sc.centerCameraTarget != null ? sc.centerCameraTarget.transform.position : Vector3.zero;
            if (w.Box.SqrDistance(eye) < NearMeters * NearMeters) return "the viewer (near)";
            for (int i = 0; i < nc; i++)
            {
                var c = _cams[i];
                if (c == null || !c.enabled || !c.gameObject.activeInHierarchy || (c.cullingMask & w.LayerMask) == 0) continue;
                float fov = Mathf.Min(175f, c.fieldOfView * WakeViewWiden);
                var proj = Matrix4x4.Perspective(fov, c.aspect * WakeViewWiden, Mathf.Max(0.01f, c.nearClipPlane), c.farClipPlane);
                GeometryUtility.CalculateFrustumPlanes(proj * c.worldToCameraMatrix, _planes);
                if (GeometryUtility.TestPlanesAABB(_planes, w.Box) || w.Box.Contains(c.transform.position)) return c.name;
            }
            return null;
        }

        // any body control moved > 2 mm or turned > 0.5 deg since the last look (something poses this Person)
        private static bool Moved(S s)
        {
            var fc = s.A.freeControllers;
            if (fc == null) return false;
            if (s.Ctl == null || s.Ctl.Length != fc.Length) { s.Ctl = fc; s.CtlPos = new Vector3[fc.Length]; s.CtlRot = new Quaternion[fc.Length]; Snap(s); return true; }
            bool moved = false;
            for (int i = 0; i < fc.Length; i++)
            {
                var c = fc[i]; if (c == null) continue;
                var t = c.transform;
                if ((t.position - s.CtlPos[i]).sqrMagnitude > 4e-6f || Quaternion.Angle(t.rotation, s.CtlRot[i]) > 0.5f) moved = true;
            }
            if (moved) Snap(s);
            return moved;
        }
        private static void Snap(S s) { if (s.Ctl == null) return; for (int i = 0; i < s.Ctl.Length; i++) if (s.Ctl[i] != null) { s.CtlPos[i] = s.Ctl[i].transform.position; s.CtlRot[i] = s.Ctl[i].transform.rotation; } }

        private void Sleep(S s, string why)
        {
            var list = new List<Rigidbody>();
            foreach (var rb in s.A.GetComponentsInChildren<Rigidbody>(false)) if (rb != null && !rb.isKinematic) list.Add(rb);
            s.Bodies = list.ToArray();
            s.A.tempOff = true;
            _syncOn.Invoke(s.A, null); _syncInterp.Invoke(s.A, null);
            s.Asleep = true; s.Why = why;
            _log.LogInfo("CpuBoost PersonSleep: '" + s.A.uid + "' asleep (" + why + "), " + s.Bodies.Length + " bodies");
        }

        private void Wake(S s, string why)
        {
            if (!s.Asleep) return;
            s.Asleep = false;
            if (s.A != null)
            {
                s.A.tempOff = false;
                _syncOn.Invoke(s.A, null); _syncInterp.Invoke(s.A, null);
                Snap(s);
            }
            s.WokeAt = Time.realtimeSinceStartup; s.StillSince = -1f; s.PeakSpeed = 0f;
            _log.LogInfo("CpuBoost PersonSleep: '" + (s.A != null ? s.A.uid : "?") + "' awake (" + why + ")");
        }

        // after a wake: every body's speed limited, 0.3 -> 3 m/s over SettleSeconds (the test records the fastest body)
        private void Settle()
        {
            float now = Time.realtimeSinceStartup;
            foreach (var s in _s.Values)
            {
                if (s.Asleep || s.WokeAt < 0f || s.Bodies == null) continue;
                float t = now - s.WokeAt;
                bool measuring = _cycles > 0 && t < 3f;
                if (t > SettleSeconds && !measuring) continue;
                float lim = Mathf.Lerp(0.3f, 3f, t / Mathf.Max(0.01f, SettleSeconds));
                foreach (var rb in s.Bodies)
                {
                    if (rb == null || rb.isKinematic) continue;
                    float v = rb.velocity.magnitude;
                    if (measuring && v > s.PeakSpeed) s.PeakSpeed = v;
                    bool clamp = !TestDry && t <= SettleSeconds;   // the dry baseline is measured untouched
                    if (clamp && v > lim) rb.velocity *= lim / v;
                    if (clamp && rb.angularVelocity.magnitude > lim * 10f) rb.angularVelocity = rb.angularVelocity.normalized * lim * 10f;
                }
            }
        }

        // every Person woken even when one wake throws (psnwo: one exception left 3 Persons asleep for the rest of the session)
        public void WakeAll(string why)
        {
            foreach (var s in _s.Values)
                try { Wake(s, why); }
                catch (System.Exception e) { try { if (s.A != null) { s.A.tempOff = false; _syncOn.Invoke(s.A, null); } s.Asleep = false; } catch { } _log.LogWarning("PersonSleep: wake of '" + (s.A != null ? s.A.uid : "?") + "' failed: " + e.Message); }
            Sleeping = 0;
        }

        public void Stop()
        {
            WakeAll("stop");
            _s.Clear();
            if (_fixedGo != null) Object.Destroy(_fixedGo);
        }

        // ---- [Test] SleepCycles: forced cycles on every Person, measured against the pose before each sleep
        private float _start, _sleepS, _awakeS; private int _cycles, _test = -1; private float _loadedAt = -1f; private bool _wasLoading, _parsed;
        private readonly Dictionary<Atom, float[]> _stats = new Dictionary<Atom, float[]>(); // max move, max speed, jumps, cycles
        private void ParseTest()
        {
            var p = (TestCycles ?? "").Split(':');
            if (p.Length != 4) return;
            float.TryParse(p[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _start);
            int.TryParse(p[1], out _cycles);
            float.TryParse(p[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _sleepS);
            float.TryParse(p[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _awakeS);
            if (_cycles > 0) _log.LogInfo("CpuBoost PersonSleep TEST: " + _cycles + " cycles of " + _sleepS + " s asleep / " + _awakeS + " s awake from " + _start + " s after the load" + (TestDry ? " (DRY: measured, never asleep)" : ""));
        }

        private void TestTick(float now)
        {
            var sc = SuperController.singleton;
            bool loading = sc.isLoading;
            if (_wasLoading && !loading) _loadedAt = now;
            _wasLoading = loading;
            if (_loadedAt < 0f || _test >= 2 * _cycles) return;
            float t = now - _loadedAt - _start;
            if (t < 0f) return;
            int step = (int)(t / (_sleepS + _awakeS)) * 2 + ((t % (_sleepS + _awakeS)) < _sleepS ? 0 : 1);
            if (step == _test) return;
            if (step >= 2 * _cycles) { if (_test >= 0 && _test % 2 == 1) Measure(_test / 2); Report(); _test = 2 * _cycles; WakeAll("test end"); Diagnose("after the cycles"); return; }
            if (step % 2 == 0)
            {
                if (_test >= 1) Measure(_test / 2);
                foreach (var a in sc.GetAtoms())
                {
                    if (a == null || a.type != "Person" || !a.on) continue;
                    S s; if (!_s.TryGetValue(a, out s)) { s = new S { A = a }; _s[a] = s; }
                    var pose = new List<Rigidbody>();
                    if (a.freeControllers != null) foreach (var c in a.freeControllers) if (c != null && c.followWhenOffRB != null) pose.Add(c.followWhenOffRB);
                    s.Pose = pose.ToArray(); s.PoseAt = new Vector3[s.Pose.Length];
                    for (int i = 0; i < s.Pose.Length; i++) s.PoseAt[i] = s.Pose[i].position;
                    if (TestDry) { var list = new List<Rigidbody>(); foreach (var rb in a.GetComponentsInChildren<Rigidbody>(false)) if (!rb.isKinematic) list.Add(rb); s.Bodies = list.ToArray(); }
                    else Sleep(s, "test cycle " + (step / 2 + 1));
                }
                if (step == 0) Diagnose(TestDry ? "before (dry)" : "while asleep (cycle 1)");
            }
            else
            {
                foreach (var s in _s.Values) { if (TestDry) { s.WokeAt = now; s.PeakSpeed = 0f; } else Wake(s, "test cycle " + (step / 2 + 1)); }
            }
            _test = step;
        }

        // at the next sleep (awake >= 3 s): how far each control's body is from where it was before this cycle's sleep, fastest body after the wake
        private void Measure(int cycle)
        {
            foreach (var s in _s.Values)
            {
                if (s.A == null || s.Pose == null) continue;
                float move = 0f;
                for (int i = 0; i < s.Pose.Length; i++) if (s.Pose[i] != null) move = Mathf.Max(move, (s.Pose[i].position - s.PoseAt[i]).magnitude);
                float[] st; if (!_stats.TryGetValue(s.A, out st)) _stats[s.A] = st = new float[4];
                bool jump = move > 0.02f || s.PeakSpeed > 3f;
                st[0] = Mathf.Max(st[0], move); st[1] = Mathf.Max(st[1], s.PeakSpeed); if (jump) st[2]++; st[3]++;
                _log.LogInfo("CpuBoost PersonSleep TEST cycle " + (cycle + 1) + " '" + s.A.uid + "': control bodies moved max " + (move * 1000f).ToString("F1") + " mm, fastest body " + s.PeakSpeed.ToString("F2") + " m/s" + (jump ? " JUMP" : ""));
            }
        }

        private void Report()
        {
            var sb = new System.Text.StringBuilder("CpuBoost PersonSleep TEST RESULT" + (TestDry ? " (DRY)" : "") + ":");
            foreach (var kv in _stats)
                sb.Append(" ['").Append(kv.Key != null ? kv.Key.uid : "?").Append("': ").Append((int)kv.Value[3]).Append(" cycles, max move ").Append((kv.Value[0] * 1000f).ToString("F1"))
                  .Append(" mm, max speed ").Append(kv.Value[1].ToString("F2")).Append(" m/s, jumps ").Append((int)kv.Value[2]).Append(']');
            _log.LogInfo(sb.ToString());
        }
    }
}
