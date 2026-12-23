using System;
using System.Collections.Generic;
using System.Globalization;
using BepInEx.Logging;
using UnityEngine;

namespace VamPerf.SkinShader
{
    /// <summary>
    /// v0.3 dynamic sweat and flush (off by default: both sliders 0). Per Person whose skin is ours, a
    /// SkinLiveModel fed 10 times a second with the body's motion (hip + chest bones); the result x the slider x the zone's
    /// weight goes to _VamPerfLive (x sweat, y flush) on that Person's swapped GPU materials (VaM's runtime copies, never
    /// saved; zeroed when ours is taken off). The shader reads it with plain branches (no keyword, no cost at 0).
    /// </summary>
    internal sealed class SkinLive
    {
        internal struct Zone { public Material M; public Atom A; public string Name; }

        // where it shows, per VaM skin zone: x sweat (face, chest, back, neck most), y flush (cheeks/face, ears, neck, chest)
        private static readonly Dictionary<string, Vector2> Weights = new Dictionary<string, Vector2>
        {
            { "Face", new Vector2(1f, 1f) }, { "Lips", new Vector2(0.6f, 0.5f) }, { "Ears", new Vector2(0.3f, 1f) }, { "Head", new Vector2(0.8f, 0.2f) },
            { "Neck", new Vector2(0.9f, 0.6f) }, { "Shoulders", new Vector2(0.8f, 0.3f) }, { "Torso", new Vector2(1f, 0.5f) }, { "Hips", new Vector2(0.7f, 0f) },
            { "Nipples", new Vector2(1f, 0.5f) }, { "Forearms", new Vector2(0.5f, 0f) }, { "Hands", new Vector2(0.4f, 0f) }, { "Legs", new Vector2(0.5f, 0f) },
            { "Feet", new Vector2(0.3f, 0f) }, { "Genitalia", new Vector2(0.7f, 0.3f) },
        };
        private static readonly int LiveId = Shader.PropertyToID("_VamPerfLive");

        private sealed class Person { public readonly SkinLiveModel M = new SkinLiveModel(); public Transform Hip, Chest; public Vector3 LastHip, LastChest; public bool Have; public float Motion; }
        private readonly Dictionary<Atom, Person> _persons = new Dictionary<Atom, Person>();
        private readonly HashSet<Material> _written = new HashSet<Material>();
        private readonly ManualLogSource _log;
        private float _last = -1f, _nextLog;
        private Dictionary<string, float> _published; // v0.7: what AppDomain "VamPerf.Life.Exertion" holds (null = nothing)
        internal Vector2 Forced = new Vector2(-1f, -1f); // Test.LiveLevels: sweat, flush levels used instead of the model (< 0 = model)

        internal SkinLive(ManualLogSource log) { _log = log; }

        /// <summary>Call every frame; works 10 times a second. sweat / flush = the sliders (0..1), speed = the speed slider.</summary>
        internal void Tick(float now, float sweat, float flush, float speed, List<Zone> zones)
        {
            if (sweat <= 0f && flush <= 0f) { ClearAll(); _last = -1f; return; }
            if (_last >= 0f && now - _last < 0.1f) return;
            float dt = _last < 0f ? 0f : Mathf.Min(now - _last, 1f); // a hitch (scene load, bake) counts as at most 1 s
            if (_last < 0f) _nextLog = now + 2f; // first report once motion has been sampled
            _last = now;
            var seen = new HashSet<Atom>();
            foreach (var z in zones)
            {
                if (z.A == null || seen.Contains(z.A)) continue;
                seen.Add(z.A);
                var p = Get(z.A);
                if (dt > 0f) p.M.Step(dt, p.Motion = Motion(p, dt), speed);
            }
            // v0.7 (shared with LivingCharacter): each Person's exertion (5 s average, 0..1) for breathing and
            // blinking; a new map only when a value moves by more than 0.02 or a Person comes or goes
            var ex = new Dictionary<string, float>();
            // a Person VaM put back in its pool keeps its uid (and its materials): never publish one
            foreach (var a in seen) if (a != null && !a.inPool && !a.destroyed && a.on && !ex.ContainsKey(a.uid)) ex[a.uid] = _persons[a].M.Exertion;
            if (ex.Count == 0) { if (_published != null) { _published = null; AppDomain.CurrentDomain.SetData("VamPerf.Life.Exertion", null); } } // no Person: null, not an empty map
            else if (SkinLiveModel.ExertionChanged(_published, ex)) { _published = ex; AppDomain.CurrentDomain.SetData("VamPerf.Life.Exertion", ex); }
            foreach (var z in zones)
            {
                if (z.M == null || z.A == null) continue;
                Vector2 w;
                if (!Weights.TryGetValue(z.Name, out w)) w = Vector2.zero;
                var m = _persons[z.A].M;
                float s = Forced.x >= 0f ? Forced.x : m.Sweat, f = Forced.y >= 0f ? Forced.y : m.Flush;
                z.M.SetVector(LiveId, new Vector4(s * sweat * w.x, f * flush * w.y, 0f, 0f));
                _written.Add(z.M);
            }
            if (now >= _nextLog)
            {
                _nextLog = now + 10f;
                foreach (var kv in _persons)
                    if (kv.Key != null && seen.Contains(kv.Key))
                        _log.LogInfo(string.Format(CultureInfo.InvariantCulture, "SkinShader live: {0} motion {1:0.000} m/s (hip at {7}), exertion {2:0.00} (minute {3:0.00}), sweat {4:0.00}, flush {5:0.00}{6}",
                            kv.Key.uid, kv.Value.Motion, kv.Value.M.Exertion, kv.Value.M.ExertionLong, kv.Value.M.Sweat, kv.Value.M.Flush, Forced.x >= 0f || Forced.y >= 0f ? " (test: levels forced)" : "",
                            kv.Value.Hip != null ? kv.Value.Hip.name + " " + kv.Value.LastHip.ToString("F4") : "none"));
            }
        }

        private Person Get(Atom a)
        {
            Person p;
            if (_persons.TryGetValue(a, out p) && p.Hip != null) return p;
            if (p == null) { p = new Person(); _persons[a] = p; }
            var cs = a.GetComponentInChildren<DAZCharacterSelector>(true);
            var bones = cs != null ? cs.rootBones : null;
            var hip = bones != null ? bones.GetDAZBone("hip") : null;
            var chest = bones != null ? bones.GetDAZBone("chest") : null;
            p.Hip = hip != null ? hip.transform : (a.mainController != null ? a.mainController.transform : null);
            p.Chest = chest != null ? chest.transform : p.Hip;
            p.Have = false;
            return p;
        }

        // mean speed of hip and chest (m/s); a jump of more than 5 m/s (teleport, scene edit) counts as rest
        private static float Motion(Person p, float dt)
        {
            if (p.Hip == null) return 0f;
            Vector3 h = p.Hip.position, c = p.Chest.position;
            float v = p.Have ? ((h - p.LastHip).magnitude + (c - p.LastChest).magnitude) * 0.5f / dt : 0f;
            p.LastHip = h; p.LastChest = c; p.Have = true;
            return v > 5f ? float.NaN : v;
        }

        /// <summary>Zero what we wrote (ours taken off, a scene load, the sliders at 0) and start every Person afresh.</summary>
        internal void ClearAll()
        {
            if (_published != null) { _published = null; AppDomain.CurrentDomain.SetData("VamPerf.Life.Exertion", null); }
            if (_written.Count == 0 && _persons.Count == 0) return;
            foreach (var m in _written) if (m != null) m.SetVector(LiveId, Vector4.zero);
            _written.Clear();
            _persons.Clear();
        }
    }
}
