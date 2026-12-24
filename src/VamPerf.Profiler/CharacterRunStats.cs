using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// FastSkin phase 1: per-frame CPU breakdown of every Person from VaM's own timing fields on DAZCharacterRun
    /// (MAIN_* = main thread, THREAD_* = VaM's character worker thread, UPDATE/FIXED/LATE_time = per Unity phase).
    /// Reads public fields only (typed accessors, no patches, no allocations per frame). Samples a fixed window
    /// after a scene finished loading and writes per field: mean and p95 over all frames, and the mean over the
    /// slowest 5% of frames (= what is high when the frame is slow). FIXED values are the last physics step of
    /// the frame; physics steps per frame are counted separately.
    /// </summary>
    internal static class CharacterRunStats
    {
        private static readonly string[] FieldNames =
        {
            "UPDATE_time", "FIXED_time", "LATE_time",
            "MAIN_updateThreadWaitTime", "MAIN_fixedThreadWaitTime", "MAIN_finishTime", "MAIN_prepTime",
            "MAIN_autoColliderFinishTime", "MAIN_skinPrepTime", "MAIN_skinFinishTime", "MAIN_skinDrawTime",
            "MAIN_physicsMeshPrepTime", "MAIN_physicsMeshFixedUpdateTime", "MAIN_physicsMeshFinishTime",
            "MAIN_setAnchorFromVertexFinishTime", "MAIN_morphPrepTime", "MAIN_morphFinishTime", "MAIN_bonePrepTime",
            "MAIN_otherPrepTime",
            "THREAD_time", "THREAD_morphTime1", "THREAD_morphTime2", "THREAD_morphTime3", "THREAD_mergeTime",
            "THREAD_skinPostTime", "THREAD_skinTime", "THREAD_postSkinMorphTime", "THREAD_autoColliderUpdateSizeTime",
            "THREAD_autoColliderUpdateAnchorsTime", "THREAD_setAnchorFromVertexUpdateTime",
            "THREAD_physicsMeshUpdateTargetsTime", "THREAD_physicsMeshMorphTime", "THREAD_boneUpdateTime",
        };

        public static float StartAfter = -1f, Length = 30f; // StartAfter < 0 = off

        private static List<AccessTools.FieldRef<DAZCharacterRun, float>> _fields;
        private static List<string> _names;
        private static DAZCharacterRun[] _runs = new DAZCharacterRun[0];
        private static float _start = -1f, _end, _planned, _findAt;
        private static readonly List<float> FrameMs = new List<float>(8192);
        private static readonly List<int> PhysicsSteps = new List<int>(8192);
        private static List<float>[] _values; // [field] -> per frame, summed over all Persons
        private static int _fixedThisFrame;
        // CpuBoost / FastSkin: the worker stages per Person (which Person limits the frame at 240 Hz)
        private static readonly string[] PerPersonNames = { "THREAD_time", "THREAD_skinTime", "THREAD_skinPostTime", "THREAD_morphTime1", "THREAD_mergeTime", "MAIN_updateThreadWaitTime", "MAIN_fixedThreadWaitTime" };
        private static readonly Dictionary<DAZCharacterRun, List<float>[]> PerPerson = new Dictionary<DAZCharacterRun, List<float>[]>();

        public static void OnSceneLoaded()
        {
            if (StartAfter < 0) return;
            if (_fields == null)
            {
                _fields = new List<AccessTools.FieldRef<DAZCharacterRun, float>>();
                _names = new List<string>();
                foreach (var n in FieldNames)
                {
                    var f = AccessTools.Field(typeof(DAZCharacterRun), n);
                    if (f == null || f.FieldType != typeof(float)) { Log("field not found: " + n); continue; }
                    _fields.Add(AccessTools.FieldRefAccess<DAZCharacterRun, float>(n));
                    _names.Add(n);
                }
            }
            _planned = Time.realtimeSinceStartup + StartAfter;
            _start = SceneOverlay.Path == "" ? _planned : float.MaxValue;
            _end = _start + Length;
            FrameMs.Clear(); PhysicsSteps.Clear(); PerPerson.Clear();
            _values = new List<float>[_fields.Count];
            for (int i = 0; i < _values.Length; i++) _values[i] = new List<float>(8192);
            _findAt = _start - 1f;
        }

        /// <summary>The scene overlay's atoms are there: the window that waited for them starts, not before 'from'.</summary>
        public static void OverlayReady(float from)
        {
            if (_start != float.MaxValue) return;
            _start = Math.Max(_planned, from);
            _end = _start + Length;
            _findAt = _start - 1f;
        }

        public static void OnFixedUpdate() { _fixedThisFrame++; }

        public static void OnUpdate()
        {
            int steps = _fixedThisFrame;
            _fixedThisFrame = 0;
            if (_start < 0) return;
            float now = Time.realtimeSinceStartup;
            // once, just before the window: the search walks the whole scene (30-96 ms) and, repeated inside it, was a fake 2 s hitch; Persons added later are not counted
            if (now >= _findAt) { _runs = UnityEngine.Object.FindObjectsOfType<DAZCharacterRun>(); _findAt = float.MaxValue; }
            if (now < _start) return;
            if (now > _end) { Write(); _start = -1f; return; }
            FrameMs.Add(Time.unscaledDeltaTime * 1000f);
            PhysicsSteps.Add(steps);
            for (int i = 0; i < _fields.Count; i++)
            {
                float sum = 0f;
                foreach (var r in _runs) if (r != null) sum += _fields[i](r);
                _values[i].Add(sum);
            }
            foreach (var r in _runs)
            {
                if (r == null) continue;
                List<float>[] lists;
                if (!PerPerson.TryGetValue(r, out lists)) { lists = new List<float>[PerPersonNames.Length]; for (int k = 0; k < lists.Length; k++) lists[k] = new List<float>(4096); PerPerson[r] = lists; }
                for (int k = 0; k < PerPersonNames.Length; k++) { int fi = _names.IndexOf(PerPersonNames[k]); lists[k].Add(fi >= 0 ? _fields[fi](r) : 0f); }
            }
        }

        private static void Write()
        {
            int n = FrameMs.Count;
            if (n == 0) return;
            // slowest 5% of frames by Unity frame time
            var order = new List<int>(n);
            for (int i = 0; i < n; i++) order.Add(i);
            order.Sort((a, b) => FrameMs[b].CompareTo(FrameMs[a]));
            int slowN = Math.Max(1, n / 20);
            var slow = order.GetRange(0, slowN);

            var file = Path.Combine(ProfilerPlugin.OutDir, "runstats_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
            using (var w = new StreamWriter(file))
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                w.WriteLine("field,mean_ms,p95_ms,mean_in_slowest5pct_ms");
                w.WriteLine(string.Format(inv, "frame_ms,{0:F3},{1:F3},{2:F3}", Mean(FrameMs, null), P95(FrameMs), Mean(FrameMs, slow)));
                var steps = PhysicsSteps.ConvertAll(s => (float)s);
                w.WriteLine(string.Format(inv, "physics_steps_per_frame,{0:F3},{1:F3},{2:F3}", Mean(steps, null), P95(steps), Mean(steps, slow)));
                for (int i = 0; i < _fields.Count; i++)
                    w.WriteLine(string.Format(inv, "{0},{1:F3},{2:F3},{3:F3}", _names[i], Mean(_values[i], null), P95(_values[i]), Mean(_values[i], slow)));
                w.WriteLine("persons," + _runs.Length + ",,");
                foreach (var kv in PerPerson) // mean / p95 per Person and stage
                {
                    if (kv.Key == null) continue;
                    var atom = kv.Key.GetComponentInParent<Atom>();
                    var sb = new System.Text.StringBuilder("person " + (atom != null ? atom.uid : kv.Key.name).Replace(',', ';'));
                    for (int k = 0; k < PerPersonNames.Length; k++) sb.Append(string.Format(inv, ",{0} {1:F3} / {2:F3}", PerPersonNames[k], Mean(kv.Value[k], null), P95(kv.Value[k])));
                    w.WriteLine(sb.ToString());
                }
                foreach (var r in _runs)
                {
                    if (r == null) continue;
                    var skin = Traverse.Create(r).Field("skin").GetValue<DAZSkinV2>();
                    w.WriteLine("skinMethod " + r.name.Replace(',', ';') + "," + (skin != null ? skin.skinMethod.ToString() : "?") + ",,");
                }
                // CpuBoost physics context: Unity's settings and what each Person hands PhysX (non-kinematic = simulated)
                w.WriteLine(string.Format(inv, "physics autoSyncTransforms={0} fixedDeltaTime={1:F4} maxDeltaTime={2:F3} solverIterations={3} velocityIterations={4},,,",
                    Physics.autoSyncTransforms, Time.fixedDeltaTime, Time.maximumDeltaTime, Physics.defaultSolverIterations, Physics.defaultSolverVelocityIterations));
                var sc = SuperController.singleton;
                if (sc != null)
                    foreach (var a in sc.GetAtoms())
                    {
                        if (a == null || a.type != "Person") continue;
                        int rb = 0, sim = 0, awake = 0, cols = 0, joints = 0;
                        foreach (var b in a.GetComponentsInChildren<Rigidbody>()) { rb++; if (!b.isKinematic) { sim++; if (!b.IsSleeping()) awake++; } }
                        foreach (var c in a.GetComponentsInChildren<Collider>()) if (c.enabled) cols++;
                        joints = a.GetComponentsInChildren<Joint>().Length;
                        w.WriteLine("physics person " + a.uid.Replace(',', ';') + ",rigidbodies " + rb + " simulated " + sim + " awake " + awake + ",colliders " + cols + ",joints " + joints);
                    }
            }
            Log("runstats written: " + n + " frames -> " + file);
        }

        private static float Mean(List<float> v, List<int> idx)
        {
            double s = 0; int c = 0;
            if (idx == null) { foreach (var x in v) { s += x; c++; } }
            else foreach (var i in idx) { s += v[i]; c++; }
            return c == 0 ? 0f : (float)(s / c);
        }

        private static float P95(List<float> v)
        {
            var c = new List<float>(v); c.Sort();
            return c.Count == 0 ? 0f : c[Math.Min(c.Count - 1, (int)Math.Ceiling(0.95 * c.Count) - 1)];
        }

        private static readonly BepInEx.Logging.ManualLogSource LogSource = BepInEx.Logging.Logger.CreateLogSource("VamPerf RunStats");
        private static void Log(string s) => LogSource.LogInfo(s);
    }
}
