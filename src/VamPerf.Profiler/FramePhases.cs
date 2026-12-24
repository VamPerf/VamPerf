using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Phase 1b: splits the main thread of every frame with timestamps only (no Unity profiler):
    ///   sync    = end of previous frame -> first script of this frame (VR compositor wait, present, GC between frames)
    ///   fixed   = FixedUpdate scripts (first..last script, summed over the physics steps of this frame)
    ///   physics = after the last FixedUpdate script -> WaitForFixedUpdate (PhysX simulate + collision callbacks)
    ///   update  = Update scripts, late = LateUpdate scripts
    ///   render  = after the last LateUpdate script -> WaitForEndOfFrame (culling, draw submission, both VR eyes)
    ///   plugins = Update/FixedUpdate/LateUpdate of plugin scripts (MVRScript subclasses), part of fixed/update/late
    ///   other   = rest (coroutines, animation, gaps between phases)
    /// One CSV row per frame during a window after a scene load, so frames can be grouped by physics steps.
    /// </summary>
    internal static class FramePhases
    {
        public static float StartAfter = -1f, Length = 30f; // StartAfter < 0 = off

        private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;
        private static int _prevGc = -1; private static long _prevHeap = -1;
        private static float _start = -1f, _end, _loadedAt; // _loadedAt: scene load time (t_s column)
        private static StreamWriter _csv;
        private static string _stamp;
        internal static bool Recording => _csv != null;
        private static Harmony _harmony;

        // per-frame accumulators (ticks), main thread only
        internal static long EndOfPrevFrame, FrameFirst, Fixed, Physics, Update, Late, Render, Plugins;
        internal static long FixedFirst, FixedLast, UpdateFirst, LateFirst, LateLast;
        internal static int Steps;
        internal static bool InFrame;

        private static readonly HashSet<Type> PatchedPluginTypes = new HashSet<Type>();
        private static float _nextPluginScan;

        public static void Install(GameObject host, Harmony harmony)
        {
            if (StartAfter < 0) return;
            _harmony = harmony;
            FrameDetail.Install(harmony);
            host.AddComponent<PhaseFirst>();
            var last = host.AddComponent<PhaseLast>();
            last.StartCoroutine(AfterPhysicsLoop());
            last.StartCoroutine(EndOfFrameLoop());
        }

        public static void OnSceneLoaded()
        {
            if (StartAfter < 0) return;
            _loadedAt = Time.realtimeSinceStartup;
            _start = SceneOverlay.Path == "" ? _loadedAt + StartAfter : float.MaxValue; // with an overlay: OverlayReady
            _end = _start + Length;
        }

        /// <summary>The scene overlay's atoms are there: the window that waited for them starts, not before 'from'.</summary>
        public static void OverlayReady(float from)
        {
            if (_start != float.MaxValue) return;
            float planned = _loadedAt + StartAfter;
            _start = Math.Max(planned, from);
            _end = _start + Length;
            if (_start > planned) Log(string.Format(System.Globalization.CultureInfo.InvariantCulture, "measuring window moved {0:F1} s later: it starts 5 s after the scene overlay's last atom", _start - planned));
        }

        /// <summary>A window is still to come or running.</summary>
        internal static bool Pending => _start >= 0f;

        /// <summary>VaM quits: a window that still runs is written as far as it got.</summary>
        public static void End() { Close(); _start = -1f; }

        internal static void BeginFrameIfNeeded(long now)
        {
            if (InFrame) return;
            InFrame = true;
            FrameFirst = now;
            Fixed = Physics = Update = Late = Render = Plugins = 0;
            Steps = 0;
        }

        private static IEnumerator AfterPhysicsLoop()
        {
            var wait = new WaitForFixedUpdate();
            while (true)
            {
                yield return wait;
                if (FixedLast != 0) { Physics += Stopwatch.GetTimestamp() - FixedLast; FixedLast = 0; }
            }
        }

        private static IEnumerator EndOfFrameLoop()
        {
            var wait = new WaitForEndOfFrame();
            while (true)
            {
                yield return wait;
                long now = Stopwatch.GetTimestamp();
                if (LateLast != 0) { Render = now - LateLast; LateLast = 0; }
                if (InFrame && EndOfPrevFrame != 0) WriteFrame(now);
                EndOfPrevFrame = now;
                InFrame = false;
                ScanPlugins();
            }
        }

        private static void WriteFrame(long now)
        {
            float t = Time.realtimeSinceStartup;
            if (_start < 0 || t < _start) return;
            if (t > _end) { Close(); _start = -1f; return; }
            if (_csv == null)
            {
                _stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                var file = Path.Combine(ProfilerPlugin.OutDir, "phases_" + _stamp + ".csv");
                _csv = new StreamWriter(file);
                FrameDetail.SerialStart();
                _csv.WriteLine("frame_ms,steps,sync_ms,fixed_ms,physics_ms,update_ms,late_ms,render_ms,plugins_ms,other_ms,cap_ms,work_ms,t_s,gc,alloc_kb,shot"); // t_s: seconds since the scene load; gc: collections in this frame; alloc_kb: Mono heap growth in this frame (frames without a collection); shot: 1 = the profiler's own view shot was taken in this frame or the one before (1-3 s)
            }
            // GC per frame (CpuBoost): collections and how much the Mono heap grew = what this frame allocated
            int gcNow = GC.CollectionCount(0); int gcs = _prevGc < 0 ? 0 : gcNow - _prevGc; _prevGc = gcNow;
            long heap = GC.GetTotalMemory(false);
            long total = now - EndOfPrevFrame;
            long cap = FrameCap.On ? FrameCap.LastWaitTicks : 0; // FrameCap wait at the start of this frame (EarlyUpdate)
            long sync = FrameFirst - EndOfPrevFrame - cap;
            long other = total - cap - sync - Fixed - Physics - Update - Late - Render;
            _csv.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:F3},{1},{2:F3},{3:F3},{4:F3},{5:F3},{6:F3},{7:F3},{8:F3},{9:F3},{10:F3},{11:F3},{12:F3},{13},{14:F1},{15}",
                total * TickMs, Steps, sync * TickMs, Fixed * TickMs, Physics * TickMs, Update * TickMs, Late * TickMs,
                Render * TickMs, Plugins * TickMs, other * TickMs, cap * TickMs, (total - cap) * TickMs, t - _loadedAt, gcs, gcs > 0 || _prevHeap < 0 ? 0.0 : (heap - _prevHeap) / 1024.0, Time.frameCount - ViewShots.ShotFrame <= 1 ? 1 : 0));
            _prevHeap = heap;
            FrameDetail.EndFrame(Update * TickMs, total * TickMs, Steps);
        }

        private static void Close()
        {
            if (_csv == null) return;
            _csv.Dispose(); _csv = null;
            FrameDetail.SerialEnd();
            Log("phases written");
            FrameDetail.Write(_stamp);
        }

        // ---- plugin scripts: time their Update/FixedUpdate/LateUpdate (found every 2 s, patched once per type) ----
        private static void ScanPlugins()
        {
            // never inside the measuring window: FindObjectsOfType walks the whole scene (3-90 ms by scene size) and, run after the end-of-frame
            // stamp, it landed in the next frame's "sync" = a fake 2 s stall in every run; plugin types are patched before the window
            if (_start < 0 || _harmony == null || Time.realtimeSinceStartup < _nextPluginScan || Time.realtimeSinceStartup >= _start) return;
            _nextPluginScan = Time.realtimeSinceStartup + 2f;
            foreach (var s in UnityEngine.Object.FindObjectsOfType<MVRScript>())
            {
                var type = s.GetType();
                if (!PatchedPluginTypes.Add(type)) continue;
                foreach (var name in new[] { "Update", "FixedUpdate", "LateUpdate" })
                {
                    var m = type.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                    if (m == null) continue;
                    try
                    {
                        _harmony.Patch(m, new HarmonyMethod(typeof(FramePhases).GetMethod(nameof(PluginPre), BindingFlags.Static | BindingFlags.NonPublic)),
                            finalizer: new HarmonyMethod(typeof(FramePhases).GetMethod(nameof(PluginFin), BindingFlags.Static | BindingFlags.NonPublic)));
                    }
                    catch (Exception e) { Log("could not time plugin " + type.FullName + "." + name + ": " + e.Message); }
                }
                FrameDetail.PatchPluginType(_harmony, type);
                Log("timing plugin type " + type.FullName);
            }
        }

        private static void PluginPre(out long __state) { __state = Stopwatch.GetTimestamp(); }
        private static void PluginFin(long __state) { Plugins += Stopwatch.GetTimestamp() - __state; }

        private static readonly BepInEx.Logging.ManualLogSource LogSource = BepInEx.Logging.Logger.CreateLogSource("VamPerf Phases");
        internal static void Log(string s) => LogSource.LogInfo(s);
    }

    [DefaultExecutionOrder(-32000)]
    internal class PhaseFirst : MonoBehaviour
    {
        private void FixedUpdate()
        {
            long now = Stopwatch.GetTimestamp();
            FramePhases.BeginFrameIfNeeded(now);
            FramePhases.FixedFirst = now;
            FramePhases.Steps++;
        }

        private void Update()
        {
            long now = Stopwatch.GetTimestamp();
            FramePhases.BeginFrameIfNeeded(now);
            FramePhases.UpdateFirst = now;
        }

        private void LateUpdate() { FramePhases.LateFirst = Stopwatch.GetTimestamp(); }
    }

    [DefaultExecutionOrder(32000)]
    internal class PhaseLast : MonoBehaviour
    {
        private void FixedUpdate()
        {
            long now = Stopwatch.GetTimestamp();
            FramePhases.Fixed += now - FramePhases.FixedFirst;
            FramePhases.FixedLast = now;
        }

        private void Update() { FramePhases.Update += Stopwatch.GetTimestamp() - FramePhases.UpdateFirst; }

        private void LateUpdate()
        {
            long now = Stopwatch.GetTimestamp();
            FramePhases.Late += now - FramePhases.LateFirst;
            FramePhases.LateLast = now;
        }
    }
}
