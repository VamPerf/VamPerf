using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace VamPerf.CpuBoost
{
    /// <summary>
    /// Static-atom freeze (CpuBoost round 2). In Play mode, an atom that is not a Person and has not moved for a while
    /// gets its FreeControllerV3 and MotionAnimationControl components switched off: for a still controller in state
    /// On / On their Update only copies values that did not change (and allocates a List per frame in VaM's
    /// CheckResumeSimulation), their FixedUpdate only clamps a kinematic body's zero velocity. The Atom component and
    /// every other script (plugins, lights, triggers, UI) keep running. Woken in the same frame check when anything moves
    /// the control (Transform.hasChanged), when it is grabbed / selected / highlighted, when its state is no longer On / Lock
    /// (a trigger or plugin linked it, let it follow, switched it off), before VaM resets its physics,
    /// at a load and when VaM leaves Play mode (edit mode draws the controls' handles from that Update).
    /// shortcut: another plugin that clears Transform.hasChanged itself could hide a move of a frozen atom; nothing in
    /// VaM uses the flag.
    /// </summary>
    internal sealed class StaticAtoms
    {
        private sealed class Frozen
        {
            public Atom Atom;
            public FreeControllerV3[] Fcv;
            public bool On;
            public List<Behaviour> Off = new List<Behaviour>();
        }

        private static StaticAtoms _inst;
        private static readonly AccessTools.FieldRef<Atom, List<AsyncFlag>> AtomFlags =
            AccessTools.FieldRefAccess<Atom, List<AsyncFlag>>("waitResumeSimulationFlags");
        private static readonly AccessTools.FieldRef<PhysicsSimulatorJSONStorable, List<AsyncFlag>> SimFlags =
            AccessTools.FieldRefAccess<PhysicsSimulatorJSONStorable, List<AsyncFlag>>("waitResumeSimulationFlags");

        private readonly ManualLogSource _log;
        private readonly float _stillSeconds;
        private readonly Dictionary<Atom, Frozen> _frozen = new Dictionary<Atom, Frozen>();
        private readonly List<Frozen> _list = new List<Frozen>();
        private readonly Dictionary<Atom, float> _stillSince = new Dictionary<Atom, float>();
        private float _nextScan, _nextLog, _quietUntil;
        private int _thawed, _froze;
        private bool _saidEdit, _reported;
        private int _scans;

        public StaticAtoms(ManualLogSource log, float stillSeconds) { _log = log; _stillSeconds = stillSeconds; _inst = this; }

        public void Apply(Harmony h)
        {
            h.Patch(AccessTools.Method(typeof(Atom), "ResetSimulation", new[] { typeof(AsyncFlag) }),
                prefix: new HarmonyMethod(typeof(StaticAtoms), nameof(ResetPrefix)));
        }

        private static void ResetPrefix(Atom __instance)
        {
            var s = _inst;
            if (s == null) return;
            Frozen f;
            if (s._frozen.TryGetValue(__instance, out f)) s.Thaw(f, "physics reset");
            s._stillSince.Remove(__instance);
        }

        public void Tick(float now)
        {
            var sc = SuperController.singleton;
            if (sc == null) return;
            if (sc.isLoading || sc.gameMode != SuperController.GameMode.Play)
            {
                if (_list.Count > 0) ThawAll();
                if (!sc.isLoading && !_saidEdit) { _saidEdit = true; _log.LogInfo("StaticAtoms: waiting for Play mode (VaM is in " + sc.gameMode + " mode)"); }
                _stillSince.Clear();
                _quietUntil = now + 3f;
                return;
            }

            if (TestMoveAt > 0f) TestMove(now);

            // every frame: wake whatever moved or is being handled
            for (int i = _list.Count - 1; i >= 0; i--)
            {
                var f = _list[i];
                if (f.Atom == null) { _list.RemoveAt(i); continue; }
                if (f.Atom.on != f.On) { Thaw(f, f.Atom.on ? "switched on" : "switched off"); continue; }
                foreach (var c in f.Fcv)
                {
                    if (c == null || c.control == null || c.control.hasChanged || c.isGrabbing || c.selected || c.highlighted || StateMoves(c))
                    { Thaw(f, c == null || c.control == null ? "controller gone" : c.isGrabbing ? "grabbed" : c.selected ? "selected" : c.highlighted ? "highlighted" : StateMoves(c) ? State(c) : "moved"); break; }
                }
            }

            if (now >= _nextLog)
            {
                if (_nextLog > 0f) _log.LogInfo("StaticAtoms: " + _list.Count + " atom(s) frozen; last 10 s froze " + _froze + ", woke " + _thawed);
                _froze = _thawed = 0;
                _nextLog = now + 10f;
            }
            if (now < _nextScan || now < _quietUntil) return;
            _nextScan = now + 1f;

            bool report = !_reported && _scans++ == 12;
            var why = report ? new Dictionary<string, int>() : null;
            var example = report ? new Dictionary<string, string>() : null;
            foreach (var a in sc.GetAtoms())
            {
                if (a == null) continue;
                Frozen fr;
                bool frozen = _frozen.TryGetValue(a, out fr);
                string no = Candidate(a, frozen);
                if (frozen) { if (no != null) Thaw(fr, no); continue; }
                if (no == null)
                {
                    bool moved = false;
                    foreach (var c in a.freeControllers) if (c.control.hasChanged) { moved = true; c.control.hasChanged = false; }
                    float since;
                    if (moved || !_stillSince.TryGetValue(a, out since)) { _stillSince[a] = now; no = "moving"; }
                    else if (now - since >= _stillSeconds) Freeze(a);
                }
                else _stillSince.Remove(a);
                if (report && no != null)
                {
                    string k = a.type + ": " + no;
                    int n; why.TryGetValue(k, out n); why[k] = n + 1;
                    if (!example.ContainsKey(k)) example[k] = a.uid;
                }
            }
            if (report)
            {
                _reported = true;
                var sb = new System.Text.StringBuilder("StaticAtoms: " + _list.Count + " frozen; kept awake:");
                foreach (var kv in why) sb.Append(" [" + kv.Key + " x" + kv.Value + ", e.g. '" + example[kv.Key] + "']");
                _log.LogInfo(sb.ToString());
            }
        }

        // On / Lock: nothing but the control moves it (Lock = not at all)
        private static bool StateMoves(FreeControllerV3 c)
        {
            var ps = c.currentPositionState; var rs = c.currentRotationState;
            return (ps != FreeControllerV3.PositionState.On && ps != FreeControllerV3.PositionState.Lock) || (rs != FreeControllerV3.RotationState.On && rs != FreeControllerV3.RotationState.Lock);
        }
        private static string State(FreeControllerV3 c) { return "state " + c.currentPositionState + "/" + c.currentRotationState; }

        /// <summary>null = may freeze (or stay frozen), else why not.</summary>
        private static string Candidate(Atom a, bool frozen)
        {
            if (a.type == "Person" || a.type == "CoreControl") return "type";
            if (!a.isActiveAndEnabled) return "inactive"; // switched-off atoms (on = false) still run their controllers: frozen too, woken when switched on
            var fl = AtomFlags(a);
            if (fl != null && fl.Count > 0) return "physics reset";
            var fcv = a.freeControllers;
            if (fcv == null || fcv.Length == 0) return "no controller";
            foreach (var c in fcv)
            {
                if (c == null || c.control == null || (!frozen && !c.enabled)) return "controller off";
                if (StateMoves(c)) return State(c);
                if (c.isGrabbing || c.selected || c.highlighted) return "handled";
                var rb = c.followWhenOffRB;
                if (rb != null && !rb.isKinematic) return "physics body";
                var sf = SimFlags(c);
                if (sf != null && sf.Count > 0) return "physics reset";
            }
            return null;
        }

        private void Freeze(Atom a)
        {
            var f = new Frozen { Atom = a, Fcv = a.freeControllers, On = a.on };
            foreach (var c in f.Fcv) { c.control.hasChanged = false; c.enabled = false; f.Off.Add(c); }
            var macs = a.motionAnimationControls;
            if (macs != null) foreach (var m in macs) if (m != null && m.enabled) { m.enabled = false; f.Off.Add(m); }
            _frozen[a] = f;
            _list.Add(f);
            _stillSince.Remove(a);
            _froze++;
            if (TestMoveAt > 0f && f.Fcv.Length > 0 && f.Fcv[0].control != null) _frozenAt[a] = f.Fcv[0].control.position;
            if (_firstFreeze == 0f) _firstFreeze = Time.realtimeSinceStartup;
        }

        private void Thaw(Frozen f, string why = null)
        {
            if (why != null) LogWake(f, why);
            if (f.Atom != null) _frozenAt.Remove(f.Atom);
            foreach (var b in f.Off) if (b != null && !b.enabled) b.enabled = true;
            if (f.Atom != null) _frozen.Remove(f.Atom);
            _list.Remove(f);
            _thawed++;
        }

        private void ThawAll()
        {
            for (int i = _list.Count - 1; i >= 0; i--) Thaw(_list[i]);
            _frozen.Clear();
        }

        // ---- [Test] StaticAtomsMoveAfterSeconds (function runs only): seconds after the first freeze, then, with logs ----
        //   A: a frozen atom with something drawn (a CustomUnityAsset first) moved 30 cm up through its control, as Timeline moves atoms;
        //      10 frames later: awake? drawn object moved? 3 s later moved back, logged the same way
        //   B: another frozen atom selected through VaM (as a hand or mouse picks it), 2 frames later: awake?
        //   C: a frozen switched-off atom switched on (as a scene trigger does), 2 frames later: awake? 3 s later off again
        //   and while the test is on, every second: any frozen atom whose control moved without waking it = an ERROR (a missed wake)
        public float TestMoveAt;
        private int _testStep, _testFrame, _wakeLogs; private Atom _testAtom; private Renderer _testR; private Vector3 _testC0; private float _testT, _firstFreeze, _nextVerify;
        private readonly Dictionary<Atom, Vector3> _frozenAt = new Dictionary<Atom, Vector3>();

        private void LogWake(Frozen f, string why)
        {
            if (TestMoveAt <= 0f && _testStep == 0 || _wakeLogs >= 40 || f.Atom == null) return;
            _wakeLogs++;
            _log.LogInfo("StaticAtoms wake: '" + f.Atom.uid + "' (" + f.Atom.type + "): " + why);
        }

        private Frozen PickFrozen(bool wantOn, bool wantDrawn, Atom not)
        {
            Frozen best = null;
            foreach (var f in _list)
            {
                if (f.Atom == null || f.Atom == not || f.Atom.on != wantOn || f.Fcv.Length == 0) continue;
                if (wantDrawn)
                {
                    Renderer rr = null;
                    foreach (var r in f.Atom.GetComponentsInChildren<Renderer>(false)) if (r.enabled && (r is MeshRenderer || r is SkinnedMeshRenderer)) { rr = r; break; }
                    if (rr == null) continue;
                    if (best == null || f.Atom.type == "CustomUnityAsset" && best.Atom.type != "CustomUnityAsset") { best = f; _testR = rr; }
                }
                else return f;
            }
            return best;
        }

        private string Awake(Atom a) { return _frozen.ContainsKey(a) ? "STILL FROZEN" : "awake"; }

        private void TestMove(float now)
        {
            if (now >= _nextVerify && _testStep > 0)
            {
                _nextVerify = now + 1f;
                foreach (var f in _list)
                {
                    Vector3 p0;
                    if (f.Atom == null || f.Fcv.Length == 0 || f.Fcv[0].control == null || !_frozenAt.TryGetValue(f.Atom, out p0)) continue;
                    if ((f.Fcv[0].control.position - p0).sqrMagnitude > 1e-8f) _log.LogError("StaticAtoms test: '" + f.Atom.uid + "' MOVED WHILE FROZEN (a missed wake)");
                }
            }
            switch (_testStep)
            {
                case 0:
                    if (_firstFreeze <= 0f || now < _firstFreeze + TestMoveAt || _list.Count == 0) return;
                    _testR = null;
                    var a = PickFrozen(true, true, null);
                    if (a == null) { _log.LogInfo("StaticAtoms test A: no frozen atom with a drawn renderer"); _testStep = 4; return; }
                    _testAtom = a.Atom; _testC0 = _testR.bounds.center;
                    a.Fcv[0].control.position += Vector3.up * 0.3f;
                    _testStep = 1; _testFrame = Time.frameCount; _testT = now;
                    _log.LogInfo("StaticAtoms test A: moved frozen '" + _testAtom.uid + "' (" + _testAtom.type + ") 30 cm up through its control");
                    return;
                case 1:
                case 3:
                    if (Time.frameCount < _testFrame + 10) return;
                    var d = _testR != null ? _testR.bounds.center - _testC0 : Vector3.zero;
                    _log.LogInfo("StaticAtoms test A: 10 frames later '" + _testAtom.uid + "' " + Awake(_testAtom) + ", drawn object moved " + d.y.ToString("0.000") + " m up (expected " + (_testStep == 1 ? "0.300" : "0.000") + ")");
                    _testStep++;
                    return;
                case 2:
                    if (now < _testT + 3f) return;
                    _testAtom.freeControllers[0].control.position -= Vector3.up * 0.3f;
                    _testStep = 3; _testFrame = Time.frameCount;
                    return;
                case 4:
                    var b = PickFrozen(true, false, _testAtom);
                    if (b == null) { _log.LogInfo("StaticAtoms test B: no other frozen atom"); _testStep = 6; return; }
                    _testAtom = b.Atom;
                    SuperController.singleton.SelectController(b.Fcv[0], false, true, true, false);
                    _log.LogInfo("StaticAtoms test B: selected frozen '" + _testAtom.uid + "' (" + _testAtom.type + ") through VaM");
                    _testStep = 5; _testFrame = Time.frameCount;
                    return;
                case 5:
                    if (Time.frameCount < _testFrame + 2) return;
                    _log.LogInfo("StaticAtoms test B: 2 frames later '" + _testAtom.uid + "' " + Awake(_testAtom) + " (VaM mode " + SuperController.singleton.gameMode + ")");
                    SuperController.singleton.ClearSelection();
                    _testStep = 6; _testT = now;
                    return;
                case 6:
                    if (now < _testT + 4f) return;
                    var c = PickFrozen(false, false, null);
                    if (c == null) { _log.LogInfo("StaticAtoms test C: no frozen switched-off atom"); _testStep = 9; return; }
                    _testAtom = c.Atom;
                    _testAtom.SetOn(true);
                    _log.LogInfo("StaticAtoms test C: switched on frozen '" + _testAtom.uid + "' (" + _testAtom.type + ")");
                    _testStep = 7; _testFrame = Time.frameCount; _testT = now;
                    return;
                case 7:
                    if (Time.frameCount < _testFrame + 2) return;
                    _log.LogInfo("StaticAtoms test C: 2 frames later '" + _testAtom.uid + "' " + Awake(_testAtom));
                    _testStep = 8;
                    return;
                case 8:
                    if (now < _testT + 3f) return;
                    _testAtom.SetOn(false);
                    _log.LogInfo("StaticAtoms test C: switched '" + _testAtom.uid + "' off again");
                    _testStep = 9;
                    return;
                case 9:
                    _log.LogInfo("StaticAtoms test: done; missed-wake check keeps running");
                    _testStep = 10;
                    return;
            }
        }
        public void Stop() { ThawAll(); _stillSince.Clear(); if (_inst == this) _inst = null; }
    }
}
