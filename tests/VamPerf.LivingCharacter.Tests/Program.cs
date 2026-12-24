using System;
using System.Collections.Generic;
using VamPerf.LivingCharacter;

// Tiny test runner (no packages): each test throws on failure; exit code = number of failures.
internal static class Program
{
    private static readonly List<KeyValuePair<string, Action>> Tests = new List<KeyValuePair<string, Action>>();
    private static void Test(string name, Action body) { Tests.Add(new KeyValuePair<string, Action>(name, body)); }
    private static void True(bool ok, string what) { if (!ok) throw new Exception(what); }
    private static void Between(double v, double lo, double hi, string what)
    {
        if (double.IsNaN(v) || v < lo || v > hi) throw new Exception(what + ": " + v.ToString("G5") + " is not in " + lo + " .. " + hi);
    }
    private const double Dt = 1.0 / 90.0;

    // runs the model and hands every step to "each"
    private static void Run(int seed, double seconds, double dt, Func<double, LifeInputs> input, Action<double, LifeOutputs> each, LifeParams p = null)
    {
        var m = new LifeModel(seed, p);
        int n = (int)Math.Round(seconds / dt);
        for (int i = 0; i < n; i++)
        {
            double t = (i + 1) * dt;
            LifeInputs inp = input(t);
            LifeOutputs o;
            m.Step(dt, ref inp, out o);
            each(t, o);
        }
    }
    private static LifeInputs Looking(double yaw = 0, double pitch = 0, double exertion = 0, double attention = 1)
    {
        return new LifeInputs { HasTarget = true, TargetYawDeg = yaw, TargetPitchDeg = pitch, Exertion = exertion, Attention = attention };
    }

    private static int Main()
    {
        Test("Glances_GoToTheOtherPersonsFace_WhenThereIsOne", () =>
        {
            // an interest point 15 deg to the left and 5 deg below the target: about half of the glances away land on it
            Func<bool, int> held = interest =>
            {
                int n = 0; bool on = false;
                Run(61, 600, Dt, t => new LifeInputs { HasTarget = true, Attention = 1, HasInterest = interest, InterestYawDeg = 15, InterestPitchDeg = -5 }, (t, o) =>
                {
                    double gy = o.EyeYawDeg + o.HeadYawDeg, gp = o.EyePitchDeg + o.HeadPitchDeg;
                    bool there = !o.InSaccade && Math.Abs(gy - 15) < 1.5 && Math.Abs(gp + 5) < 1.5;
                    if (there && !on) n++;
                    on = there;
                });
                return n;
            };
            int with = held(true), without = held(false);
            Between(with, 15, 60, "glances that land on the interest point in 10 minutes");
            Between(without, 0, 3, "landings there without an interest point");
        });
        Test("Deterministic_ForASeed", () =>
        {
            var a = new List<double>(); var b = new List<double>(); var c = new List<double>();
            Run(7, 60, Dt, t => Looking(), (t, o) => a.Add(o.EyeYawDeg + 3 * o.Blink + 5 * o.Chest + o.HeadYawDeg));
            Run(7, 60, Dt, t => Looking(), (t, o) => b.Add(o.EyeYawDeg + 3 * o.Blink + 5 * o.Chest + o.HeadYawDeg));
            Run(8, 60, Dt, t => Looking(), (t, o) => c.Add(o.EyeYawDeg + 3 * o.Blink + 5 * o.Chest + o.HeadYawDeg));
            bool same = true, other = false;
            for (int i = 0; i < a.Count; i++) { if (a[i] != b[i]) same = false; if (a[i] != c[i]) other = true; }
            True(same, "the same seed must give the same motion"); True(other, "another seed must give another motion");
        });

        Test("Blink_RateAndShape", () =>
        {
            foreach (int seed in new[] { 1, 2, 3 })
            {
                int blinks = 0; bool closed = false; double closedFor = 0, longest = 0, peak = 0, above = 0, longestBlink = 0;
                Run(seed, 600, Dt, t => Looking(), (t, o) =>
                {
                    if (o.Blink > 0.02) { above += Dt; if (above > longestBlink) longestBlink = above; } else above = 0;
                    if (o.Blink > 0.5) { if (!closed) { closed = true; blinks++; closedFor = 0; } closedFor += Dt; if (closedFor > longest) longest = closedFor; if (o.Blink > peak) peak = o.Blink; }
                    else closed = false;
                    Between(o.Blink, 0, 1, "blink value");
                });
                Between(blinks / 10.0, 9, 30, "blinks per minute (seed " + seed + ")");
                Between(longest, 0.05, 0.22, "longest time the lids are more than half shut");
                Between(peak, 0.98, 1.0, "a blink closes the eye");
                Between(longestBlink, 0.2, 0.75, "longest blink incl. a double blink");
            }
        });

        Test("Blink_RateFollowsTheSlider_AlsoAtItsEnds", () =>
        {
            foreach (var c in new[] { new[] { 4.0, 3.2, 4.8 }, new[] { 15.0, 12.5, 16.5 }, new[] { 40.0, 36.0, 44.0 } })
            {
                double all = 0;
                foreach (int seed in new[] { 1, 2, 3 })
                {
                    var p = new LifeParams(); p.SetBlinksPerMinute(c[0]);
                    int blinks = 0; bool closed = false;
                    Run(seed, 3600, Dt, t => Looking(), (t, o) => { if (o.Blink > 0.5) { if (!closed) { closed = true; blinks++; } } else closed = false; }, p);
                    all += blinks / 60.0;
                }
                Console.WriteLine("      slider " + c[0] + ": " + (all / 3).ToString("F1") + " blinks per minute");
                Between(all / 3, c[1], c[2], "blinks per minute at slider " + c[0]);
            }
            var d = new LifeParams(); d.SetBlinksPerMinute(15);
            True(d.BlinkMeanInterval == 4.0 && d.BlinkMinInterval == 1.2 && d.BlinkMaxInterval == 10.0, "the default 15 stays exactly what it was");
        });

        Test("Blink_MoreOftenWhenExerted", () =>
        {
            int rest = 0, hard = 0; bool c1 = false, c2 = false;
            Run(4, 900, Dt, t => Looking(), (t, o) => { if (o.Blink > 0.5) { if (!c1) { c1 = true; rest++; } } else c1 = false; });
            Run(4, 900, Dt, t => Looking(0, 0, 1), (t, o) => { if (o.Blink > 0.5) { if (!c2) { c2 = true; hard++; } } else c2 = false; });
            True(hard > rest, "exertion shortens the time between blinks (" + rest + " at rest, " + hard + " exerted)");
        });

        Test("Saccade_MainSequence", () =>
        {
            // a 20 degree jump of the target: the eye movement itself takes 21 ms + 2.2 ms per degree
            var p = new LifeParams { GlanceAwayMinS = 1e6, GlanceAwayMaxS = 2e6, MicroSaccadeMinS = 1e6, MicroSaccadeMaxS = 2e6, FixationMin = 1e5, FixationMax = 2e5, FixationMean = 1.5e5, GazeBlinkChance = 0 };
            double dt = 0.001, startT = -1, endT = -1, peakV = 0, prev = double.NaN, startGaze = 0;
            Run(5, 6, dt, t => Looking(t < 3 ? 0 : 20, 0), (t, o) =>
            {
                double gaze = o.EyeYawDeg + o.HeadYawDeg;
                if (t >= 3 && !double.IsNaN(prev))
                {
                    double v = Math.Abs(gaze - prev) / dt;
                    if (v > peakV) peakV = v;
                    if (startT < 0 && o.InSaccade) { startT = t; startGaze = prev; }
                    if (startT >= 0 && endT < 0 && !o.InSaccade) endT = t;
                }
                prev = gaze;
            }, p);
            True(startT >= 0 && endT > startT, "the jump of the target starts a saccade");
            double amp = Math.Abs(prev - startGaze);
            Between(amp, 17, 23, "size of the gaze shift (deg)");
            Between(endT - startT, 0.045, 0.09, "duration of a ~20 deg saccade (s)");
            Between(peakV, 300, 800, "peak gaze speed (deg/s)");
        });

        Test("Gaze_StaysOnTheTargetMostOfTheTime", () =>
        {
            double on = 0, all = 0;
            Run(9, 600, Dt, t => Looking(5, -3), (t, o) =>
            {
                double dy = o.EyeYawDeg + o.HeadYawDeg - 5, dp = o.EyePitchDeg + o.HeadPitchDeg + 3;
                all += 1; if (Math.Sqrt(dy * dy + dp * dp) < 4.5) on += 1;
            });
            Between(on / all, 0.72, 0.985, "share of the time the gaze is on the other one's face");
        });

        Test("Gaze_LimitsHold_AlsoForFarTargets", () =>
        {
            var p = new LifeParams();
            Run(11, 300, Dt, t => Looking(80 * Math.Sin(t * 0.7), 50 * Math.Sin(t * 0.31)), (t, o) =>
            {
                Between(o.EyeYawDeg, -p.EyeYawLimit - 1e-9, p.EyeYawLimit + 1e-9, "eye yaw");
                Between(o.EyePitchDeg, -p.EyeDownLimit - 1e-9, p.EyeUpLimit + 1e-9, "eye pitch");
                Between(o.HeadYawDeg, -p.HeadYawLimit - 1, p.HeadYawLimit + 1, "head yaw");
                Between(o.HeadPitchDeg, -p.HeadPitchLimit - 1, p.HeadPitchLimit + 1, "head pitch");
            });
        });

        Test("Head_TakesAShareOfLargeShifts_Slowly", () =>
        {
            var p = new LifeParams { GlanceAwayMinS = 1e6, GlanceAwayMaxS = 2e6 };
            double headAt03 = double.NaN, headAt3 = double.NaN, maxStep = 0, prev = 0;
            Run(13, 8, Dt, t => Looking(t < 2 ? 0 : 30, 0), (t, o) =>
            {
                if (Math.Abs(t - 2.3) < Dt / 2) headAt03 = o.HeadYawDeg;
                if (Math.Abs(t - 5.0) < Dt / 2) headAt3 = o.HeadYawDeg;
                maxStep = Math.Max(maxStep, Math.Abs(o.HeadYawDeg - prev)); prev = o.HeadYawDeg;
            }, p);
            Between(headAt3, 6, 13, "head share of a 30 deg gaze shift (deg)");
            True(headAt03 < headAt3 * 0.9, "the head is still on its way 0.3 s after the jump");
            True(maxStep < 1.5, "the head never jumps (largest step " + maxStep.ToString("F2") + " deg per frame)");
        });

        Test("Idle_WithoutATarget_LooksAround", () =>
        {
            double min = 1e9, max = -1e9; int moves = 0; double prev = 0;
            Run(15, 120, Dt, t => new LifeInputs(), (t, o) =>
            {
                double g = o.EyeYawDeg + o.HeadYawDeg; min = Math.Min(min, g); max = Math.Max(max, g);
                if (Math.Abs(g - prev) > 0.5) moves++; prev = g;
            });
            True(max - min > 8, "without a target the gaze wanders (range " + (max - min).ToString("F1") + " deg)");
            True(max < 20 && min > -20, "but stays near straight ahead");
            True(moves > 20, "and it moves in jumps");
        });

        Test("Breath_RateAtRestAndExerted", () =>
        {
            foreach (var c in new[] { new[] { 0.0, 11.0, 15.5 }, new[] { 1.0, 26.0, 33.0 }, new[] { 0.5, 18.0, 25.5 } })
            {
                int inhales = 0; bool was = false; double maxChest = 0;
                Run(21, 330, Dt, t => Looking(0, 0, c[0]), (t, o) =>
                {
                    if (t < 30) { was = o.Inhaling; return; }
                    if (o.Inhaling && !was) inhales++; was = o.Inhaling;
                    maxChest = Math.Max(maxChest, o.Chest);
                    Between(o.Chest, 0, 1, "chest"); Between(o.Belly, 0, 1, "belly"); Between(o.MouthOpen, 0, 0.31, "mouth");
                });
                Between(inhales / 5.0, c[1], c[2], "breaths per minute at exertion " + c[0]);
                if (c[0] == 0.0) Between(maxChest, 0.25, 0.75, "depth of a breath at rest (incl. a sigh)");
                if (c[0] == 1.0) Between(maxChest, 0.85, 1.0, "depth of a breath when exerted");
            }
        });

        Test("Breath_InhaleIsShorterThanExhale_MouthOnlyWhenExerted", () =>
        {
            double inT = 0, outT = 0, mouthRest = 0, mouthHard = 0;
            Run(22, 300, Dt, t => Looking(), (t, o) => { if (o.Inhaling) inT += Dt; else outT += Dt; mouthRest = Math.Max(mouthRest, o.MouthOpen); });
            Run(22, 300, Dt, t => Looking(0, 0, 1), (t, o) => { if (t > 60) mouthHard = Math.Max(mouthHard, o.MouthOpen); });
            Between(inT / (inT + outT), 0.36, 0.44, "share of a breath spent breathing in, at rest");
            True(mouthRest == 0.0, "the mouth stays shut at rest"); True(mouthHard > 0.15, "and opens when out of breath");
        });

        Test("Continuity_NothingJumpsExceptTheEyes", () =>
        {
            LifeOutputs prev = new LifeOutputs(); bool first = true; double worstChest = 0, worstSway = 0, worstBlink = 0, worstHead = 0;
            Run(31, 900, Dt, t => Looking(15 * Math.Sin(t * 0.2), 0, 0.5 + 0.5 * Math.Sin(t * 0.05)), (t, o) =>
            {
                if (!first)
                {
                    worstChest = Math.Max(worstChest, Math.Abs(o.Chest - prev.Chest));
                    worstSway = Math.Max(worstSway, Math.Max(Math.Abs(o.SwaySideM - prev.SwaySideM), Math.Abs(o.SwayForwardM - prev.SwayForwardM)));
                    worstBlink = Math.Max(worstBlink, Math.Abs(o.Blink - prev.Blink));
                    worstHead = Math.Max(worstHead, Math.Max(Math.Abs(o.HeadYawDeg - prev.HeadYawDeg), Math.Max(Math.Abs(o.HeadPitchDeg - prev.HeadPitchDeg), Math.Abs(o.HeadRollDeg - prev.HeadRollDeg))));
                }
                prev = o; first = false;
            });
            True(worstChest < 0.06, "chest per frame " + worstChest.ToString("F3"));
            True(worstSway < 0.0003, "sway per frame " + (worstSway * 1000).ToString("F3") + " mm");
            True(worstBlink < 0.26, "blink per frame " + worstBlink.ToString("F3"));
            True(worstHead < 1.5, "head per frame " + worstHead.ToString("F2") + " deg");
        });

        Test("MicroMotion_SmallButNeverFrozen", () =>
        {
            var p = new LifeParams(); double maxS = 0, maxR = 0, sum2 = 0; int n = 0;
            Run(41, 600, Dt, t => new LifeInputs { HasTarget = true, Attention = 1 }, (t, o) =>
            {
                maxS = Math.Max(maxS, Math.Max(Math.Abs(o.SwaySideM), Math.Abs(o.SwayForwardM))); maxR = Math.Max(maxR, Math.Abs(o.HeadRollDeg));
                sum2 += o.SwayForwardM * o.SwayForwardM; n++;
            });
            True(maxS <= p.SwayForwardM * 1.0001, "sway stays within its size (" + (maxS * 1000).ToString("F2") + " mm)");
            True(maxR <= p.HeadMicroRollDeg * 1.0001, "head roll stays within its size");
            True(Math.Sqrt(sum2 / n) > p.SwayForwardM * 0.2, "but there is always some motion");
        });

        Test("TimeStep_HitchesAndOtherFrameRates", () =>
        {
            // 45 fps and 144 fps blink about as often as 90 fps; a half-second hitch or a pause breaks nothing
            Func<double, int> blinks = dt => { int b = 0; bool c = false; Run(51, 600, dt, t => Looking(), (t, o) => { if (o.Blink > 0.5) { if (!c) { c = true; b++; } } else c = false; }); return b; };
            int b90 = blinks(Dt), b45 = blinks(1.0 / 45), b144 = blinks(1.0 / 144);
            True(Math.Abs(b45 - b90) <= b90 * 0.35 && Math.Abs(b144 - b90) <= b90 * 0.35, "blink count depends on the frame rate: " + b45 + " / " + b90 + " / " + b144);
            var m = new LifeModel(52); var p = new LifeParams();
            var rnd = new Random(1);
            for (int i = 0; i < 20000; i++)
            {
                double dt = i % 97 == 0 ? 0.5 : i % 211 == 0 ? 30.0 : i % 5 == 0 ? 0.0 : rnd.NextDouble() * 0.03;
                if (i == 777) dt = double.NaN; if (i == 778) dt = -1;
                LifeInputs inp = Looking(40 * Math.Sin(i * 0.01), 10, rnd.NextDouble());
                LifeOutputs o; m.Step(dt, ref inp, out o);
                foreach (double v in new[] { o.EyeYawDeg, o.EyePitchDeg, o.HeadYawDeg, o.HeadPitchDeg, o.HeadRollDeg, o.Blink, o.Chest, o.Belly, o.Shoulders, o.MouthOpen, o.Nostrils, o.SwaySideM, o.SwayForwardM })
                    True(!double.IsNaN(v) && !double.IsInfinity(v), "a value is not a number at step " + i);
                Between(o.EyeYawDeg, -p.EyeYawLimit - 1e-9, p.EyeYawLimit + 1e-9, "eye yaw after a hitch");
                Between(o.Blink, 0, 1, "blink after a hitch"); Between(o.Chest, 0, 1, "chest after a hitch");
            }
        });

        int failed = 0;
        foreach (var t in Tests)
        {
            try { t.Value(); Console.WriteLine("ok    " + t.Key); }
            catch (Exception e) { failed++; Console.WriteLine("FAIL  " + t.Key + ": " + e.Message); }
        }
        Console.WriteLine(failed == 0 ? "all " + Tests.Count + " tests passed" : failed + " of " + Tests.Count + " tests FAILED");
        return failed;
    }
}
