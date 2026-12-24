using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using BepInEx.Configuration;
using UnityEngine;

namespace VamPerf.Stability
{
    /// <summary>
    /// PreloadPersons (v0.5, the user's "option 2": an opt-in setting, off by default): a few seconds after VaM's START
    /// scene is up, Person atoms are built ahead and handed to VaM's OWN atom pool until it holds Count of them, so the
    /// next scene that needs a new Person takes a ready one instead of building it (measured: building one Person blocks
    /// VaM ~4 s inside AddAtom). Everything goes through VaM's own calls: SuperController.AddAtomByType("Person") builds
    /// it exactly as a scene load does, SuperController.RemoveAtom puts a poolable atom back into VaM's pool
    /// (Atom.PrepareToPutBackInPool = VaM's own reset to a fresh state), and AddAtomByType later takes pooled atoms first.
    /// Because of that last rule all Persons are added FIRST and pooled together afterwards (adding a second one while the
    /// first sits in the pool would only take the first one out again).
    /// ONE attempt per session, and only in the start scene: when the user loads a scene before it began, the part does
    /// nothing in this session; when a load starts while it is at work, it stops, and whatever of its Persons is still in
    /// the scene after that load (a merge load keeps them) is removed then.
    /// The price: VaM freezes ~4 s per Person while it is built (right after the start, on purpose), the built Persons
    /// stand in the start scene with VaM's own "Collision Enabled" switch off for the few seconds until VaM has finished
    /// its own follow-up loading for them (a scene saved in exactly those seconds would contain them), and a pooled Person
    /// keeps its memory until a scene uses it or VaM clears its pool.
    /// The part stops for the session when VaM does not pool the atom and on any exception.
    /// </summary>
    internal sealed class PersonPreload
    {
        private const string Uid = "VamPerfPreload";
        private readonly int _count;
        private readonly float _after, _settle;
        private readonly FieldInfo _poolField;
        private readonly MethodInfo _holdCheck;
        private bool _sawFirstLoad, _startSceneUp, _busy, _done, _abort, _cleanup;
        private float _readySince = -1f;
        private float _idleSince = -1f;
        private int _built;

        public PersonPreload(ConfigFile cfg)
        {
            _count = cfg.Bind("PreloadPersons", "Count", 1, new ConfigDescription("How many Person atoms VaM's pool should hold after VaM's start (each one built: a freeze of about 4 s right after the start, and its memory).", new AcceptableValueRange<int>(1, 4))).Value;
            _after = cfg.Bind("PreloadPersons", "AfterSeconds", 3f, "Seconds after VaM's start scene is ready before the Persons are built ahead.").Value;
            _settle = cfg.Bind("PreloadPersons", "SettleSeconds", 2f, "The Persons built ahead stay in the start scene (with their collisions off) at least this long, and until VaM's own follow-up loading for them has finished, before they go into VaM's pool.").Value;
            const BindingFlags f = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            _poolField = typeof(SuperController).GetField("typeToAtomPool", f);
            _holdCheck = typeof(SuperController).GetMethod("CheckHoldLoad", f, null, Type.EmptyTypes, null);
            if (_poolField == null || _holdCheck == null) throw new Exception("VaM's atom pool is not as expected");
        }

        private int Pooled(SuperController sc)
        {
            var pool = _poolField.GetValue(sc) as Dictionary<string, List<Atom>>;
            List<Atom> list;
            int n = 0;
            if (pool != null && pool.TryGetValue("Person", out list)) foreach (var a in list) if (a != null && a.inPool) n++;
            return n;
        }

        private static bool Ours(Atom a)
        {
            return a != null && a.type == "Person" && a.uid != null && a.uid.StartsWith(Uid, StringComparison.Ordinal);
        }

        public void Update(SuperController sc, bool loading, MonoBehaviour host)
        {
            if (loading && !_startSceneUp) { _sawFirstLoad = true; _idleSince = -1f; return; }   // VaM's own start scene is loading
            if (loading)
            {
                // a load: before our start = not in this session; during our work = stop (the coroutine sees the flag)
                if (!_done)
                {
                    if (_busy)
                    {
                        // (VaM's reset when it pools an atom sets the switch back too: Atom.Restore without the value = its default)
                        if (!_abort) foreach (var a in sc.GetAtoms()) if (Ours(a)) { try { a.collisionEnabled = true; } catch { } }
                        _abort = true;
                    }
                    else Finish("a scene was loaded before the Persons were built ahead: nothing is built in this session");
                }
                _idleSince = -1f;
                return;
            }
            if (_cleanup && !_busy)
            {
                // after the load that interrupted us: a merge load keeps the old scene's atoms, so ours may still be there
                _cleanup = false;
                int removed = 0;
                foreach (var a in new List<Atom>(sc.GetAtoms()))
                    if (Ours(a)) { try { a.collisionEnabled = true; sc.RemoveAtom(a); removed++; } catch (Exception e) { StabilityPlugin.Log.LogWarning("person preload: could not remove " + a.uid + ": " + e.Message); } }
                if (removed > 0) StabilityPlugin.Log.LogInfo("person preload: " + removed + " Person(s) built ahead were still in the scene after the load: removed");
            }
            if (_done || _busy) return;
            if (!_startSceneUp)
            {
                // the start scene is up when its load has come and gone (VaM's asset manager is ready a moment BEFORE that
                // load begins); should VaM ever start without a load, a minute of readiness counts as well
                if (!sc.assetManagerReady) return;
                if (_readySince < 0f) _readySince = Time.realtimeSinceStartup;
                if (_sawFirstLoad || Time.realtimeSinceStartup - _readySince > 60f) _startSceneUp = true; else return;
            }
            float now = Time.realtimeSinceStartup;
            if (_idleSince < 0f) { _idleSince = now; return; }
            if (now - _idleSince < _after) return;
            int pooled = Pooled(sc);
            if (pooled >= _count) { Finish(string.Format(CultureInfo.InvariantCulture, "VaM's pool already holds {0} Person(s): nothing to build", pooled)); return; }
            _busy = true;
            host.StartCoroutine(BuildAll(sc, _count));
        }

        private IEnumerator BuildAll(SuperController sc, int want)
        {
            var inv = CultureInfo.InvariantCulture;
            var made = new List<Atom>();
            var sw = Stopwatch.StartNew();
            double buildMs = 0.0;
            // 1. add as many Persons as the pool should hold: VaM hands out its pooled ones first (cheap), then builds new ones
            for (int i = 0; i < want; i++)
            {
                if (_abort || sc.isLoading) break;
                var before = new HashSet<Atom>(sc.GetAtoms());
                IEnumerator add = null;
                double t0 = sw.Elapsed.TotalMilliseconds;
                try { add = sc.AddAtomByType("Person", Uid); }
                catch (Exception e) { Fail("AddAtomByType: " + e.Message); _abort = true; break; }
                yield return sc.StartCoroutine(add);
                Atom a = null;
                foreach (var x in sc.GetAtoms()) if (Ours(x) && !before.Contains(x)) { a = x; break; }
                if (a == null) { if (!sc.isLoading) Fail("VaM added no Person"); _abort = true; break; }
                made.Add(a);
                double ms = sw.Elapsed.TotalMilliseconds - t0;
                if (ms > 500.0) { _built++; buildMs += ms; }
                if (!a.isPoolable) { Fail("VaM does not pool Person atoms (isPoolable is off)"); _abort = true; break; }
                // VaM's own "Collision Enabled" switch off: it must not push the scene's Persons around while it stands
                // there. It stays switched on and active: switching an atom off in the middle of its own follow-up loading
                // could leave one of VaM's "hold the load" flags up for ever.
                try { a.collisionEnabled = false; } catch { }
                yield return null;
            }
            // 2. wait until VaM's own follow-up loading for them is done
            float until = Time.realtimeSinceStartup + _settle, limit = Time.realtimeSinceStartup + 30f;
            while (!_abort && !sc.isLoading && (Time.realtimeSinceStartup < until || (Hold(sc) && Time.realtimeSinceStartup < limit))) yield return null;
            if (_abort || sc.isLoading)
            {
                // a load took over: VaM removes the old scene's atoms itself (they land in its pool); what a merge load
                // leaves is removed after that load
                _cleanup = true; _busy = false;
                if (!_done) Finish("a scene load started while Persons were being built ahead: stopped for this session");
                yield break;
            }
            // 3. all of them into VaM's pool
            int inPool = 0;
            foreach (var a in made)
            {
                if (a == null) continue;
                try { a.collisionEnabled = true; sc.RemoveAtom(a); if (a.inPool) inPool++; }
                catch (Exception e) { Fail("RemoveAtom: " + e.Message); _busy = false; yield break; }
            }
            _busy = false;
            if (inPool < made.Count) { Fail("only " + inPool + " of " + made.Count + " Persons arrived in VaM's pool"); yield break; }
            Finish(string.Format(inv, "{0} Person(s) built ahead in {1:F0} ms (VaM blocked that long), in VaM's pool {2:F1} s after the start of the work; the pool now holds {3} Person(s) for the next scene",
                _built, buildMs, sw.Elapsed.TotalSeconds, Pooled(sc)));
        }

        private bool Hold(SuperController sc)
        {
            try { return (bool)_holdCheck.Invoke(sc, null); } catch { return false; }
        }

        private void Finish(string what)
        {
            if (_done) return;
            _done = true;
            StabilityPlugin.Log.LogInfo("person preload " + DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + ": " + what);
        }

        private void Fail(string why)
        {
            if (!_done) { StabilityPlugin.Log.LogWarning("person preload: " + why + ": the part is off for this session"); StabilityPlugin.Report("PreloadPersons", VamPerf.Shared.ModuleStatus.Failed, "Off for this session: " + why); }
            _done = true;
        }

        /// <summary>The module stops: nothing of ours stays behind in the scene.</summary>
        public void Close(SuperController sc)
        {
            _abort = true; _done = true;
            if (sc == null || sc.isLoading) return;
            try { foreach (var a in new List<Atom>(sc.GetAtoms())) if (Ours(a)) { a.collisionEnabled = true; sc.RemoveAtom(a); } } catch { }
        }
    }
}
