using System;

namespace VamPerf.SmartShadows
{
    /// <summary>
    /// Desktop frame pacing (Unity-free). With vsync, a frame-rate target or a frame cap, the frame time is the pace, not the
    /// cost: a scene that makes its rate sits AT the target, so "p95 above 97% of the target" is always true there (in
    /// tests: every desktop start dropped 2 of 3 shadows for ~20 s). Paced frames therefore
    /// count the median frame time against the pace (hitches do not count).
    /// </summary>
    public static class FramePacing
    {
        public const float DownAt = 0.972f, UpBelow = 0.855f, MissedPct = 1f; // unpaced, x target
        public const float PacedDownAt = 1.05f, PacedUpBelow = 1.01f;         // paced, median x pace

        /// <returns>the interval (ms) frames are paced to on the desktop, 0 = not paced</returns>
        public static float IntervalMs(int vSyncCount, int targetFrameRate, float testCapFps, float refreshHz, float medianFrameMs)
        {
            if (testCapFps > 0f) return 1000f / testCapFps;                                   // our profiler's test cap waits first
            if (vSyncCount > 0 && refreshHz > 0f) return 1000f * vSyncCount / refreshHz;       // Unity's vsync (targetFrameRate is then ignored)
            // a frame-rate target paces only if the frames really sit at it: VaM sets 300 itself at every start,
            // so an uncapped desktop at ~140 fps must not count as paced at 3.3 ms
            if (targetFrameRate > 0 && medianFrameMs > 0f && Math.Abs(medianFrameMs - 1000f / targetFrameRate) <= 0.03f * 1000f / targetFrameRate) return 1000f / targetFrameRate;
            if (refreshHz > 0f && medianFrameMs > 0f)                                          // vsync forced by the driver: frames pinned at the refresh
            {
                float r = 1000f / refreshHz;
                if (Math.Abs(medianFrameMs - r) <= 0.03f * r) return r;
            }
            return 0f;
        }

        /// <param name="pacedMs">IntervalMs (0 = not paced)</param>
        /// <param name="medianMs">median frame time of the window (paced frames)</param>
        /// <param name="seconds">seconds of samples in the window (missed frames need 3, a step up 5)</param>
        /// <returns>-1 too slow, +1 room to step up, 0 stay</returns>
        /// <remarks>Paced frames: the MEDIAN against the pace. A scene that keeps its pace has its median at the pace whatever its
        /// hitches; a GPU-bound one cannot reach it (median above). In a test the missed-frame rule dropped 2 of 3 shadows
        /// for hitches (2.6 % of frames over 16.7 ms, median at the pace), and could never see a scene running at 13 ms under an
        /// 11.1 ms cap (no frame over 1.5 x the pace).</remarks>
        public static int Judge(float pacedMs, float p95, float medianMs, float target, float missedPct, int seconds)
        {
            if (pacedMs > 0f)
            {
                if (medianMs > PacedDownAt * pacedMs) return -1;
                return seconds >= 5 && medianMs <= PacedUpBelow * pacedMs ? +1 : 0;
            }
            bool missHigh = seconds >= 3 && missedPct > MissedPct;
            if (p95 > DownAt * target || missHigh) return -1;
            return seconds >= 5 && p95 < UpBelow * target && missedPct <= MissedPct ? +1 : 0;
        }

        /// <summary>What a dropped shadow must lower: paced frames = the median frame time (the mean carries the hitches), else the mean.</summary>
        public static float Measure(bool paced, float meanMs, float medianMs) { return paced ? medianMs : meanMs; }

        /// <summary>Check now whether the shadows dropped so far helped: paced frames after the first drop (the median answers at once),
        /// else at the floor.</summary>
        public static bool CheckDropNow(bool dropped, bool paced, bool canStepFurther) { return dropped && (paced || !canStepFurther); }

        /// <summary>At least 5 % lower (ms, mean or median).</summary>
        public static bool Helped(float before, float now) { return now <= 0.95f * before; }
    }
}
