using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using VamPerf.PackageIndex;

namespace VamPerf.CpuBoost
{
    /// <summary>
    /// CpuBoost, part "SoftBodyLOD" (physics LOD: the soft body of 2 female Persons = 1.9 ms PhysX + 0.7 ms FixedUpdate,
    /// frame 11.7 -> 8.9 ms with it off). A Person's soft body (breast / glute DAZPhysicsMesh) is switched off through VaM's runtime
    /// switch DAZPhysicsMesh.alternateOn (never saved; VaM resets the soft body when it comes back on: clean return) while the
    /// Person is IDLE and (UNSEEN, for HoldSeconds, or farther than FarMeters when that is > 0); idle / seen / distance = PersonWatch.
    /// It comes back at once when the Person is no longer idle, comes into the widened view, or comes nearer. Freezing the soft body
    /// instead was measured and REJECTED: the mesh explodes when it is released. Self-collision off and fewer solver iterations
    /// gained nothing measurable. Every switch is given back on scene load, disable, error and exit; a mesh the user switched off
    /// with VaM's own "enabled" storable (DAZPhysicsMeshesEnable) stays off.
    /// </summary>
    internal sealed class SoftBodyLod
    {
        public float HoldSeconds = 2f, FarMeters = 0f;
        /// <summary>What a FAR but SEEN idle Person loses: Off = nothing, GlutesOnly = the lower-body soft body only (~60 %
        /// of the soft-body cost; breasts keep their physics), Full = all soft body. Unseen idle Persons always lose all of it. Inert while FarMeters is 0.</summary>
        public string FarLevel = "Off";
        // VaM 1.22 female: BreastPhysicsMesh, LowerPhysicsMesh (glutes), MouthPhysicsMesh
        private static bool IsGlutes(DAZPhysicsMesh m)
        {
            string n = m.name;
            return n.IndexOf("Lower", System.StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("Glute", System.StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private sealed class P
        {
            public DAZPhysicsMesh[] Meshes; public DAZCharacterRun Run; public bool Off; public int Level /* 0 full, 1 glutes off, 2 all off */; public float ReduceSince = -1f; public DAZCharacter Character; public int EmptyWalks;
            public string Key = ""; public readonly List<DAZPhysicsMesh> Ours = new List<DAZPhysicsMesh>();
        }
        private readonly Dictionary<Atom, P> _state = new Dictionary<Atom, P>();
        private readonly Dictionary<DAZPhysicsMesh, DAZPhysicsMeshesEnable> _userSwitch = new Dictionary<DAZPhysicsMesh, DAZPhysicsMeshesEnable>();
        private readonly ManualLogSource _log;
        private readonly PersonWatch _watch;
        private float _nextNote, _nextMeshScan; private bool _changed; private int _scanVersion = -1;
        private readonly HashSet<Atom> _noted = new HashSet<Atom>(); // Persons whose "nothing to switch" was logged
        private readonly List<Atom> _gone = new List<Atom>();
        public int OffNow { get; private set; }
        public int Switches { get; private set; }

        public SoftBodyLod(ManualLogSource log, PersonWatch watch) { _log = log; _watch = watch; }

        private static bool _returning;
        public static void Apply(Harmony h, ManualLogSource log)
        {
            var reset = Compat.Find(log, typeof(PhysicsSimulatorJSONStorable), "ResetSimulation", typeof(void), typeof(AsyncFlag));
            if (reset != null) h.Patch(reset, new HarmonyMethod(typeof(SoftBodyLod).GetMethod(nameof(PreReset), BindingFlags.Static | BindingFlags.NonPublic)));
        }

        // VaM resets the whole atom when a soft body comes back on; its hair and clothes never stopped simulating, so they keep their state
        private static bool PreReset(PhysicsSimulatorJSONStorable __instance) { return !_returning || !(__instance is HairSimControl || __instance is ClothSimControl); }
        private static void TurnOn(DAZPhysicsMesh m) { _returning = ReturnCheck != "VaMReset"; try { m.alternateOn = true; } finally { _returning = false; } }

        /// <summary>[Test] SoftBodyReturnCheck: Count = every return logs how many of the Person's hair / cloth simulators it restarted;
        /// VaMReset = the same with VaM's whole reset left in (the behaviour before the fix, to compare against).</summary>
        public static string ReturnCheck = "Off";
        private static string Restarted(Atom a)
        {
            if (ReturnCheck == "Off" || a == null) return "";
            int hair = 0, hairHit = 0, cloth = 0, clothHit = 0;
            foreach (var s in a.GetComponentsInChildren<HairSimControl>(false)) { hair++; if (s.IsSimulationResetting()) hairHit++; }
            foreach (var s in a.GetComponentsInChildren<ClothSimControl>(false)) { cloth++; if (s.IsSimulationResetting()) clothHit++; }
            return "; restarted with it: hair " + hairHit + " of " + hair + ", clothes " + clothHit + " of " + cloth;
        }

        // the Person's worker may be inside its soft-body step: it would write the offsets back that switching off clears (VaM waits the same way)
        private static void TurnOff(P p, DAZPhysicsMesh m) { if (p.Run != null) p.Run.WaitForRunTask(); m.alternateOn = false; p.Ours.Add(m); }

        /// <summary>Main thread, every frame; acts when PersonWatch updates (4 times a second).</summary>
        public void Tick(float now)
        {
            var sc = SuperController.singleton;
            if (sc == null) return;
            if (sc.isLoading) { if (_state.Count > 0) RestoreAll("scene load"); return; }
            _watch.Tick(now);
            // a Person switched off for being unseen gets its soft body back the frame it comes into view, not at the next 4 Hz update
            // (up to 250 ms of rest-shape body in view)
            if (OffNow > 0)
                foreach (var w in _watch.Persons)
                {
                    P q;
                    if (w.Atom == null || !_state.TryGetValue(w.Atom, out q) || !q.Off || q.Level != 2 || !_watch.InViewNow(w)) continue;
                    int fl = FarLevel == "Full" ? 2 : FarLevel == "GlutesOnly" ? 1 : 0;
                    bool farNow = fl > 0 && FarMeters > 0f && w.Dist > FarMeters * 0.85f;
                    if (farNow && fl == 2) continue;
                    if (farNow) SetLevel(w.Atom, q, 1, "came into view, far (" + w.Dist.ToString("F1") + " m)"); else SetOn(w.Atom, q, "came into view");
                }
            if (_watch.Version == _lastVersion) return;
            _lastVersion = _watch.Version;
            if (_watch.ScanVersion != _scanVersion || now >= _nextMeshScan) { MeshScan(); _scanVersion = _watch.ScanVersion; _nextMeshScan = now + 2f; }
            int off = 0;
            foreach (var w in _watch.Persons)
            {
                P p;
                if (w.Atom == null || !_state.TryGetValue(w.Atom, out p)) continue;
                int farLevel = FarLevel == "Full" ? 2 : FarLevel == "GlutesOnly" ? 1 : 0;
                bool far = farLevel > 0 && FarMeters > 0f && w.Dist > (p.Off ? FarMeters * 0.85f : FarMeters);
                int want = !w.Idle ? 0 : !w.Seen ? 2 : far ? farLevel : 0;
                if (want == 0) { p.ReduceSince = -1f; if (p.Off) SetOn(w.Atom, p, w.Busy ?? (w.Seen && !far ? "in view of " + w.SeenBy : "near")); }
                else if (want < p.Level) { p.ReduceSince = -1f; SetLevel(w.Atom, p, want, "in view of " + w.SeenBy + ", far (" + w.Dist.ToString("F1") + " m)"); } // more physics back at once
                else if (want > p.Level)
                {
                    if (p.ReduceSince < 0f) p.ReduceSince = now;
                    if (now - p.ReduceSince >= HoldSeconds) SetLevel(w.Atom, p, want, !w.Seen ? "unseen" : "far (" + w.Dist.ToString("F1") + " m)");
                }
                else p.ReduceSince = -1f;
                if (p.Off) off++;
                string key = (w.Busy ?? "idle") + "/" + (w.SeenBy ?? "unseen");
                if (key != p.Key) { p.Key = key; _changed = true; }
            }
            OffNow = off;
            // one line when a Person's idle / seen state changes (at most every 5 s): why it does or does not get the LOD
            if (_changed && now >= _nextNote) { _changed = false; _nextNote = now + 5f; _log.LogInfo("CpuBoost SoftBodyLOD:" + Describe()); }
        }
        private int _lastVersion = -1;

        // the physics meshes per Person: walked only for a new Person or character, until the Person is complete (a Person added while it
        // was still being built kept no meshes), when a mesh was destroyed (VaM rebuilds them), and for a Person without any (VaM's men)
        // at most 5 times (re-walking every man every 2 s was part of a ~40 ms hitch with 6 Persons)
        private void MeshScan()
        {
            foreach (var w in _watch.Persons)
            {
                if (w.Atom == null) continue;
                P p;
                if (!_state.TryGetValue(w.Atom, out p)) { p = new P(); _state[w.Atom] = p; }
                var ch = w.Character;
                if (ch != null && ch == p.Character && p.Meshes != null && (p.Meshes.Length > 0 || p.EmptyWalks >= 5) && AllAlive(p.Meshes)) continue;
                if (ch != p.Character) p.EmptyWalks = 0;
                p.Character = ch;
                p.Meshes = w.Atom.GetComponentsInChildren<DAZPhysicsMesh>(true);
                p.Run = w.Atom.GetComponentInChildren<DAZCharacterRun>(true);
                if (p.Meshes.Length == 0) p.EmptyWalks++;
                foreach (var en in w.Atom.GetComponentsInChildren<DAZPhysicsMeshesEnable>(true))
                    if (en.physicsMeshesToControl != null) foreach (var m in en.physicsMeshesToControl) if (m != null) _userSwitch[m] = en;
            }
            _gone.Clear();
            foreach (var kv in _state) if (kv.Key == null || _watch.Find(kv.Key) == null) _gone.Add(kv.Key);
            foreach (var a in _gone) { var p = _state[a]; if (p.Off) SetOn(a, p, "Person gone"); _state.Remove(a); }
        }

        private static bool AllAlive(DAZPhysicsMesh[] meshes) { foreach (var m in meshes) if (m == null) return false; return true; }

        // to level 1 (glutes off) or 2 (all off) from wherever the Person is: what the new level no longer covers comes back, what it adds goes off
        private void SetLevel(Atom a, P p, int level, string why)
        {
            if (!p.Off) { SetOff(a, p, why, level == 1); return; }
            int back = 0, more = 0;
            if (level == 1)
                for (int i = p.Ours.Count - 1; i >= 0; i--)
                {
                    var m = p.Ours[i];
                    if (m == null || IsGlutes(m)) continue;
                    if (!m.alternateOn && UserKeepsOn(m)) { TurnOn(m); back++; }
                    p.Ours.RemoveAt(i);
                }
            else if (p.Meshes != null)
                foreach (var m in p.Meshes)
                    if (m != null && !p.Ours.Contains(m) && DAZPhysicsMesh.globalEnable && m.on && m.alternateOn) { TurnOff(p, m); more++; }
            p.Level = level; Switches++;
            _log.LogInfo("CpuBoost SoftBodyLOD: '" + a.uid + "' " + (level == 1 ? "glutes only off" : "all soft body off") + " (" + why + "), " + back + " mesh(es) back, " + more + " more off" + (back > 0 ? Restarted(a) : ""));
        }

        // false when the user switched this mesh off with VaM's own soft-body switch: it stays off
        private bool UserKeepsOn(DAZPhysicsMesh m)
        {
            DAZPhysicsMeshesEnable en;
            return !(_userSwitch.TryGetValue(m, out en) && en != null && en.enabledJSON != null && !en.enabledJSON.val);
        }

        private void SetOff(Atom a, P p, string why, bool glutesOnly = false)
        {
            p.Ours.Clear();
            if (p.Meshes != null)
                foreach (var m in p.Meshes)
                    if (m != null && DAZPhysicsMesh.globalEnable && m.on && m.alternateOn && (!glutesOnly || IsGlutes(m))) TurnOff(p, m);
            if (p.Ours.Count == 0) // nothing simulating (male, soft physics off in VaM's settings or by the user)
            {
                if (_noted.Add(a))
                {
                    int all = p.Meshes != null ? p.Meshes.Length : 0, dead = 0, off = 0;
                    if (p.Meshes != null) foreach (var m in p.Meshes) { if (m == null) dead++; else if (!m.on || !m.alternateOn) off++; }
                    _log.LogInfo("CpuBoost SoftBodyLOD: '" + a.uid + "' " + why + " but nothing to switch off: " + all + " physics mesh(es), " + dead + " gone, " + off + " not simulating, soft physics " + (DAZPhysicsMesh.globalEnable ? "on" : "off"));
                }
                return;
            }
            p.Off = true; p.Level = glutesOnly ? 1 : 2; Switches++;
            _log.LogInfo("CpuBoost SoftBodyLOD: '" + a.uid + "' " + (glutesOnly ? "glutes" : "soft body") + " off (" + why + "), " + p.Ours.Count + " physics mesh(es)");
        }

        private void SetOn(Atom a, P p, string why)
        {
            int n = 0;
            foreach (var m in p.Ours)
            {
                if (m == null || m.alternateOn) continue; // VaM (or the user) already put it back
                DAZPhysicsMeshesEnable en;
                if (_userSwitch.TryGetValue(m, out en) && en != null && en.enabledJSON != null && !en.enabledJSON.val) continue; // the user switched it off meanwhile: stays off
                TurnOn(m); n++;
            }
            p.Ours.Clear(); p.Off = false; p.Level = 0; p.ReduceSince = -1f; Switches++;
            _log.LogInfo("CpuBoost SoftBodyLOD: '" + (a != null ? a.uid : "?") + "' soft body back (" + why + "), " + n + " physics mesh(es)" + Restarted(a));
        }

        /// <summary>One line per Person: why it keeps full physics or not (diagnostics).</summary>
        public string Describe()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var w in _watch.Persons)
            {
                if (w.Atom == null) continue;
                P p; _state.TryGetValue(w.Atom, out p);
                sb.Append(" ['").Append(w.Atom.uid).Append("': ").Append(w.Busy ?? "idle").Append(", ").Append(w.SeenBy != null ? "seen by " + w.SeenBy : "unseen").Append(", ")
                  .Append(w.Dist.ToString("F1")).Append(" m, box ").Append(w.Core.size.x.ToString("F1")).Append('x').Append(w.Core.size.y.ToString("F1")).Append('x').Append(w.Core.size.z.ToString("F1"))
                  .Append(" at ").Append(w.Core.center.x.ToString("F1")).Append('/').Append(w.Core.center.z.ToString("F1")).Append(", meshes ").Append(p != null && p.Meshes != null ? p.Meshes.Length : 0)
                  .Append(p != null && p.Off ? (p.Level == 1 ? ", GLUTES OFF" : ", OFF") : "").Append(']');
            }
            return sb.ToString();
        }

        public void RestoreAll(string why)
        {
            foreach (var kv in _state) if (kv.Value.Off) SetOn(kv.Key, kv.Value, why);
            _state.Clear(); _userSwitch.Clear(); _noted.Clear(); OffNow = 0; _scanVersion = -1; _lastVersion = -1;
            _watch.Clear();
        }
    }
}
