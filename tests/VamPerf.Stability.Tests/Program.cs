using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using VamPerf.Stability;

// Tiny test runner (no packages): each test throws on failure; exit code = number of failures.
internal static class Program
{
    private static readonly List<KeyValuePair<string, Action>> Tests = new List<KeyValuePair<string, Action>>();
    private static void Test(string name, Action body) { Tests.Add(new KeyValuePair<string, Action>(name, body)); }
    private static void Eq(object expected, object actual, string what)
    {
        if (!Equals(expected, actual)) throw new Exception(what + ": expected " + expected + ", got " + actual);
    }
    private static PackageRef Ref(string id)
    {
        var d = new Dictionary<string, PackageRef>();
        PackageRefs.Add(d, id + ":/Custom/x.vam");
        foreach (var r in d.Values) return r;
        throw new Exception("not parsed: " + id);
    }

    private static void InTempFolder(Action<string> body)
    {
        string dir = Path.Combine(Path.GetTempPath(), "VamPerfTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { body(dir); } finally { Directory.Delete(dir, true); }
    }

    private static int Main()
    {
        Test("Parse_PackagePaths", () =>
        {
            string g, s;
            Eq(true, PackageRefs.TryParse("Author.TestScene.1:/Saves/scene/Author/TestScene.json", out g, out s), "exact");
            Eq("Author.TestScene", g, "group"); Eq("1", s, "spec");
            Eq(true, PackageRefs.TryParse("A B.My-Pack_2.latest:/Custom/Hair/x.vam", out g, out s), "latest");
            Eq("A B.My-Pack_2", g, "group with space"); Eq("latest", s, "spec latest");
            Eq(true, PackageRefs.TryParse("a.b.min12:/x", out g, out s), "min"); Eq("min12", s, "spec min");
        });
        Test("Parse_IgnoresOtherValues", () =>
        {
            string g, s;
            foreach (string v in new[] { "", null, "SELF:/Custom/x.vam", "Custom/Clothing/a.b.1/x.vam", "C:/Games/a.b.1/x", "http://a.b.1:/x",
                                         "a.b.1", "a.b.c:/x", "a.1:/x", "0.5", "a.b.1:x", "Saves/scene/a.b.1:/x", "a.b.c.1:/x" })
                Eq(false, PackageRefs.TryParse(v, out g, out s), "value '" + v + "'");
        });
        Test("Add_CountsPerPackageAndKeepsFirstExample", () =>
        {
            var d = new Dictionary<string, PackageRef>();
            PackageRefs.Add(d, "a.b.1:/Custom/one.vam");
            PackageRefs.Add(d, "a.b.1:/Custom/two.vam");
            PackageRefs.Add(d, "a.b.latest:/Custom/three.vam");
            PackageRefs.Add(d, "plain text");
            Eq(2, d.Count, "packages"); Eq(2, d["a.b.1"].Count, "count"); Eq("a.b.1:/Custom/one.vam", d["a.b.1"].Example, "example");
        });
        Test("Resolve_Exact", () =>
        {
            var r = Ref("a.b.3"); PackageRefs.Resolve(r, new[] { 1, 3 }, new[] { 1, 3 }); Eq(RefState.Ok, r.State, "installed"); Eq(3, r.ResolvedVersion, "version");
            r = Ref("a.b.2"); PackageRefs.Resolve(r, new[] { 1, 3 }, new[] { 1, 3 }); Eq(RefState.Substituted, r.State, "other version"); Eq(3, r.ResolvedVersion, "newest enabled");
            r = Ref("a.b.3"); PackageRefs.Resolve(r, new[] { 1, 3 }, new[] { 1 }); Eq(RefState.Substituted, r.State, "exact one disabled"); Eq(1, r.ResolvedVersion, "newest enabled is 1");
            r = Ref("a.b.3"); PackageRefs.Resolve(r, new[] { 1, 3 }, new int[0]); Eq(RefState.Disabled, r.State, "all disabled");
            r = Ref("a.b.3"); PackageRefs.Resolve(r, null, null); Eq(RefState.Missing, r.State, "not installed");
        });
        Test("Resolve_Latest", () =>
        {
            var r = Ref("a.b.latest"); PackageRefs.Resolve(r, new[] { 1, 3 }, new[] { 1 }); Eq(RefState.Ok, r.State, "enabled one"); Eq(1, r.ResolvedVersion, "newest ENABLED");
            r = Ref("a.b.latest"); PackageRefs.Resolve(r, new[] { 1 }, new int[0]); Eq(RefState.Disabled, r.State, "disabled");
            r = Ref("a.b.latest"); PackageRefs.Resolve(r, new int[0], new int[0]); Eq(RefState.Missing, r.State, "missing");
        });
        Test("Resolve_Min", () =>
        {
            var r = Ref("a.b.min2"); PackageRefs.Resolve(r, new[] { 1, 3, 5 }, new[] { 1, 3, 5 }); Eq(RefState.Ok, r.State, "ok"); Eq(3, r.ResolvedVersion, "lowest version >= 2");
            r = Ref("a.b.min6"); PackageRefs.Resolve(r, new[] { 1, 3, 5 }, new[] { 1, 3, 5 }); Eq(RefState.Missing, r.State, "all too old");
            r = Ref("a.b.min2"); PackageRefs.Resolve(r, new[] { 3 }, new int[0]); Eq(RefState.Disabled, r.State, "disabled");
            r = Ref("a.b.min5"); PackageRefs.Resolve(r, new[] { 1, 7 }, new[] { 1 }); Eq(RefState.Disabled, r.State, "new enough version is there but switched off");
            r = Ref("a.b.min5"); PackageRefs.Resolve(r, new[] { 1, 3 }, new int[0]); Eq(RefState.Missing, r.State, "all disabled AND all too old = missing");
            r = Ref("a.b.min2"); PackageRefs.Resolve(r, null, null); Eq(RefState.Missing, r.State, "missing");
        });
        Test("Resolve_HugeNumbersDoNotThrow", () =>
        {
            var r = Ref("a.b.99999999999999999999"); PackageRefs.Resolve(r, new[] { 1 }, new[] { 1 }); Eq(RefState.Substituted, r.State, "exact"); Eq(1, r.ResolvedVersion, "newest enabled");
            r = Ref("a.b.99999999999999999999"); PackageRefs.Resolve(r, null, null); Eq(RefState.Missing, r.State, "exact, nothing installed");
            r = Ref("a.b.min99999999999999999999"); PackageRefs.Resolve(r, new[] { 1 }, new[] { 1 }); Eq(RefState.Missing, r.State, "min");
        });
        Test("Report_MissingFirst_OkLeftOut", () =>
        {
            var d = new Dictionary<string, PackageRef>();
            foreach (string v in new[] { "ok.pkg.1:/a", "sub.pkg.2:/a", "gone.pkg.1:/a", "gone.pkg.1:/b", "off.pkg.latest:/a", "old.pkg.min9:/a" }) PackageRefs.Add(d, v);
            PackageRefs.Resolve(d["ok.pkg.1"], new[] { 1 }, new[] { 1 });
            PackageRefs.Resolve(d["sub.pkg.2"], new[] { 5 }, new[] { 5 });
            PackageRefs.Resolve(d["gone.pkg.1"], null, null);
            PackageRefs.Resolve(d["off.pkg.latest"], new[] { 1 }, new int[0]);
            PackageRefs.Resolve(d["old.pkg.min9"], new[] { 1 }, new[] { 1 });
            int m, off, sub;
            var lines = PackageRefs.Report(d.Values, out m, out off, out sub);
            Eq(2, m, "missing"); Eq(1, off, "disabled"); Eq(1, sub, "substituted"); Eq(4, lines.Count, "lines");
            Eq(true, lines[0].StartsWith("gone.pkg.1  MISSING  (2 references, e.g. gone.pkg.1:/a)"), "first line: " + lines[0]);
            Eq(true, lines[1].StartsWith("old.pkg.min9  MISSING (needs version 9 or newer)"), "second line: " + lines[1]);
            Eq(true, lines[2].StartsWith("off.pkg.latest  DISABLED"), "third line: " + lines[2]);
            Eq(true, lines[3].StartsWith("sub.pkg.2  other version used: sub.pkg.5  (1 reference, "), "fourth line: " + lines[3]);
        });
        Test("Explosion_NeedsTwoStepsInARow", () =>
        {
            var w = new ExplosionWatch();
            Eq(false, w.Step(0.00f, true, false), "first fast step");
            Eq(false, w.Step(0.01f, false, false), "calm again");
            Eq(false, w.Step(0.02f, true, false), "fast once more: count started over");
            Eq(true, w.Step(0.03f, true, false), "second fast step in a row");
            Eq(1, w.Resets, "resets");
        });
        Test("Explosion_NotANumberAtOnce_ThenCooldown", () =>
        {
            var w = new ExplosionWatch();
            Eq(true, w.Step(1f, false, true), "NaN resets at once");
            Eq(false, w.Step(1.5f, true, true), "inside the cooldown");
            Eq(false, w.Step(2.9f, true, false), "still inside");
            Eq(false, w.Step(3.1f, true, false), "after the cooldown: first step");
            Eq(true, w.Step(3.2f, true, false), "second step");
        });
        Test("Explosion_GivesUpAfterThreeResetsInTheWindow", () =>
        {
            var w = new ExplosionWatch();
            Eq(true, w.Step(0f, false, true), "1"); Eq(true, w.Step(3f, false, true), "2"); Eq(true, w.Step(6f, false, true), "3");
            Eq(false, w.Step(9f, false, true), "4th within 15 s: give up"); Eq(true, w.GaveUp, "gave up");
            Eq(false, w.Step(30f, false, true), "paused for 30 s");
            Eq(true, w.Step(39.5f, false, true), "watching again"); Eq(false, w.GaveUp, "flag cleared");
        });
        Test("Explosion_OldResetsLeaveTheWindow", () =>
        {
            var w = new ExplosionWatch();
            Eq(true, w.Step(0f, false, true), "1"); Eq(true, w.Step(10f, false, true), "2"); Eq(true, w.Step(20f, false, true), "3");
            Eq(true, w.Step(30f, false, true), "4: only two of the earlier ones are within 15 s"); Eq(false, w.GaveUp, "no give-up");
        });
        Test("SoftStart_Limit", () =>
        {
            Eq(0.2f, SoftStart.Limit(0f, 2f, 0.2f, 5f), "start");
            Eq(0.2f + 4.8f * 0.25f, SoftStart.Limit(1f, 2f, 0.2f, 5f), "half way (quadratic)");
            Eq(-1f, SoftStart.Limit(2f, 2f, 0.2f, 5f), "over = no limit");
            Eq(-1f, SoftStart.Limit(0f, 0f, 0.2f, 5f), "off");
        });
        Test("Autosave_Slots", () =>
        {
            Eq("autosave_3.json", AutosaveSlots.Name(3), "name");
            Eq(1, AutosaveSlots.Next(new long[] { 0, 0, 0 }), "empty: first");
            Eq(2, AutosaveSlots.Next(new long[] { 50, 0, 40 }), "first free slot");
            Eq(3, AutosaveSlots.Next(new long[] { 50, 60, 40 }), "oldest");
        });
        Test("Autosave_SlotOfFile", () =>
        {
            bool tmp;
            Eq(4, AutosaveSlots.SlotOf("autosave_4.json", out tmp), "a slot, whatever Slots says now"); Eq(false, tmp, "not a .tmp");
            Eq(12, AutosaveSlots.SlotOf("autosave_12.json.tmp", out tmp), "its .tmp"); Eq(true, tmp, "a .tmp");
            foreach (string f in new[] { "autosave_0.json", "autosave_-1.json", "autosave_04.json", "autosave_4.jpg", "autosave_4.json.fav", "autosave_x.json", "autosave_.json", "autosave_4.old.json", "recovered_20261213_182400.json", "autosave_99999999999.json" })
                Eq(0, AutosaveSlots.SlotOf(f, out tmp), f);
        });
        Test("Autosave_LoweredSlotsHideNothing", () => InTempFolder(dir =>
        {
            // Slots was 5, the user set 2, then a power cut: the newest autosave of that session is in slot 4
            var t = new DateTime(2026, 12, 20, 12, 0, 0);
            foreach (int i in new[] { 1, 2, 3, 4 }) { string f = Path.Combine(dir, AutosaveSlots.Name(i)); File.WriteAllText(f, "{}"); File.SetLastWriteTime(f, t.AddMinutes(i)); }
            File.WriteAllText(Path.Combine(dir, "autosave_5.json"), "{ cut off"); File.SetLastWriteTime(Path.Combine(dir, "autosave_5.json"), t.AddMinutes(9));
            File.WriteAllText(Path.Combine(dir, "autosave_4.jpg"), "x");
            RecoveryPlan p = AutosaveRecovery.Plan(AutosaveRecovery.Files(dir), true, t.Ticks, t.AddHours(1).Ticks, TimeSpan.FromDays(2).Ticks);
            Eq(4, p.RecoverSlot, "the newest whole one"); Eq(t.AddMinutes(4).Ticks, p.RecoverTicks, "its time");
            Eq(0, AutosaveRecovery.Files(Path.Combine(dir, "none")).Count, "no autosave folder yet");
        }));

        Test("TextureKey_SameFileOfVamsTextureCache", () =>
        {
            // VaM names a texture cache file by the image's file name and options: the same file in two packages (or folders) is one cache file
            string a = TextureKey.Of("A.Look.1:/Custom/Atom/Person/Textures/x/FaceD.jpg", "A.Look.1:/Custom/Atom/Person/Textures/x/FaceD.jpg:C");
            Eq("FaceD.jpg:C", a, "file name + options");
            Eq(a, TextureKey.Of("B.Look.2:/Custom/y/FaceD.jpg", "B.Look.2:/Custom/y/FaceD.jpg:C"), "another package");
            Eq(a, TextureKey.Of("Custom\\y\\FaceD.jpg", "Custom\\y\\FaceD.jpg:C"), "backslashes");
            Eq("FaceD.jpg", TextureKey.Of("FaceD.jpg", "FaceD.jpg"), "no folder, no options");
            Eq("FaceN.jpg:C:L:N", TextureKey.Of("a/FaceN.jpg", "a/FaceN.jpg:C:L:N"), "other options = another cache file");
        });
        Test("Recovered_NewestFiveStay_OlderOnesGoAfterTwoWeeks", () => InTempFolder(dir =>
        {
            var now = new DateTime(2026, 12, 24, 12, 0, 0);
            Action<string, double> make = (name, daysOld) => { string f = Path.Combine(dir, name); File.WriteAllText(f, "{}"); File.SetLastWriteTime(f, now.AddDays(-daysOld)); };
            for (int i = 1; i <= 8; i++) make(RecoveredCopies.Name(now.AddDays(-20 - i)), 8 + i); // autosaves of 21..28 days ago, copied 9..16 days ago
            Eq("recovered_20261203_120000.json", RecoveredCopies.Name(now.AddDays(-21)), "name");
            var gone = RecoveredCopies.Prune(dir, now);
            Eq(RecoveredCopies.Name(now.AddDays(-28)) + "," + RecoveredCopies.Name(now.AddDays(-27)), string.Join(",", gone.ToArray()), "of the three oldest, the two copied more than two weeks ago");
            Eq(6, Directory.GetFiles(dir).Length, "left");
            Eq(1, RecoveredCopies.Prune(dir, now.AddDays(30)).Count, "a month later the third goes"); Eq(5, Directory.GetFiles(dir).Length, "the newest five always stay");
            Eq(0, RecoveredCopies.Prune(dir, now.AddDays(3000)).Count, "however old they get");
        }));
        Test("Recovered_ManyCrashesInOneDayKeepEverything", () => InTempFolder(dir =>
        {
            var now = new DateTime(2026, 12, 24, 23, 0, 0);
            for (int i = 0; i < 12; i++) { string f = Path.Combine(dir, RecoveredCopies.Name(now.AddHours(-i))); File.WriteAllText(f, "{}"); File.SetLastWriteTime(f, now.AddHours(-i)); }
            Eq(0, RecoveredCopies.Prune(dir, now).Count, "nobody may have looked at them yet");
            // the clock was wrong when this one was saved: the oldest by name, but made just now
            string odd = Path.Combine(dir, RecoveredCopies.Name(new DateTime(2020, 1, 1))); File.WriteAllText(odd, "{}"); File.SetLastWriteTime(odd, now);
            Eq(0, RecoveredCopies.Prune(dir, now).Count, "the one just made stays");
        }));
        Test("Recovered_WhatTheUserTouchedStays", () => InTempFolder(dir =>
        {
            var now = new DateTime(2026, 12, 24, 12, 0, 0);
            Action<string> old = name => { string f = Path.Combine(dir, name); File.WriteAllText(f, "{}"); File.SetLastWriteTime(f, now.AddDays(-60)); };
            for (int i = 0; i < 8; i++) old(RecoveredCopies.Name(now.AddDays(-60 - i)));
            old(RecoveredCopies.Name(now.AddDays(-67)).Replace(".json", ".jpg"));   // saved over with VaM: that writes a picture
            old(RecoveredCopies.Name(now.AddDays(-66)) + ".fav");                   // marked as a favourite in VaM's browser
            foreach (string n in new[] { "recovered_my room.json", "recovered_20261001_1200.json", "autosave_1.json", "my scene.json" }) old(n);
            var gone = RecoveredCopies.Prune(dir, now);
            Eq(RecoveredCopies.Name(now.AddDays(-65)), string.Join(",", gone.ToArray()), "of the three oldest only the untouched one goes");
            Eq(13, Directory.GetFiles(dir).Length, "everything else is left");
        }));

        Test("Recovery_LooksComplete", () =>
        {
            byte[] open = Encoding.ASCII.GetBytes("\r\n{ \"atoms\" : ["), close = Encoding.ASCII.GetBytes("] }\n ");
            Eq(true, AutosaveRecovery.LooksComplete(open, close, 100), "a scene file");
            Eq(true, AutosaveRecovery.LooksComplete(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'{' }, close, 100), "with a UTF-8 mark");
            Eq(false, AutosaveRecovery.LooksComplete(new byte[64], new byte[64], 64), "zero-filled (power cut)");
            Eq(false, AutosaveRecovery.LooksComplete(open, Encoding.ASCII.GetBytes("\"id\" : \"Per"), 100), "cut off");
            Eq(false, AutosaveRecovery.LooksComplete(open, new byte[] { (byte)'}', 0, 0 }, 100), "zeros at the end");
            Eq(false, AutosaveRecovery.LooksComplete(Encoding.ASCII.GetBytes("[1]"), Encoding.ASCII.GetBytes("[1]"), 3), "not an object");
            Eq(false, AutosaveRecovery.LooksComplete(new byte[0], new byte[0], 0), "empty");
        });
        Test("Recovery_TmpFiles", () =>
        {
            var files = new List<SlotFile> {
                new SlotFile { Slot = 1, TimeTicks = 10, Complete = true }, new SlotFile { Slot = 1, IsTmp = true, TimeTicks = 20, Complete = true },   // cut between flush and rename: the .tmp is the newer save
                new SlotFile { Slot = 2, IsTmp = true, TimeTicks = 30, Complete = true },                                                                // slot gone, new file whole
                new SlotFile { Slot = 3, IsTmp = true, TimeTicks = 40, Complete = false },                                                               // cut-off write, slot gone
                new SlotFile { Slot = 4, TimeTicks = 50, Complete = true }, new SlotFile { Slot = 4, IsTmp = true, TimeTicks = 60, Complete = false },   // cut-off write beside its slot
                new SlotFile { Slot = 5, TimeTicks = 70, Complete = true }, new SlotFile { Slot = 5, IsTmp = true, TimeTicks = 65, Complete = true },    // older than its slot
                new SlotFile { Slot = 6, TimeTicks = 90, Complete = false }, new SlotFile { Slot = 6, IsTmp = true, TimeTicks = 80, Complete = true } }; // the slot itself is damaged
            RecoveryPlan p = AutosaveRecovery.Plan(files, false, 0, 100, 1000);
            Eq("3,4,5", string.Join(",", p.DeleteTmp.ConvertAll(x => x.ToString()).ToArray()), "deleted .tmp");
            Eq("1,2,6", string.Join(",", p.RenameTmp.ConvertAll(x => x.ToString()).ToArray()), "renamed .tmp");
            Eq(0, p.RecoverSlot, "no marker = nothing to recover");
            files.RemoveRange(2, files.Count - 2);
            p = AutosaveRecovery.Plan(files, true, 5, 100, 1000);
            Eq(1, p.RecoverSlot, "slot 1 is recovered"); Eq(20L, p.RecoverTicks, "with the newer content of its .tmp");
        });
        Test("Recovery_NewestCompleteSlotOfThatSession", () =>
        {
            var files = new List<SlotFile> {
                new SlotFile { Slot = 1, TimeTicks = 50, Complete = true },    // from an older session
                new SlotFile { Slot = 2, TimeTicks = 120, Complete = true },
                new SlotFile { Slot = 3, TimeTicks = 150, Complete = false },  // the newest, but zero-filled
                new SlotFile { Slot = 4, IsTmp = true, TimeTicks = 140, Complete = true } }; // complete .tmp without its slot: counts after the rename
            RecoveryPlan p = AutosaveRecovery.Plan(files, true, 100, 200, 1000);
            Eq(4, p.RecoverSlot, "the completed .tmp is the newest complete one"); Eq(140L, p.RecoverTicks, "its time");
            files.RemoveAt(3);
            p = AutosaveRecovery.Plan(files, true, 100, 200, 1000);
            Eq(2, p.RecoverSlot, "the damaged newest slot is passed over");
            p = AutosaveRecovery.Plan(files, true, 130, 200, 1000);
            Eq(0, p.RecoverSlot, "nothing complete since that session began"); Eq(true, p.Why.Length > 0, "says why");
        });
        Test("Recovery_MarkerRules", () =>
        {
            var files = new List<SlotFile> { new SlotFile { Slot = 1, TimeTicks = 120, Complete = true } };
            Eq(0, AutosaveRecovery.Plan(files, false, 100, 200, 1000).RecoverSlot, "no marker");
            Eq(0, AutosaveRecovery.Plan(files, true, 0, 200, 1000).RecoverSlot, "marker time unreadable: never 'any autosave'");
            RecoveryPlan old = AutosaveRecovery.Plan(files, true, 100, 5000, 1000);
            Eq(1, old.RecoverSlot, "marker older than the limit: the work is still kept"); Eq(true, old.TooOld, "but not loaded by itself");
            RecoveryPlan fresh = AutosaveRecovery.Plan(files, true, 100, 200, 1000);
            Eq(1, fresh.RecoverSlot, "fresh marker"); Eq(false, fresh.TooOld, "fresh marker may load");
        });
        Test("SafeFile_ReplacesInOneStep", () => InTempFolder(dir =>
        {
            string f = Path.Combine(dir, "autosave_1.json");
            SafeFile.Save(f, Encoding.ASCII.GetBytes("{1}"));
            Eq("{1}", File.ReadAllText(f), "new file");
            SafeFile.Save(f, Encoding.ASCII.GetBytes("{2}"));
            Eq("{2}", File.ReadAllText(f), "replaced"); Eq(false, File.Exists(f + ".tmp"), "no .tmp left");
        }));
        Test("SafeFile_FailedRenameLosesNothing", () => InTempFolder(dir =>
        {
            string f = Path.Combine(dir, "autosave_1.json");
            File.WriteAllText(f, "{old}");
            bool threw = false;
            // another program (a virus scanner) holds the old file, then the new one, and does not let it be renamed
            using (new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                try { SafeFile.Save(f, Encoding.ASCII.GetBytes("{new}")); } catch (IOException) { threw = true; }
            Eq(true, threw, "reported"); Eq("{old}", File.ReadAllText(f), "the old save");
            Eq("{new}", File.Exists(f + ".tmp") ? File.ReadAllText(f + ".tmp") : "gone", "the finished new save");
            threw = false;
            using (new FileStream(f + ".tmp", FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                try { SafeFile.Replace(f + ".tmp", f); } catch (IOException) { threw = true; }
            Eq(true, threw, "reported (new file held)"); Eq("{old}", File.Exists(f) ? File.ReadAllText(f) : "gone", "the old save (new file held)");
            SafeFile.Replace(f + ".tmp", f);
            Eq("{new}", File.ReadAllText(f), "later the rename works");
        }));
        Test("SafeFile_FailedWriteLeavesTheOldFile", () => InTempFolder(dir =>
        {
            string f = Path.Combine(dir, "autosave_1.json");
            File.WriteAllText(f, "{old}");
            bool threw = false;
            using (new FileStream(f + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
                try { SafeFile.Save(f, new byte[3]); } catch (IOException) { threw = true; }
            Eq(true, threw, "reported"); Eq("{old}", File.ReadAllText(f), "the old save");
        }));
        Test("StartGate_AfterVamsOwnStartScene", () =>
        {
            var g = new StartGate();
            Eq(false, g.Step(false, false, true, 1, 0f), "VaM is up");
            Eq(false, g.Step(true, true, false, 4, 0.1f), "its own start scene loads");
            Eq(false, g.Step(false, true, true, 200, 13f), "the load has ended");
            Eq(false, g.Step(false, true, true, 260, 14f), "60 frames, but not 1.5 s");
            Eq(true, g.Step(false, true, true, 400, 14.5f), "60 frames and 1.5 s"); Eq(false, g.Dropped, "not dropped");
        });
        Test("StartGate_StartScreenLoadsNothing", () =>
        {
            var g = new StartGate();
            Eq(false, g.Step(false, false, false, 1, 0f), "VaM is not ready yet, or asks something");
            Eq(false, g.Step(false, false, false, 900, 60f), "however long that takes");
            Eq(false, g.Step(false, false, true, 901, 60.1f), "the start screen is up");
            Eq(true, g.Step(false, false, true, 1200, 61.6f), "no load comes: ours starts by itself");
        });
        Test("StartGate_AnyOtherLoadWins", () =>
        {
            var g = new StartGate();
            Eq(false, g.Step(false, false, true, 1, 0f), "the start screen is up");
            Eq(false, g.Step(true, false, false, 20, 0.5f), "the user opens a scene"); Eq(true, g.Dropped, "first load is the user's: dropped");
            Eq(false, g.Step(false, false, true, 900, 60f), "never loads over it");
            g = new StartGate();
            g.Step(true, true, false, 4, 0.1f); g.Step(false, true, true, 200, 13f);
            Eq(false, g.Step(true, true, false, 210, 13.2f), "a second load right after the start scene"); Eq(true, g.Dropped, "is the user's, whatever it looks like");
        });

        Test("StartScene_Request", () =>
        {
            string path, why;
            Eq(true, StartRequest.Parse("Author.Pkg.3:/Saves/scene/x.json\nwritten=1000\n", 0, 1100, out path, out why), "package scene, 100 s old");
            Eq("Author.Pkg.3:/Saves/scene/x.json", path, "package path as written");
            Eq(true, StartRequest.Parse("\uFEFF  Saves\\scene\\My Room.json \r\n", 1000, 1010, out path, out why), "loose scene, BOM, no written line: file time");
            Eq("Saves/scene/My Room.json", path, "backslashes become VaM's slashes");
            Eq(false, StartRequest.Parse("Saves/scene/x.json\nwritten=1000", 0, 1301, out path, out why), "older than 5 minutes");
            Eq(false, StartRequest.Parse("Saves/scene/x.json\nwritten=5000", 0, 1000, out path, out why), "written far in the future");
            Eq(false, StartRequest.Parse("Saves/scene/x.json\nwritten=abc", 1000, 1000, out path, out why), "unreadable written line");
            Eq(false, StartRequest.Parse("", 1000, 1000, out path, out why), "empty");
            Eq(false, StartRequest.Parse("C:/Games/x/evil.json", 1000, 1000, out path, out why), "absolute path");
            Eq(false, StartRequest.Parse("/Saves/scene/x.json", 1000, 1000, out path, out why), "rooted path");
            Eq(false, StartRequest.Parse("C:Users/x/evil.json", 1000, 1000, out path, out why), "drive-relative path");
            Eq(false, StartRequest.Parse("Saves/x:/y.json", 1000, 1000, out path, out why), "colon that is not a package reference");
            Eq(true, StartRequest.Parse("A B.My-Pack_2.latest:/Saves/scene/x.json", 1000, 1000, out path, out why), "package with .latest");
            Eq(false, StartRequest.Parse("Saves/scene/../../x.json", 1000, 1000, out path, out why), "parent folder");
            Eq(false, StartRequest.Parse("Saves/scene/x.vap", 1000, 1000, out path, out why), "not a scene file");
            Eq(true, why.Length > 0, "says why");
        });

        Test("GetMissing_Request", () =>
        {
            bool quit; string why;
            Eq(true, GetMissingRequest.Parse("download-all-missing\nwritten=1000\nquit=1\n", 0, 1100, out quit, out why), "request, 100 s old");
            Eq(true, quit, "quit=1");
            Eq(true, GetMissingRequest.Parse("﻿download-all-missing\r\n", 1000, 1010, out quit, out why), "BOM, no written line: file time");
            Eq(false, quit, "no quit line = stay");
            Eq(true, GetMissingRequest.Parse("download-all-missing\nquit=0", 1000, 1000, out quit, out why) && !quit, "quit=0");
            Eq(false, GetMissingRequest.Parse("download-all-missing\nwritten=1000", 0, 1301, out quit, out why), "older than 5 minutes");
            Eq(false, GetMissingRequest.Parse("download-all-missing\nwritten=5000", 0, 1000, out quit, out why), "written far in the future");
            Eq(false, GetMissingRequest.Parse("download-everything\n", 1000, 1000, out quit, out why), "other first line");
            Eq(false, GetMissingRequest.Parse("download-all-missing\nquit=yes", 1000, 1000, out quit, out why), "unreadable quit line");
            Eq(true, why.Length > 0, "says why");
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
