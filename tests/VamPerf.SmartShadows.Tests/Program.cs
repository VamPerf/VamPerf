using System;
using System.Collections.Generic;
using VamPerf.SmartShadows;

// Tiny test runner (no packages): each test throws on failure; exit code = number of failures.
internal static class Program
{
    private static readonly List<KeyValuePair<string, Action>> Tests = new List<KeyValuePair<string, Action>>();
    private static void Test(string name, Action body) { Tests.Add(new KeyValuePair<string, Action>(name, body)); }
    private static void Eq(object expected, object actual, string what)
    {
        if (!Equals(expected, actual)) throw new Exception(what + ": expected " + expected + ", got " + actual);
    }
    private static void Near(float expected, float actual, string what)
    {
        if (Math.Abs(expected - actual) > 0.01f) throw new Exception(what + ": expected " + expected + ", got " + actual);
    }

    private static int Main()
    {
        Test("Interval_UnpacedDesktop", () =>
        {
            Near(0f, FramePacing.IntervalMs(0, -1, 0f, 144f, 7.3f), "no vsync, no cap, frame time not at the refresh: not paced");
        });
        Test("Interval_UnityVsync", () =>
        {
            Near(16.67f, FramePacing.IntervalMs(1, -1, 0f, 60f, 16.7f), "vsync every refresh at 60 Hz");
            Near(33.33f, FramePacing.IntervalMs(2, -1, 0f, 60f, 33.3f), "every second refresh");
        });
        Test("Interval_TargetFrameRateAndTestCap", () =>
        {
            Near(11.11f, FramePacing.IntervalMs(0, 90, 0f, 144f, 11.1f), "Application.targetFrameRate 90");
            Near(0f, FramePacing.IntervalMs(0, 300, 0f, 144f, 9.0f), "VaM sets targetFrameRate 300 itself; an uncapped desktop at ~111 fps is NOT paced");
            Near(3.33f, FramePacing.IntervalMs(0, 300, 0f, 360f, 3.35f), "a fast machine really pinned at 300 fps is");
            Near(16.67f, FramePacing.IntervalMs(0, 60, 0f, 144f, 16.8f), "a target the frames really sit at counts");
            Near(11.11f, FramePacing.IntervalMs(0, -1, 90f, 144f, 11.2f), "the profiler's test cap 90");
            Near(11.11f, FramePacing.IntervalMs(1, -1, 90f, 60f, 11.2f), "the test cap wins over vsync (it waits first)");
        });
        Test("Interval_DriverVsyncSeenInTheFrameTimes", () =>
        {
            Near(16.67f, FramePacing.IntervalMs(0, -1, 0f, 60f, 16.8f), "frames pinned at the 60 Hz refresh (vsync forced by the driver)");
            Near(0f, FramePacing.IntervalMs(0, -1, 0f, 60f, 19.5f), "slower than the refresh: real cost, not pacing");
            Near(0f, FramePacing.IntervalMs(0, -1, 0f, 0f, 16.8f), "unknown refresh");
        });
        Test("Judge_PacedFramesUseTheMedianNotHitches", () =>
        {
            // a real run (cap 90): p95 14 ms and 2.6 % of frames over 16.7 ms, but the median sits at the pace: the scene keeps up,
            // the hitches are not the shadows' doing -> never a step down (the old missed-frame rule dropped 2 of 3 shadows)
            Eq(+1, FramePacing.Judge(11.11f, 14.0f, 11.12f, 11.11f, 2.6f, 5), "hitches, median at the pace: not too slow (room)");
            Eq(-1, FramePacing.Judge(11.11f, 14.5f, 12.4f, 11.11f, 0f, 3), "median 12 % above the pace: the frames cannot keep it (GPU-bound)");
            Eq(0, FramePacing.Judge(11.11f, 12.0f, 11.5f, 11.11f, 0f, 5), "3.5 % above: stay");
            Eq(0, FramePacing.Judge(11.11f, 11.3f, 11.12f, 11.11f, 0f, 4), "up needs a full 5 s");
            Eq(-1, FramePacing.Judge(16.67f, 33.4f, 33.3f, 16.67f, 40f, 3), "60 Hz vsync falling to 30: too slow");
        });
        Test("Judge_UnpacedUsesTheFrameTime", () =>
        {
            Eq(-1, FramePacing.Judge(0f, 11.5f, 10f, 11.11f, 0f, 3), "p95 above 97% of the target");
            Eq(+1, FramePacing.Judge(0f, 9.0f, 8f, 11.11f, 0f, 5), "p95 below 85.5%");
            Eq(0, FramePacing.Judge(0f, 10.2f, 9f, 11.11f, 0f, 5), "in between: stay");
            Eq(-1, FramePacing.Judge(0f, 9.0f, 8f, 11.11f, 1.5f, 5), "missed frames also count");
        });
        Test("Missed_EveryFrameLateIsNotTheShadowsDoing", () =>
        {
            // VR table round 1: null headset, display asleep: every frame 30.5 ms, GPU p95 10.22 ms: 20 -> 8 shadow renders for nothing
            var w = new MissedWindow();
            Action<int, int> second = (frames, missed) => { for (int i = 0; i < frames; i++) w.Frame(i < missed); w.EndSecond(); };
            Func<float, int> judge = gpuP95 => FramePacing.Judge(0f, gpuP95, 9.3f, 11.11f, w.Pct, w.Seconds);
            for (int i = 0; i < 5; i++) second(33, 33);
            Eq(0, judge(10.22f), "asleep from the start"); Near(100f, w.Pct, "the log still says so");
            Eq(0, judge(7.5f), "far under the target: no step up either while every frame is late (the CPU may be the limit)");
            Eq(-1, judge(12.0f), "the GPU itself is too slow: down");
            Eq(-1, judge(30.5f), "desktop (the cost is the frame time): down");
        });
        Test("Missed_FallingAsleepAndWakingUpDropNothing", () =>
        {
            var w = new MissedWindow();
            Action<int, int> second = (frames, missed) => { for (int i = 0; i < frames; i++) w.Frame(i < missed); w.EndSecond(); };
            int inARow = 0, steps = 0;
            // 90 Hz, then a second half asleep, asleep, a second half awake, 90 Hz again (the governor steps after two decisions in a row)
            foreach (int late in new[] { 0, 0, 0, 0, 0, 16, 33, 33, 33, 16, 0, 0, 0, 0, 0, 0 })
            {
                second(late == 33 ? 33 : late == 16 ? 61 : 90, late);
                inARow = FramePacing.Judge(0f, 10.22f, 9.3f, 11.11f, w.Pct, w.Seconds) < 0 ? inARow + 1 : 0;
                if (inARow == 2) steps++;
            }
            Eq(0, steps, "steps down");
        });
        Test("Missed_SomeLateFramesStillCount", () =>
        {
            var w = new MissedWindow();
            Action<int, int> second = (frames, missed) => { for (int i = 0; i < frames; i++) w.Frame(i < missed); w.EndSecond(); };
            second(90, 2); second(90, 2);
            Eq(0, FramePacing.Judge(0f, 10.2f, 9.3f, 11.11f, w.Pct, w.Seconds), "3 s before it counts");
            second(90, 2);
            Near(100f * 6 / 270, w.Pct, "share"); Eq(-1, FramePacing.Judge(0f, 10.2f, 9.3f, 11.11f, w.Pct, w.Seconds), "2 % missed: down as before");
            second(90, 0); second(90, 0); second(90, 0);
            Eq(5, w.Seconds, "the last 5 s"); Near(100f * 4 / 450, w.Pct, "the first second has left the window");
            w.Clear(); Eq(0, w.Seconds, "cleared at every change"); second(90, 0); Near(0f, w.Pct, "nothing of before");
        });
        Test("UpBlock_DoublesAfterEveryFailedStepUp", () =>
        {
            // Adaptive AO in a scene that fits without it but not with it: on, 4 s later off, over and over
            var b = new UpBlock();
            float now = 100f;
            foreach (float want in new[] { 30f, 60f, 120f, 240f, 480f, 480f, 480f })
            {
                Eq(true, b.Open(now), "a step up is allowed at " + now);
                Near(0f, b.Step(now, true), "a step up blocks nothing");
                now += 4f;
                Near(want, b.Step(now, false), "it did not hold");
                Eq(false, b.Open(now + want - 1f), "blocked until the end");
                now += want;
            }
            b.Reset();
            Eq(true, b.Open(now - 100f), "a scene load: free at once");
            b.Step(now, true);
            Near(30f, b.Step(now + 4f, false), "and it starts with 30 s again");
        });
        Test("UpBlock_OnlyAStepUpThatDidNotHoldCounts", () =>
        {
            var b = new UpBlock();
            Near(0f, b.Step(3f, false), "a step down without any step up before");
            b.Step(100f, true);
            Near(0f, b.Step(130f, false), "it held for 30 s: the scene got heavier"); Eq(true, b.Open(131f), "no block");
            b.Step(200f, true);
            Near(30f, b.Step(207f, false), "7 s: the governor needs that long when the frames leave their pace with the step up");
            Near(0f, b.Step(209f, false), "the next step down is not a second failure of the same step up"); Eq(false, b.Open(230f), "the block stays");
        });
        Test("UpBlock_ALoadForgetsTheLastStepUp", () =>
        {
            var b = new UpBlock();
            b.Step(100f, true); b.Reset();
            Near(0f, b.Step(104f, false), "that step up was another scene's");
        });
        Test("Check_PacedFramesJudgeTheFirstDropByTheMedian", () =>
        {
            Eq(true, FramePacing.CheckDropNow(true, true, true), "paced: the first drop must already show (the median answers at once)");
            Eq(false, FramePacing.CheckDropNow(true, false, true), "unpaced: keep stepping while it can");
            Eq(true, FramePacing.CheckDropNow(true, false, false), "unpaced at the floor: check");
            Eq(false, FramePacing.CheckDropNow(false, true, true), "nothing dropped yet: nothing to check");
            Near(12.4f, FramePacing.Measure(true, 11.9f, 12.4f), "paced: the median frame time");
            Near(11.9f, FramePacing.Measure(false, 11.9f, 12.4f), "unpaced: the mean frame cost");
            Eq(true, FramePacing.Helped(12.4f, 11.2f), "back at the pace: it helped");
            Eq(false, FramePacing.Helped(12.4f, 12.0f), "3 %: not enough");
            Eq(true, FramePacing.Helped(11.33f, 10.70f), "unpaced: 5 % cheaper frames");
            Eq(false, FramePacing.Helped(11.33f, 11.0f), "unpaced: 3 % is not enough");
        });

        int failed = 0;
        foreach (var t in Tests)
        {
            try { t.Value(); Console.WriteLine("PASS " + t.Key); }
            catch (Exception e) { failed++; Console.WriteLine("FAIL " + t.Key + ": " + e.Message); }
        }
        Console.WriteLine((Tests.Count - failed) + " passed, " + failed + " failed");
        return failed;
    }
}
