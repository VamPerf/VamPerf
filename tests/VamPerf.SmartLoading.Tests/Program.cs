using System;
using System.Collections.Generic;
using System.IO;
using VamPerf.SmartLoading;

// Tiny test runner (no packages): each test throws on failure; exit code = number of failures.
internal static class Program
{
    private static readonly List<KeyValuePair<string, Action>> Tests = new List<KeyValuePair<string, Action>>();
    private static string _dir;

    private static void Test(string name, Action body) { Tests.Add(new KeyValuePair<string, Action>(name, body)); }
    private static void Eq(object expected, object actual, string what)
    {
        if (!Equals(expected, actual)) throw new Exception(what + ": expected " + expected + ", got " + actual);
    }
    private static void Has(string text, string part, string what)
    {
        if (text == null || text.IndexOf(part, StringComparison.Ordinal) < 0) throw new Exception(what + ": '" + part + "' not in '" + text + "'");
    }
    private static void Lacks(string text, string part, string what)
    {
        if (text != null && text.IndexOf(part, StringComparison.Ordinal) >= 0) throw new Exception(what + ": '" + part + "' should not be in '" + text + "'");
    }
    private static string F(string name) { return Path.Combine(_dir, name); }

    // minimal PNG reader for the test: 8-bit RGB, filter 0 only (what PngWriter writes)
    private static byte[] DecodePng(byte[] b, out int w, out int h)
    {
        w = (b[16] << 24) | (b[17] << 16) | (b[18] << 8) | b[19]; h = (b[20] << 24) | (b[21] << 16) | (b[22] << 8) | b[23];
        var idat = new MemoryStream(); int p = 8;
        while (p < b.Length)
        {
            int len = (b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3]; string type = System.Text.Encoding.ASCII.GetString(b, p + 4, 4);
            if (type == "IDAT") idat.Write(b, p + 8, len);
            p += 12 + len;
        }
        var z = idat.ToArray();
        var raw = new MemoryStream();
        using (var ds = new System.IO.Compression.DeflateStream(new MemoryStream(z, 2, z.Length - 2), System.IO.Compression.CompressionMode.Decompress)) ds.CopyTo(raw);
        var r = raw.ToArray(); var px = new byte[w * h * 3];
        for (int y = 0; y < h; y++) { if (r[y * (w * 3 + 1)] != 0) throw new Exception("filter " + r[y * (w * 3 + 1)]); Array.Copy(r, y * (w * 3 + 1) + 1, px, y * w * 3, w * 3); }
        return px;
    }

    private static int Main()
    {
        Test("Times_RoundTrip_NewestWins", () =>
        {
            var t = new LoadTimes();
            t.Record("Saves/scene/a.json", 20f); t.Record("Saves/scene/b.json", 5.5f); t.Record("Saves/scene/a.json", 14.2f);
            t.Save(F("t.txt"));
            var u = LoadTimes.Load(F("t.txt"));
            Eq(14.2f, u.Last("Saves/scene/a.json"), "a"); Eq(5.5f, u.Last("Saves/scene/b.json"), "b"); Eq(null, u.Last("c"), "unknown");
        });
        Test("Times_ZeroFilledOrMissingFile_IsEmpty", () =>
        {
            File.WriteAllBytes(F("z.txt"), new byte[128]); // what a power cut leaves
            Eq(null, LoadTimes.Load(F("z.txt")).Last("x"), "zero-filled");
            Eq(null, LoadTimes.Load(F("nothere.txt")).Last("x"), "missing");
            File.WriteAllText(F("g.txt"), "abc\tSaves/x.json\n-3\tSaves/y.json\n12.5\n\t\n7.25\tSaves/ok.json\n");
            var g = LoadTimes.Load(F("g.txt"));
            Eq(null, g.Last("Saves/x.json"), "garbage seconds"); Eq(null, g.Last("Saves/y.json"), "negative"); Eq(7.25f, g.Last("Saves/ok.json"), "good line");
        });
        Test("Times_KeepsTheNewest200", () =>
        {
            var t = new LoadTimes();
            for (int i = 0; i < 250; i++) t.Record("s" + i, i + 1f);
            t.Save(F("m.txt"));
            var u = LoadTimes.Load(F("m.txt"));
            Eq(null, u.Last("s0"), "oldest dropped"); Eq(null, u.Last("s49"), "50th oldest dropped"); Eq(51f, u.Last("s50"), "kept"); Eq(250f, u.Last("s249"), "newest");
        });
        Test("Text_EstimateWhileBelowLastTime", () =>
        {
            string s = LoadText.During(12.3f, 21.6f, null, null, null);
            Has(s, "12 s", "elapsed"); Has(s, "last time 22 s", "last"); Has(s, "about 9 s left", "estimate");
        });
        Test("Text_NoEstimatePastLastTime", () =>
        {
            string s = LoadText.During(25f, 21.6f, null, null, null);
            Has(s, "25 s", "elapsed"); Has(s, "last time 22 s", "last"); Lacks(s, "left", "no estimate");
            Lacks(LoadText.During(3f, null, null, null, null), "last time", "first load of a scene");
        });
        Test("Text_PhaseOnlyWhenItIsNotVaMsOwnStatus", () =>
        {
            Lacks(LoadText.During(3f, null, "Loading Atom Person", "Loading Atom Person", null), "Loading Atom", "VaM shows it already");
            Has(LoadText.During(3f, null, "Settling physics", "Loading Atom Person", null), "Settling physics", "ours");
        });
        Test("Text_MissingPackagesTruncated", () =>
        {
            var m = new[] { "A.a.1", "B.b.2", "C.c.3", "D.d.4", "E.e.5", "F.f.6", "G.g.7", "H.h.8", "I.i.9" };
            string s = LoadText.During(3f, null, null, null, m);
            Has(s, "Missing packages (9)", "count"); Has(s, "A.a.1", "first"); Has(s, "F.f.6", "sixth"); Lacks(s, "G.g.7", "seventh"); Has(s, "+3 more", "rest");
            Lacks(LoadText.During(3f, null, null, null, new string[0]), "Missing", "none missing");
        });
        Test("Text_PhaseOnTheTimeLine_AndNoTimeWhenOff", () =>
        {
            string s = LoadText.During(3f, null, "Settling physics", "Loading Atom Person", null);
            Eq(1, s.Split('\n').Length, "one line"); Has(s, "3 s", "time"); Has(s, "Settling physics", "phase");
            string n = LoadText.During(3f, 9f, "Settling physics", "x", new[] { "A.a.1" }, false);
            Lacks(n, "3 s", "no time"); Lacks(n, "last time", "no estimate"); Has(n, "Settling physics", "phase kept"); Has(n, "A.a.1", "missing kept");
            Eq("", LoadText.During(3f, 9f, null, null, null, false), "nothing to show");
        });
        Test("Text_MaxNamesOnThePanel", () =>
        {
            string s = LoadText.During(3f, null, null, null, new[] { "A.a.1", "B.b.2", "C.c.3", "D.d.4" }, true, 3);
            Has(s, "C.c.3", "third"); Lacks(s, "D.d.4", "fourth"); Has(s, "+1 more", "rest");
        });
        Test("Text_Summary", () =>
        {
            Has(LoadText.Summary(14.24f, null), "Scene ready in 14.2 s", "time");
            Has(LoadText.Summary(14.24f, new[] { "A.a.1", "B.b.latest" }), "Missing packages (2): A.a.1, B.b.latest", "missing");
        });

        // ---- phases: packages -> atoms -> persons -> textures -> physics, then ready (settle, then fade) ----
        Test("Phases_FollowVaMsLoad", () =>
        {
            var p = new PhaseTracker();
            p.Begin(0f);
            Eq(LoadPhase.Packages, p.Phase, "start");
            p.Status("Pre-Restore", 1f); Eq(LoadPhase.Packages, p.Phase, "pre-restore is still packages");
            p.Status("Loading Atom Person", 2f); p.Slider(3f, 12f); Eq(LoadPhase.Atoms, p.Phase, "atoms"); Eq(0.25f, p.PhaseProgress, "slider fraction");
            p.Status("Restoring atom Person", 3f); p.Slider(9f, 12f); Eq(LoadPhase.Atoms, p.Phase, "restoring is atoms");
            p.Status("Waiting for async load from Character Load: Person", 4f); p.CharacterFlags(2); Eq(LoadPhase.Persons, p.Phase, "persons");
            p.CharacterFlags(1); Eq(0.5f, p.PhaseProgress, "one of two persons done");
            p.Status("Loading Atom Late", 4.5f); Eq(LoadPhase.Persons, p.Phase, "never backwards");
        });
        Test("Phases_TexturesPhysicsReady_SettleThenFade", () =>
        {
            var p = new PhaseTracker();
            p.Begin(0f); p.Status("Loading Atom A", 1f);
            p.Update(10f, false, 40, null, null);                  // VaM done, 40 images pending, no Stability, no SkinShader
            Eq(LoadPhase.Textures, p.Phase, "textures after VaM's load");
            p.Update(11f, false, 10, null, null); Eq(0.75f, p.PhaseProgress, "30 of 40 images");
            p.Update(12f, false, 0, true, null); Eq(LoadPhase.Physics, p.Phase, "Stability still settling");
            Eq(false, p.Ready, "not ready while settling");
            p.Update(13f, false, 0, false, false); Eq(false, p.Ready, "our skin not applied yet");
            p.Update(14f, false, 0, false, true); Eq(true, p.Ready, "settled, textures in, skin applied");
        });
        Test("Phases_ReadyWithoutTheOtherModules", () =>
        {
            var p = new PhaseTracker();
            p.Begin(0f); p.Update(5f, true, 3, null, null); Eq(false, p.Ready, "VaM still loading");
            p.Update(6f, false, 0, null, null); Eq(true, p.Ready, "no Stability / SkinShader: VaM done + images in");
        });
        Test("Phases_CoverTimesOut", () =>
        {
            var p = new PhaseTracker { MaxCoverSeconds = 20f };
            p.Begin(0f); p.Update(10f, false, 5, true, false);
            p.Update(29f, false, 5, true, false); Eq(false, p.Ready, "19 s after VaM");
            p.Update(30.5f, false, 5, true, false); Eq(true, p.Ready, "timed out 20 s after VaM's load"); Eq(true, p.TimedOut, "flag");
        });
        Test("Phases_Overall", () =>
        {
            var p = new PhaseTracker();
            p.Begin(0f); p.Status("Loading Atom A", 1f); p.Slider(6f, 12f);
            Eq(0.3f, p.Overall, "atoms half = (1 + 0.5) / 5");
        });
        // ---- overlay state file (plugin -> overlay process) and eased progress ----
        Test("State_RoundTrip_WithNewlinesAndLists", () =>
        {
            var s = new OverlayState { Seq = 7, Nonce = "n1", Visible = true, Mode = "show", Title = "TestScene", Creator = "Author", Step = "Atoms 5 of 18\nsecond line", Progress = 0.4f,
                LoadStartMs = 1700000000000L, LastSeconds = 16.5f, Missing = new[] { "A.b.1", "C|d.2" }, Trust = new string[0], Shots = new[] { @"C:\x\a.png" }, FadeSeconds = 0.6f, MaxSeconds = 75f };
            s.Save(F("state.txt"));
            var r = OverlayState.Load(F("state.txt"));
            Eq(7, r.Seq, "seq"); Eq("n1", r.Nonce, "nonce"); Eq(true, r.Visible, "visible"); Eq("Atoms 5 of 18\nsecond line", r.Step, "newline kept");
            Eq(2, r.Missing.Length, "missing"); Eq("C|d.2", r.Missing[1], "separator escaped"); Eq(0, r.Trust.Length, "empty list"); Eq(16.5f, r.LastSeconds, "last");
            Eq(1700000000000L, r.LoadStartMs, "start"); Eq(75f, r.MaxSeconds, "the overlay's own limit");
        });
        Test("State_BrokenFileIsNull", () =>
        {
            File.WriteAllBytes(F("z.txt"), new byte[40]);
            Eq(null, OverlayState.Load(F("z.txt")), "zero-filled"); Eq(null, OverlayState.Load(F("none.txt")), "missing");
        });
        // a scene whose last time is known: the line keeps moving while VaM's steps jump or stand still
        Test("Ease_KnownTime_NoStandstill", () =>
        {
            foreach (float last in new[] { 20f, 26f, 40f }) // the load takes 20 s; last time 20 / 26 / 40
            {
                var e = new ProgressEase(); float prev = 0f, still = 0f, longest = 0f, behind = 0f;
                for (int i = 1; i < 1200; i++) // 60 Hz; the steps of a recorded Scene A load (all atoms early, then one long wait)
                {
                    float t = i / 60f, real = t < 1f ? 0f : t < 8f ? 0.2f + 0.05f * (t - 1f) / 7f : t < 12f ? 0.4f : t < 18f ? 0.41f : 0.6f + 0.15f * (t - 18f);
                    float v = e.Step(1f / 60f, real, t, last, false);
                    still = (v - prev) * 60f < 0.01f ? still + 1f / 60f : 0f; longest = Math.Max(longest, still); prev = v; // slower than 1 % per second
                    if (last == 20f) behind = Math.Max(behind, t / 20f - v);
                }
                if (longest > 0.5f) throw new Exception("stood still for " + longest + " s (last time " + last + " s)");
                if (behind > 0.17f) throw new Exception("behind the clock by " + behind);
            }
        });
        Test("Ease_KnownTime_ALoadThatHangsIsNotNearlyDone", () =>
        {
            var e = new ProgressEase(); float prev = 0f;
            for (int i = 1; i <= 600; i++) { float v = e.Step(0.1f, 0.3f, i * 0.1f, 20f, false); if (v < prev) throw new Exception("went back"); prev = v; }
            if (prev > 0.3f + ProgressEase.HeadroomKnown + 1e-4f) throw new Exception("ran ahead of reality: " + prev);
        });
        Test("Ease_NeverStuck_NeverAheadOfReality_NeverBack", () =>
        {
            var e = new ProgressEase();
            float last = 0f;
            for (int i = 1; i <= 600; i++) // 60 s at 10 Hz, VaM's real progress frozen at 0.3 (a long freeze), first load of the scene
            {
                float v = e.Step(0.1f, 0.3f, i * 0.1f, -1f, false);
                if (v < last) throw new Exception("went back at " + i);
                if (v > 0.3f + ProgressEase.Headroom + 1e-4f) throw new Exception("ran ahead of reality: " + v);
                last = v;
            }
            if (last < 0.3f) throw new Exception("never reached reality: " + last);
            float before = last; e.Step(0.1f, 0.3f, 60.1f, -1f, false);
            Eq(true, e.Value >= before, "still not back");
        });
        Test("Ease_MovesDuringAFreeze_AndFinishesOnReady", () =>
        {
            var e = new ProgressEase();
            e.Step(0.1f, 0.5f, 5f, 20f, false);
            float a = e.Value; for (int i = 0; i < 20; i++) e.Step(0.1f, 0.5f, 5f + i * 0.1f, 20f, false);
            Eq(true, e.Value > a, "creeps on while nothing new comes");
            for (int i = 0; i < 40; i++) e.Step(0.1f, 0.6f, 8f, 20f, true);
            Eq(true, e.Value > 0.999f, "ready -> 1");
        });
        Test("Png_RoundTrip_FlipsBottomUpRows", () =>
        {
            // 3x2 RGB, rows bottom-up as the GPU gives them: bottom row red,green,blue; top row white,black,grey
            var rgb = new byte[] { 255,0,0, 0,255,0, 0,0,255,   255,255,255, 0,0,0, 128,128,128 };
            PngWriter.Write(F("t.png"), 3, 2, rgb, true);
            var b = File.ReadAllBytes(F("t.png"));
            Eq(0x89, (int)b[0], "signature"); Eq((byte)'P', b[1], "P");
            var px = DecodePng(b, out int w, out int h);
            Eq(3, w, "w"); Eq(2, h, "h");
            Eq(255, (int)px[0], "top-left is white (the GPU's top row)"); Eq(128, (int)px[6], "top-right grey");
            Eq(255, (int)px[9], "bottom-left red"); Eq(0, (int)px[10], "red g"); Eq(255, (int)px[17], "bottom-right blue");
        });
        // ---- the cover always ends, starts only on an edge, restarts for a second load ----
        Test("Phases_CoverEndsEvenWhileVaMNeverFinishes", () =>
        {
            var p = new PhaseTracker { MaxTotalSeconds = 300f }; p.Begin(10f);
            p.Update(200f, true, 0, null, null); Eq(false, p.Ready, "still loading at 190 s");
            p.Update(311f, true, 0, null, null); Eq(true, p.Ready, "ended"); Eq(true, p.TimedOut, "timed out"); Eq(true, p.EndedWhileLoading, "VaM never finished");
        });
        Test("Phases_ProgressNeverGoesBack", () =>
        {
            var p = new PhaseTracker(); p.Begin(0f);
            p.Status("Waiting for async load from X", 1f);
            p.CharacterFlags(3); p.CharacterFlags(1); float a = p.PhaseProgress;
            p.CharacterFlags(2); Eq(a, p.PhaseProgress, "a new hold flag does not move the bar back");
            var q = new PhaseTracker(); q.Begin(0f);
            q.Update(1f, false, 10, null, null); q.Update(2f, false, 5, null, null); float b = q.PhaseProgress;
            q.Update(3f, false, 8, null, null); Eq(b, q.PhaseProgress, "more images queued: the bar stays");
        });
        Test("Phases_OverallBelowOneUntilReady", () =>
        {
            var p = new PhaseTracker(); p.Begin(0f);
            p.Update(1f, false, 0, true, null);
            Eq(true, p.Overall < 1f, "settling: not full");
            p.Update(2f, false, 0, false, true); Eq(1f, p.Overall, "ready = full");
        });
        Test("Gate_StartsOnRisingEdgesOnly", () =>
        {
            var g = new LoadGate();
            Eq(LoadEdge.Start, g.Step(false, true, true), "VaM and Stability start a load");
            Eq(LoadEdge.None, g.Step(true, true, true), "same load");
            Eq(LoadEdge.None, g.Step(true, false, true), "VaM done, settling");
            Eq(LoadEdge.None, g.Step(false, false, true), "cover ended by its limit, Active stuck true: no new cover");
            Eq(LoadEdge.None, g.Step(false, false, false), "Active off");
            Eq(LoadEdge.Start, g.Step(false, false, true), "Active rises again = a new load");
            var h = new LoadGate();
            Eq(LoadEdge.Start, h.Step(false, true, null), "VaM alone (no Stability)");
            Eq(LoadEdge.None, h.Step(false, true, null), "cover dropped (Esc) while VaM still loads: not again");
        });
        // the cover was taken down in the load's first frame (a stale VaM prompt); Stability's flag rising one frame
        // later in the same VaM load must not bring it back
        Test("Gate_StabilityRiseInsideARunningVaMLoad_IsNotANewLoad", () =>
        {
            var g = new LoadGate();
            Eq(LoadEdge.Start, g.Step(false, true, false), "VaM starts loading");
            Eq(LoadEdge.None, g.Step(false, true, true), "cover dropped, then Stability's Active rises in the same load");
            Eq(LoadEdge.None, g.Step(false, false, false), "load over");
            Eq(LoadEdge.Start, g.Step(false, false, true), "a real new load led by Stability still starts");
        });
        Test("Gate_SecondVaMLoadInsideTheCover_Restarts", () =>
        {
            var g = new LoadGate();
            Eq(LoadEdge.Start, g.Step(false, false, true), "Stability first");
            Eq(LoadEdge.None, g.Step(true, true, true), "VaM's flag a frame later = the same load");
            Eq(LoadEdge.None, g.Step(true, false, true), "VaM done, settling");
            Eq(LoadEdge.Restart, g.Step(true, true, true), "another scene loads while ours is up");
            Eq(LoadEdge.None, g.Step(true, true, true), "that load goes on");
        });
        // ---- the overlay's answer carries its list's token; Esc drops the cover ----
        Test("Answer_CarriesTheListToken_AndOnlyForThisLoad", () =>
        {
            AnswerFile.Write(F("answer.txt"), "n1", "AllowAlways", 4);
            Eq("AllowAlways@4", AnswerFile.Take(F("answer.txt"), "n1"), "with its list token");
            Eq(false, File.Exists(F("answer.txt")), "taken");
            AnswerFile.Write(F("answer.txt"), "n1", "AllowAlways", 4);
            Eq(null, AnswerFile.Take(F("answer.txt"), "n2"), "another load's answer is dropped");
            Eq(false, File.Exists(F("answer.txt")), "and deleted");
            File.WriteAllText(F("answer.txt"), "nonce=n1\nanswer=AllowAlways\n");
            Eq(null, AnswerFile.Take(F("answer.txt"), "n1"), "no token: no answer");
            File.WriteAllText(F("answer.txt"), "nonce=n1\nanswer=AllowAlways\ntoken=-1\n");
            Eq(null, AnswerFile.Take(F("answer.txt"), "n1"), "bad token: no answer");
            AnswerFile.Write(F("answer.txt"), "n1", AnswerFile.Escape, 0);
            Eq(AnswerFile.Escape, AnswerFile.Take(F("answer.txt"), "n1"), "Esc pressed in the overlay");
            Eq(null, AnswerFile.Take(F("answer.txt"), "n1"), "nothing left");
        });
        Test("State_TrustListTokenAndRest_RoundTrip", () =>
        {
            var s = new OverlayState { Seq = 1, Trust = new[] { "A.a.1", "B.b.2" }, TrustToken = 12, TrustMore = 3 };
            s.Save(F("state2.txt"));
            var r = OverlayState.Load(F("state2.txt"));
            Eq(2, r.Trust.Length, "list"); Eq(12, r.TrustToken, "token"); Eq(3, r.TrustMore, "more after these");
        });
        Test("State_SavedWhileTheOverlayReads", () =>
        {
            new OverlayState { Seq = 1, Title = "one" }.Save(F("state3.txt"));
            using (var reader = OverlayState.OpenForReading(F("state3.txt")))
            {
                Eq(true, new OverlayState { Seq = 2, Title = "two" }.TrySave(F("state3.txt")), "the plugin's write is not blocked by the overlay's read");
            }
            Eq("two", OverlayState.Load(F("state3.txt")).Title, "new state there");
        });
        Test("ShotRule_OnlyANewViewCounts", () =>
        {
            double[] p = { 0, 1.6, 0 }, f = { 0, 0, 1 };
            Eq(false, ShotRule.Different(p, f, new double[] { 0.1, 1.6, 0.1 }, f), "moved 14 cm, same direction");
            Eq(true, ShotRule.Different(p, f, new double[] { 0.5, 1.6, 0 }, f), "moved 50 cm");
            Eq(true, ShotRule.Different(p, f, p, new double[] { 0.5, 0, 0.866 }), "turned 30 deg");
            Eq(false, ShotRule.Different(p, f, p, new double[] { 0.17, 0, 0.985 }), "turned 10 deg");
            Eq(true, ShotRule.Different(null, null, p, f), "first shot");
        });
        _dir = Path.Combine(Path.GetTempPath(), "vamperf_smartloading_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        int failed = 0;
        foreach (var t in Tests)
        {
            try { t.Value(); Console.WriteLine("PASS " + t.Key); }
            catch (Exception e) { failed++; Console.WriteLine("FAIL " + t.Key + ": " + e.Message); }
        }
        try { Directory.Delete(_dir, true); } catch { }
        Console.WriteLine((Tests.Count - failed) + " passed, " + failed + " failed");
        return failed;
    }
}
