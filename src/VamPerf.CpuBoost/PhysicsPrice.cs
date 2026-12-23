using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace VamPerf.CpuBoost
{
    /// <summary>
    /// TEST ONLY ([Test] PhysicsPriceTargets, e.g. "female,male"): what each physics component of one Person costs, for the 4 -> 6
    /// Persons question. StartSeconds after a load, for each target Person in turn: windows of StepSeconds, every other one "base",
    /// the others with ONE component switched off at runtime and put back at the window's end (nothing saved): all soft body
    /// (DAZPhysicsMesh.alternateOn, VaM's own runtime switch), each soft-body mesh alone, the auto colliders (AutoCollider.on, as
    /// GiveMeFPS' "disable advanced colliders"), every contact of the Person (Rigidbody.detectCollisions), solver iterations halved.
    /// Each window is logged with its time since the load ("PhysicsPrice window ..."); the profiler's phases csv (t_s = since the
    /// load) gives physics / FixedUpdate per step for each window.
    /// </summary>
    internal sealed class PhysicsPrice
    {
        private sealed class Step { public string Label; public Func<Action> Apply; }

        private readonly ManualLogSource _log;
        private readonly string[] _targets;
        private readonly float _start, _len;
        private readonly List<Step> _steps = new List<Step>();
        private bool _wasLoading = true, _done;
        private float _loadEnd = -1f, _next;
        private int _target = -1, _step = -1;
        private Action _undo;

        public PhysicsPrice(ManualLogSource log, string targets, float startSeconds, float stepSeconds)
        { _log = log; _targets = targets.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries); _start = startSeconds; _len = stepSeconds; }

        public void Tick(float now)
        {
            var sc = SuperController.singleton;
            if (sc == null || _done) return;
            if (sc.isLoading) { Undo(); _wasLoading = true; return; }
            if (_wasLoading) { _wasLoading = false; _loadEnd = now; _target = -1; _step = -1; _next = now + _start; return; }
            if (now < _next) return;
            Undo();
            _step++;
            if (_target < 0 || _step >= _steps.Count)
            {
                if (++_target >= _targets.Length) { _done = true; _log.LogInfo("PhysicsPrice: done"); return; }
                Atom a = Pick(sc, _targets[_target].Trim());
                if (a == null) { _log.LogWarning("PhysicsPrice: no Person for '" + _targets[_target] + "'"); _next = now; _step = int.MaxValue - 1; return; }
                Build(a);
                _step = 0;
            }
            var s = _steps[_step];
            if (s.Apply != null) _undo = s.Apply();
            _log.LogInfo("PhysicsPrice window " + (now - _loadEnd).ToString("0.0") + " s .. " + (now - _loadEnd + _len).ToString("0.0") + " s: " + s.Label);
            _next = now + _len;
        }

        private static Atom Pick(SuperController sc, string what)
        {
            foreach (var a in sc.GetAtoms())
            {
                if (a == null || a.type != "Person" || !a.on) continue;
                if (a.uid == what) return a;
                var sel = a.GetComponentInChildren<DAZCharacterSelector>(true);
                if (sel == null) continue;
                if (what == "female" && sel.gender == DAZCharacterSelector.Gender.Female && a.GetComponentsInChildren<DAZPhysicsMesh>(false).Length > 0) return a;
                if (what == "male" && sel.gender == DAZCharacterSelector.Gender.Male) return a;
            }
            return null;
        }

        private void Build(Atom a)
        {
            _steps.Clear();
            string who = "'" + a.uid + "'";
            var meshes = new List<DAZPhysicsMesh>(a.GetComponentsInChildren<DAZPhysicsMesh>(false));
            var autos = a.GetComponentsInChildren<AutoCollider>(true);
            var rbs = a.GetComponentsInChildren<Rigidbody>(false);
            int sim = 0; foreach (var r in rbs) if (!r.isKinematic) sim++;
            _log.LogInfo("PhysicsPrice target " + who + ": " + meshes.Count + " soft-body meshes, " + autos.Length + " auto colliders, " + rbs.Length + " active rigidbodies (" + sim + " simulated)");
            Base(who);
            if (meshes.Count > 0)
            {
                _steps.Add(new Step { Label = who + " soft body off (" + meshes.Count + " meshes)", Apply = () => SoftOff(meshes) });
                Base(who);
                foreach (var m in meshes)
                {
                    var one = new List<DAZPhysicsMesh> { m };
                    _steps.Add(new Step { Label = who + " soft body '" + m.name + "' off", Apply = () => SoftOff(one) });
                    Base(who);
                }
            }
            _steps.Add(new Step { Label = who + " auto colliders off (" + autos.Length + ")", Apply = () => AutosOff(autos) });
            Base(who);
            _steps.Add(new Step { Label = who + " contacts off (" + rbs.Length + " rigidbodies)", Apply = () => ContactsOff(a) });
            Base(who);
            _steps.Add(new Step { Label = who + " solver iterations halved", Apply = () => IterHalf(a) });
            Base(who);
        }

        private void Base(string who) { _steps.Add(new Step { Label = who + " base" }); }

        private static Action SoftOff(List<DAZPhysicsMesh> ms)
        {
            var was = new List<KeyValuePair<DAZPhysicsMesh, bool>>();
            foreach (var m in ms) if (m != null) { was.Add(new KeyValuePair<DAZPhysicsMesh, bool>(m, m.alternateOn)); m.alternateOn = false; }
            return () => { foreach (var kv in was) if (kv.Key != null) kv.Key.alternateOn = kv.Value; };
        }

        private static Action AutosOff(AutoCollider[] autos)
        {
            var was = new List<KeyValuePair<AutoCollider, bool>>();
            foreach (var c in autos) if (c != null) { was.Add(new KeyValuePair<AutoCollider, bool>(c, c.on)); c.on = false; }
            return () => { foreach (var kv in was) if (kv.Key != null) kv.Key.on = kv.Value; };
        }

        private static Action ContactsOff(Atom a)
        {
            var was = new List<Rigidbody>();
            foreach (var r in a.GetComponentsInChildren<Rigidbody>(false)) if (r.detectCollisions) { r.detectCollisions = false; was.Add(r); }
            return () => { foreach (var r in was) if (r != null) r.detectCollisions = true; };
        }

        private static Action IterHalf(Atom a)
        {
            var was = new List<KeyValuePair<Rigidbody, int>>();
            foreach (var r in a.GetComponentsInChildren<Rigidbody>(false)) { was.Add(new KeyValuePair<Rigidbody, int>(r, r.solverIterations)); r.solverIterations = Math.Max(1, r.solverIterations / 2); }
            return () => { foreach (var kv in was) if (kv.Key != null) kv.Key.solverIterations = kv.Value; };
        }

        private void Undo()
        {
            if (_undo == null) return;
            try { _undo(); } catch (Exception e) { _log.LogWarning("PhysicsPrice: putting back failed: " + e.Message); }
            _undo = null;
        }

        public void Stop() { Undo(); }
    }
}
