using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace VamPerf.SmartShadows
{
    /// <summary>
    /// Adaptive part: per-frame cost (VR: SteamVR's app GPU time, the bottleneck here; desktop: frame time),
    /// p95 over the last 5 s (a 1-s p95 swings 8.6-12.3 ms at the same load on Scene A), decided once a second,
    /// window cleared at every change (down needs >= 3 s of the new state, up a full 5 s). Down when p95 > 97% of the target (10.8 ms at 90 Hz) or
    /// missed frames > 1% over the last 5 s, two seconds in a row; up when p95 < 85.5% (9.5 ms at 90 Hz) and
    /// missed <= 1%, three seconds in a row and >= 3 s since the last change; an up that is followed by a down
    /// within 5 s blocks further ups for 30 s (no on/off flicker).
    /// Missed = frame time > 1.5x the target (a missed refresh, same as the profiler's vr_missed_pct). On a real
    /// headset the compositor paces frames, so GPU overruns show up there too; the null HMD does not pace.
    /// Desktop with vsync, a frame-rate target or a frame cap: the frame time is the pace, not the cost (FramePacing): then
    /// the target is that pace and only missed frames step down.
    /// </summary>
    internal sealed class FrameGovernor
    {
        // thresholds: FramePacing (x target; 10.8 / 9.5 ms at 90 Hz)
        private readonly float _fixedTarget;
        private readonly bool _trace;
        private readonly ManualLogSource _log;
        private readonly List<float> _window = new List<float>(256), _all = new List<float>(1024);
        private readonly Queue<float[]> _secCost = new Queue<float[]>(); // last 5 s
        private readonly Queue<int> _secMissed = new Queue<int>(), _secFrames = new Queue<int>(); // last 5 s
        private int _highStreak, _lowStreak, _missed, _frames, _traceN;
        private float _lastChange = -100f, _lastUp = -100f, _upBlockedUntil, _missLimitMs = 1.5f * 1000f / 90f, _traceMin, _traceMax;
        public float NextDecision, LastP95, LastMean, LastMedian, LastMissedPct, WarmUntil;
        private float _pacedMs; // desktop: the interval frames are paced to (vsync / frame-rate target / test cap), 0 = not paced
        public bool Paced { get { return _pacedMs > 0f; } }
        public float PacedMs { get { return _pacedMs; } }
        private bool _pacedLogged;

        /// <summary>New scene: forget samples and streaks, no decisions before warmUntil.</summary>
        public void Reset(float warmUntil)
        {
            _window.Clear(); _highStreak = 0; _lowStreak = 0; _upBlockedUntil = 0f; _pacedLogged = false;
            ClearMissed();
            WarmUntil = warmUntil; NextDecision = warmUntil;
            // what the settings already tell (vsync, the test cap): misses are counted against the right limit from the start
            // (a 60 Hz vsync desktop counted half its frames as missed until the third decision)
            object cap = AppDomain.CurrentDomain.GetData("VamPerf.Test.FrameCapFps");
            _pacedMs = UnityEngine.XR.XRSettings.enabled ? 0f : FramePacing.IntervalMs(QualitySettings.vSyncCount, Application.targetFrameRate, cap is float c ? c : 0f, Screen.currentResolution.refreshRate, 0f);
            _missLimitMs = 1.5f * Target();
        }

        private void ClearMissed() { _secCost.Clear(); _secMissed.Clear(); _secFrames.Clear(); _missed = 0; _frames = 0; }

        public FrameGovernor(float targetMs, bool trace, ManualLogSource log) { _fixedTarget = targetMs; _trace = trace; _log = log; }

        private float Target()
        {
            if (_pacedMs > 0f) return _pacedMs; // desktop: the pace is the frame budget
            if (_fixedTarget > 0f) return _fixedTarget;
            float hz = UnityEngine.XR.XRSettings.enabled ? UnityEngine.XR.XRDevice.refreshRate : 0f;
            return hz > 0f ? 1000f / hz : 1000f / 90f;
        }

        public void Sample()
        {
            float ms = -1f;
            if (UnityEngine.XR.XRSettings.enabled)
            {
                try
                {
                    var c = Valve.VR.OpenVR.Compositor;
                    if (c != null)
                    {
                        var t = new Valve.VR.Compositor_FrameTiming { m_nSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(Valve.VR.Compositor_FrameTiming)) };
                        if (c.GetFrameTiming(ref t, 0) && t.m_flTotalRenderGpuMs > 0f) ms = t.m_flTotalRenderGpuMs;
                    }
                }
                catch { }
            }
            float dt = Time.unscaledDeltaTime * 1000f;
            if (ms < 0f) ms = dt;
            _window.Add(ms);
            _frames++;
            if (dt > _missLimitMs) _missed++;
        }

        /// <returns>-1 step down, +1 step up, 0 stay</returns>
        public int Decide(float now)
        {
            NextDecision = now + 1f;
            _secMissed.Enqueue(_missed); _secFrames.Enqueue(_frames); _missed = 0; _frames = 0;
            while (_secFrames.Count > 5) { _secMissed.Dequeue(); _secFrames.Dequeue(); }
            int m = 0, f = 0;
            foreach (int x in _secMissed) m += x;
            foreach (int x in _secFrames) f += x;
            LastMissedPct = f > 0 ? 100f * m / f : 0f; // >= 3 s before it counts: one frame in 1 s is already 1.1%
            _secCost.Enqueue(_window.ToArray()); _window.Clear();
            while (_secCost.Count > 5) _secCost.Dequeue();
            _all.Clear();
            foreach (var s in _secCost) _all.AddRange(s);
            if (_secCost.Count < 3 || _all.Count < 30) { _missLimitMs = 1.5f * Target(); return 0; }
            _all.Sort();
            LastP95 = _all[Math.Min(_all.Count - 1, (int)Math.Ceiling(0.95 * _all.Count) - 1)];
            float sum = 0f;
            foreach (float v in _all) sum += v;
            LastMean = sum / _all.Count;
            LastMedian = _all[_all.Count / 2];
            if (!UnityEngine.XR.XRSettings.enabled)
            {
                object cap = AppDomain.CurrentDomain.GetData("VamPerf.Test.FrameCapFps");
                float before = _pacedMs;
                _pacedMs = FramePacing.IntervalMs(QualitySettings.vSyncCount, Application.targetFrameRate, cap is float c ? c : 0f,
                    Screen.currentResolution.refreshRate, _all[_all.Count / 2]);
                if (Math.Abs(_pacedMs - before) > 0.01f) { _missLimitMs = 1.5f * Target(); ClearMissed(); return 0; } // misses so far were judged against the old limit
                if (_pacedMs > 0f && !_pacedLogged)
                {
                    _pacedLogged = true;
                    _log.LogInfo("adaptive (desktop): frames are paced at " + _pacedMs.ToString("F1") + " ms (vsync / frame-rate target / cap): the frame time is the pace, not the cost; only a median above the pace steps down");
                }
            }
            float target = Target();
            _missLimitMs = 1.5f * target;
            Trace(now);
            int judged = FramePacing.Judge(_pacedMs, LastP95, LastMedian, target, LastMissedPct, _secCost.Count);
            if (judged < 0) { _highStreak++; _lowStreak = 0; }
            else if (judged > 0) { _lowStreak++; _highStreak = 0; }
            else { _highStreak = 0; _lowStreak = 0; }
            if (_highStreak >= 2) { _highStreak = 0; return -1; }
            if (_lowStreak >= 3 && now - _lastChange >= 3f && now >= _upBlockedUntil) { _lowStreak = 0; return +1; }
            return 0;
        }

        // every 10 decisions: range of the per-second p95 and the missed share, so a run shows why it settled where it did
        private void Trace(float now)
        {
            if (!_trace) return;
            if (_traceN == 0 || LastP95 < _traceMin) _traceMin = LastP95;
            if (_traceN == 0 || LastP95 > _traceMax) _traceMax = LastP95;
            if (++_traceN < 10) return;
            _log.LogInfo("adaptive: last 10 s p95 " + _traceMin.ToString("F2") + "-" + _traceMax.ToString("F2") + " ms, missed (5 s) " + LastMissedPct.ToString("F2") + "%");
            _traceN = 0;
        }

        public void Changed(float now, bool up)
        {
            ClearMissed(); // frames from the old light set do not count for the new one
            if (!up && now - _lastUp < 5f)
            {
                _upBlockedUntil = now + 30f;
                _log.LogInfo("adaptive: step up did not hold, no further step up for 30 s");
            }
            if (up) _lastUp = now;
            _lastChange = now;
        }
    }
}
