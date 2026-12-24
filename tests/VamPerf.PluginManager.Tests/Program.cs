using System;
using System.Collections.Generic;
using VamPerf.PluginManager;

// Tiny test runner (no packages): each test throws on failure; exit code = number of failures.
internal static class Program
{
    private static readonly List<KeyValuePair<string, Action>> Tests = new List<KeyValuePair<string, Action>>();
    private static void Test(string name, Action body) { Tests.Add(new KeyValuePair<string, Action>(name, body)); }
    private static void Eq(object expected, object actual, string what)
    {
        if (!Equals(expected, actual)) throw new Exception(what + ": expected " + expected + ", got " + actual);
    }
    private static KeyValuePair<string, string> P(string a, string b) { return new KeyValuePair<string, string>(a, b); }

    private static int Main()
    {
        Test("Ref_PackagePlugin", () =>
        {
            var r = PluginRef.Parse("MacGruber.PostMagic.4:/Custom/Scripts/MacGruber/PostMagic/PostMagic.cslist");
            Eq("MacGruber.PostMagic", r.Package, "package"); Eq(4, r.Version, "version"); Eq("PostMagic", r.Name, "name");
            Eq("Custom/Scripts/MacGruber/PostMagic/PostMagic.cslist", r.Path, "path");
            Eq("MacGruber.PostMagic:/Custom/Scripts/MacGruber/PostMagic/PostMagic.cslist", r.Key, "key without the version");
        });
        Test("Ref_LatestAndLoose", () =>
        {
            var l = PluginRef.Parse("AcidBubbles.Timeline.latest:/Custom/Scripts/AcidBubbles/Timeline/VamTimeline.AtomAnimation.cslist");
            Eq("AcidBubbles.Timeline", l.Package, "package"); Eq(PluginRef.Latest, l.Version, "latest"); Eq("VamTimeline.AtomAnimation", l.Name, "name");
            var f = PluginRef.Parse("Custom/Scripts/Mine/Thing.cs");
            Eq("", f.Package, "loose"); Eq(PluginRef.NoVersion, f.Version, "no version"); Eq("Thing", f.Name, "name");
            Eq(null, PluginRef.Parse(null), "null"); Eq(null, PluginRef.Parse(""), "empty");
        });
        Test("PluginFile_OnlyScriptsUnderCustomScripts", () =>
        {
            Eq(true, PluginCatalog.IsPluginFile("Custom/Scripts/MacGruber/PostMagic/PostMagic.cslist"), "cslist");
            Eq(true, PluginCatalog.IsPluginFile("Custom/Scripts/Glance.cs"), "cs");
            Eq(false, PluginCatalog.IsPluginFile("Custom/Scripts/Mr. Orange/Mr. Orange LUT.png"), "image");
            Eq(false, PluginCatalog.IsPluginFile("Custom/Assets/x.cs"), "not under Custom/Scripts");
            Eq(false, PluginCatalog.IsPluginFile(null), "null");
        });
        Test("Catalog_NewestVersionAndDuplicates", () =>
        {
            var c = PluginCatalog.Build(new[]
            {
                "MacGruber.PostMagic.3:/Custom/Scripts/MacGruber/PostMagic/PostMagic.cslist",
                "MacGruber.PostMagic.4:/Custom/Scripts/MacGruber/PostMagic/PostMagic.cslist",
                "Custom/Scripts/Old/PostMagic.cslist",
                "AcidBubbles.Timeline.249:/Custom/Scripts/AcidBubbles/Timeline/VamTimeline.AtomAnimation.cslist",
            });
            Eq(3, c.Count, "one entry per plugin");
            var pm = c.Find(e => e.Key == "MacGruber.PostMagic:/Custom/Scripts/MacGruber/PostMagic/PostMagic.cslist");
            Eq("MacGruber.PostMagic.4:/Custom/Scripts/MacGruber/PostMagic/PostMagic.cslist", pm.Newest, "newest version used");
            Eq("3,4", string.Join(",", pm.Versions), "versions installed");
            Eq(false, pm.Duplicate, "another plugin with the same file name in another folder is not a copy");
            Eq(false, c.Find(e => e.Name == "VamTimeline.AtomAnimation").Duplicate, "Timeline once");
        });
        Test("Catalog_DuplicateIsTheSameFileFromTwoPlaces", () =>
        {
            var c = PluginCatalog.Build(new[]
            {
                "MacGruber.Essentials.12:/Custom/Scripts/MacGruber/Essentials/Gaze.cs",
                "Someone.Repack.1:/Custom/Scripts/MacGruber/Essentials/Gaze.cs",
                "Custom/Scripts/MacGruber/Essentials/Gaze.cs",
                "Other.Pack.2:/Custom/Scripts/Other/Main.cs",
                "Third.Pack.1:/Custom/Scripts/Third/Main.cs",
            });
            Eq(true, c.Find(e => e.Key.StartsWith("MacGruber.Essentials")).Duplicate, "the package's copy");
            Eq(2, c.Find(e => e.Key.StartsWith("MacGruber.Essentials")).Copies, "two other places have the same file");
            Eq(0, c.Find(e => e.Key.StartsWith("Third.Pack")).Copies, "no copies");
            Eq(true, c.Find(e => e.Key.StartsWith("Someone.Repack")).Duplicate, "a repack of the same file");
            Eq(true, c.Find(e => e.Key == ":/Custom/Scripts/MacGruber/Essentials/Gaze.cs").Duplicate, "a loose copy");
            Eq(false, c.Find(e => e.Key.StartsWith("Other.Pack")).Duplicate, "Main.cs in its own folder");
            Eq(false, c.Find(e => e.Key.StartsWith("Third.Pack")).Duplicate, "another Main.cs elsewhere");
        });
        Test("Catalog_PartsOfAPluginListAreHidden", () =>
        {
            var c = PluginCatalog.Build(new[]
            {
                "X.Big.1:/Custom/Scripts/X/Big/Big.cslist",
                "X.Big.1:/Custom/Scripts/X/Big/Part1.cs",
                "X.Big.1:/Custom/Scripts/X/Big/src/Part2.cs",
                "X.Big.1:/Custom/Scripts/X/Small.cs",
                "Y.Other.1:/Custom/Scripts/X/Big/Alone.cs",
            });
            var names = new List<string>(); foreach (var e in c) names.Add(e.Name);
            Eq("Big|Small|Alone", string.Join("|", names), "the list's parts (same package, in or below its folder) are not plugins of their own");
        });
        Test("Kits_VaMStoresPresetsWithAPrefix", () =>
        {
            Eq("Preset_TestKit.vap", KitFiles.FileName("TestKit"), "file VaM writes for a kit name");
            Eq("Preset_My Kit.vap", KitFiles.FileName(" My Kit "), "trimmed");
            Eq("TestKit", KitFiles.DisplayName("Preset_TestKit.vap"), "shown without prefix and extension");
            Eq("Old", KitFiles.DisplayName("Old.vap"), "a file without the prefix keeps its name");
            Eq("Sub/Preset_A.vap", KitFiles.FileName("Sub/A"), "a kit in a sub folder");
            Eq("Sub/A", KitFiles.DisplayName("Sub/Preset_A.vap"), "sub folder shown");
        });
        Test("Kits_PluginsPointAtTheNewestVersion", () =>
        {
            string vap = "{ \"storables\" : [ { \"id\" : \"PluginManager\", \"plugins\" : {\n" +
                "  \"plugin#0\" : \"MacGruber.Essentials.12:/Custom/Scripts/MacGruber/Essentials/Gaze.cs\", \n" +
                "  \"plugin#1\" : \"AcidBubbles.Timeline.latest:/Custom/Scripts/AcidBubbles/Timeline/VamTimeline.AtomAnimation.cslist\", \n" +
                "  \"plugin#2\" : \"Custom/Scripts/Mine/Thing.cs\", \n" +
                "  \"plugin#3\" : \"Some.Pack.min4:/Custom/Scripts/X.cs\" } },\n" +
                "  { \"id\" : \"plugin#0_MacGruber.Gaze\", \"file\" : \"MacGruber.Essentials.12:/Custom/Sounds/x.wav\" } ] }";
            int n;
            string r = KitFiles.UseNewest(vap, out n);
            Eq(2, n, "two references changed");
            Eq(true, r.Contains("\"plugin#0\" : \"MacGruber.Essentials.latest:/Custom/Scripts/MacGruber/Essentials/Gaze.cs\""), "exact version -> latest");
            Eq(true, r.Contains("\"plugin#3\" : \"Some.Pack.latest:/Custom/Scripts/X.cs\""), "minimum version -> latest");
            Eq(true, r.Contains("AcidBubbles.Timeline.latest:/"), "latest stays");
            Eq(true, r.Contains("\"plugin#2\" : \"Custom/Scripts/Mine/Thing.cs\""), "a loose plugin stays");
            Eq(true, r.Contains("\"file\" : \"MacGruber.Essentials.12:/Custom/Sounds/x.wav\""), "a plugin's own settings are not touched");
            Eq(0, CountChanges(KitFiles.UseNewest(r, out n), n), "a second pass changes nothing");
        });
        Test("Kits_PluginsAlreadyOnTheAtomAreSkipped", () =>
        {
            string vap = "{ \"storables\" : [ { \"id\" : \"PluginManager\", \"plugins\" : {\n" +
                "  \"plugin#0\" : \"MacGruber.Life.latest:/Custom/Scripts/MacGruber/Life/MacGruber_Life.cslist\", \n" +
                "  \"plugin#1\" : \"Custom/Scripts/Mine/Thing.cs\", \n" +
                "  \"plugin#2\" : \"AcidBubbles.Embody.61:/Custom/Scripts/AcidBubbles/Embody/Embody.cslist\" } },\n" +
                "  { \"id\" : \"plugin#0_MacGruber.Breathing\" } ] }";
            var kit = KitFiles.Plugins(vap);
            Eq(3, kit.Count, "three plugins in the kit");
            Eq("plugin#2", kit[2].Key, "id"); Eq("AcidBubbles.Embody.61:/Custom/Scripts/AcidBubbles/Embody/Embody.cslist", kit[2].Value, "url");
            var skip = KitFiles.AlreadyThere(kit, new[]
            {
                "MacGruber.Life.12:/Custom/Scripts/MacGruber/Life/MacGruber_Life.cslist", // another version of the same plugin
                "Custom/Scripts/Mine/Thing.cs",
                "AcidBubbles.Timeline.291:/Custom/Scripts/AcidBubbles/Timeline/VamTimeline.AtomAnimation.cslist",
            });
            Eq("plugin#0|plugin#1", string.Join("|", skip), "Life (any version) and the loose plugin are already there; Embody is not");
        });
        Test("Clashes_TwoVersionsOfOnePluginOnOneAtom", () =>
        {
            var w = Clashes.Versions(new Dictionary<string, List<string>>
            {
                { "Person", new List<string> { "MacGruber.Life.12:/Custom/Scripts/MacGruber/Life/MacGruber_Life.cslist", "MacGruber.Life.14:/Custom/Scripts/MacGruber/Life/MacGruber_Life.cslist", "Custom/Scripts/Mine/Thing.cs" } },
                { "Person#2", new List<string> { "MacGruber.Life.14:/Custom/Scripts/MacGruber/Life/MacGruber_Life.cslist", "MacGruber.Life.14:/Custom/Scripts/MacGruber/Life/MacGruber_Life.cslist" } },
            });
            Eq(1, w.Count, "only Person (Person#2 runs one version twice: not a version clash)");
            Eq(true, w[0].StartsWith("Person:") && w[0].Contains("MacGruber_Life") && w[0].Contains("12") && w[0].Contains("14"), "names atom, plugin and versions: " + w[0]);
        });
        Test("Rules_Parse", () =>
        {
            var errors = new List<string>();
            var r = AutoRules.Parse("female = Realistic\nfirst male = Embody\n# a comment\nscene = Cinematic;all = Base\nbogus line", errors);
            Eq(4, r.Count, "rules"); Eq(1, errors.Count, "one bad line");
            Eq("female", r[0].Gender); Eq(false, r[0].FirstOnly, "every female"); Eq("Realistic", r[0].Kit, "kit");
            Eq("male", r[1].Gender, "male"); Eq(true, r[1].FirstOnly, "first only");
            Eq(true, r[2].Scene, "scene rule"); Eq("", r[3].Gender, "all = any gender");
        });
        Test("Rules_Targets", () =>
        {
            var r = AutoRules.Parse("female = Realistic\nfirst male = Embody\nscene = Cinematic", new List<string>());
            var t = AutoRules.Targets(r, new[] { P("Person", "female"), P("Person#2", "male"), P("Person#3", "male"), P("Person#4", "female") });
            var s = new List<string>(); foreach (var x in t) s.Add(x.Key + ">" + x.Value);
            Eq("Person>Realistic|Person#4>Realistic|Person#2>Embody|" + AutoRules.SceneTarget + ">Cinematic", string.Join("|", s), "who gets what");
        });
        Test("LaunchProfile_EntriesBecomeRules_SkippingWrongModeAndMissingPackages", () =>
        {
            var e = new List<ProfileEntry>
            {
                new ProfileEntry { Id = "glance", Package = "AcidBubbles.Glance", Kit = "VamPerf_VR_glance", Target = "female", Mode = "both" },
                new ProfileEntry { Id = "embody", Package = "AcidBubbles.Embody", Kit = "VamPerf_VR_embody", Target = "firstMale", Mode = "vr" },
                new ProfileEntry { Id = "desk", Package = "Some.Desk", Kit = "VamPerf_VR_desk", Target = "all", Mode = "desktop" },
                new ProfileEntry { Id = "gone", Package = "Not.Installed", Kit = "VamPerf_VR_gone", Target = "male", Mode = "both" },
                new ProfileEntry { Id = "pp", Package = "moyashi.PostProcessing", Kit = "VamPerf_VR_pp", Target = "scene", Mode = "both" },
                new ProfileEntry { Id = "sess", Package = "", Kit = "VamPerf_VR_sess", Target = "session", Mode = "both" },
                new ProfileEntry { Id = "bad", Package = "", Kit = "VamPerf_VR_bad", Target = "everyone", Mode = "both" },
            };
            var notes = new List<string>();
            var r = LaunchProfile.ToRules(e, true, p => p != "Not.Installed", notes);
            var s = new List<string>(); foreach (var x in r) s.Add((x.Session ? "session" : x.Scene ? "scene" : (x.FirstOnly ? "first " : "") + (x.Gender.Length > 0 ? x.Gender : "all")) + "=" + x.Kit);
            Eq("female=VamPerf_VR_glance|first male=VamPerf_VR_embody|scene=VamPerf_VR_pp|session=VamPerf_VR_sess", string.Join("|", s), "rules in VR");
            Eq(3, notes.Count, "desktop-only, not installed, bad target noted: " + string.Join(" / ", notes));
            var d = LaunchProfile.ToRules(e, false, p => true, new List<string>());
            var ds = new List<string>(); foreach (var x in d) ds.Add(x.Kit);
            Eq(true, ds.Contains("VamPerf_VR_desk") && !ds.Contains("VamPerf_VR_embody"), "desktop takes desktop + both, not vr: " + string.Join(",", ds));
        });
        Test("Rules_SessionTarget", () =>
        {
            var r = new List<AutoRule> { new AutoRule { Session = true, Kit = "S" }, new AutoRule { Gender = "female", Kit = "F" } };
            var t = AutoRules.Targets(r, new[] { P("Person", "female") });
            Eq(AutoRules.SessionTarget + ">S|Person>F", t[0].Key + ">" + t[0].Value + "|" + t[1].Key + ">" + t[1].Value, "session target first");
        });
        Test("Clashes_TwoPostStacksInTheScene", () =>
        {
            var w = Clashes.Check(new Dictionary<string, List<string>>
            {
                { "Person", new List<string> { "plugin#0_MacGruber.PostMagic" } },
                { "CoreControl", new List<string> { "plugin#0_PostProcessing" } }, // moyashi's Post Processing (a scene plugin; Colortone has no script)
            }, new[] { "TittyMagic", "Naturalis" });
            Eq(1, w.Count, "one warning"); Eq(true, w[0].Contains("PostMagic") && w[0].Contains("Post Processing"), "names both: " + w[0]);
        });
        Test("Clashes_TwoPhysicsPluginsOnOnePerson", () =>
        {
            var w = Clashes.Check(new Dictionary<string, List<string>>
            {
                { "Person", new List<string> { "plugin#0_TittyMagic.Script", "plugin#1_Naturalis" } },
                { "Person#2", new List<string> { "plugin#0_TittyMagic.Script" } },
            }, new[] { "TittyMagic", "Naturalis" });
            Eq(1, w.Count, "only Person"); Eq(true, w[0].StartsWith("Person:"), "on Person: " + w[0]);
        });
        Test("Scan_RequestIsReadOnlyWhenFresh", () =>
        {
            var r = ScanRequest.Parse("scan-params\r\nwritten=1000\r\nquit=1\r\ntrust=A.One; B.Two\r\n", 1100);
            Eq(true, r != null && r.Quit, "fresh request with quit");
            Eq(true, r.Trust.Contains("A.One") && r.Trust.Contains("B.Two") && r.Trust.Count == 2, "trust list");
            Eq(null, ScanRequest.Parse("scan-params\nwritten=1000\n", 1000 + 601), "older than 10 min");
            Eq(null, ScanRequest.Parse("something-else\nwritten=1000\n", 1000), "not a scan request");
            Eq(false, ScanRequest.Parse("scan-params\nwritten=1000\n", 1000).Quit, "no quit line = stay open");
        });
        Test("Scan_PlanTakesTrustedAndLoosePluginsOnly", () =>
        {
            var urls = new[] { "A.One.3:/Custom/Scripts/a/A.cs", "B.Two.1:/Custom/Scripts/b/B.cslist", "C.Three.2:/Custom/Scripts/c/C.cs", "Custom/Scripts/mine/M.cs" };
            var skipped = new List<string>();
            var plan = ScanPlan.Pick(urls, pkg => pkg == "A.One", new HashSet<string> { "B.Two" }, skipped);
            Eq("A.One.3:/Custom/Scripts/a/A.cs|B.Two.1:/Custom/Scripts/b/B.cslist|Custom/Scripts/mine/M.cs", string.Join("|", plan), "always-enabled, listed by the hub, loose");
            Eq("C.Three.2:/Custom/Scripts/c/C.cs", string.Join("|", skipped), "the rest is skipped_untrusted");
        });
        Test("Scan_TargetGuessFromTheFileName", () =>
        {
            Eq("session", ScanPlan.Target("x.1:/Custom/Scripts/c/ADD_ME_FOR_SESSION_PLUGIN.cslist"), "session plugin by name");
            Eq("person", ScanPlan.Target("x.1:/Custom/Scripts/g/Glance.cs"), "default: a Person plugin");
        });
        Test("Settings_ValuesAsVaMWritesThem", () =>
        {
            bool b; float f; float[] hsv;
            Eq(true, ParamText.Bool("true", out b) && b, "true"); Eq(true, ParamText.Bool("False", out b) && !b, "False");
            Eq(false, ParamText.Bool("yes", out b), "not a bool");
            Eq(true, ParamText.Float("0.25", out f) && f == 0.25f, "invariant float");
            Eq(false, ParamText.Float("0,25", out f), "comma is not a decimal point");
            Eq(true, ParamText.Hsv("0.5,1,0.25", out hsv) && hsv[0] == 0.5f && hsv[2] == 0.25f, "colour as h,s,v");
            Eq(false, ParamText.Hsv("0.5,1", out hsv), "three values");
        });
        // Life's scripts: each has VaM's own "enabled"; what a kit's settings leave in them
        Func<KitSettings, string> onLife = k =>
        {
            var scripts = new Dictionary<string, Dictionary<string, string>>
            {
                { "MacGruber.Breathing", new Dictionary<string, string> { { "enabled", "true" }, { "Speed", "1" } } },
                { "MacGruber.Gaze", new Dictionary<string, string> { { "enabled", "true" } } },
            };
            foreach (var s in scripts) k.Apply(s.Key, (name, value) => { if (!s.Value.ContainsKey(name)) return false; s.Value[name] = value; return true; });
            return scripts["MacGruber.Breathing"]["enabled"] + " " + scripts["MacGruber.Breathing"]["Speed"] + " / " + scripts["MacGruber.Gaze"]["enabled"];
        };
        Test("Kit_ClassSettings_OnlyTheNamedClassChanges", () =>
        {
            var k = new KitSettings(new Dictionary<string, string> { { "enabled", "false" } }, new Dictionary<string, Dictionary<string, string>>
            {
                { "MacGruber.Gaze", new Dictionary<string, string> { { "enabled", "false" }, { "Gone", "1" } } },
                { "MacGruber.Heartbeat", new Dictionary<string, string> { { "enabled", "false" } } },
            });
            Eq("true 1 / false", onLife(k), "Gaze off, breathing still on (the flat list beside it is not used)");
            Eq(1, k.Set, "one setting set");
            Eq("MacGruber.Gaze.Gone, MacGruber.Heartbeat.enabled", string.Join(", ", k.Missing), "named with their class");
        });
        Test("Kit_FlatSettings_OfAnOlderFileReachEveryScript", () =>
        {
            var k = new KitSettings(new Dictionary<string, string> { { "enabled", "false" }, { "Speed", "2" }, { "Gone", "1" } }, null);
            Eq("false 2 / false", onLife(k), "as before");
            Eq(2, k.Set, "two set"); Eq("Gone", string.Join(", ", k.Missing), "no script has it");
            Eq(0, new KitSettings(null, null).Set, "an entry with actions only");
        });
        Test("Waiting_AKitWaitsForEveryPluginOfIt", () =>
        {
            var state = new Dictionary<string, PluginState> { { "trusted", PluginState.Runs }, { "asked", PluginState.Asking } };
            var log = new List<string>(); var w = new WaitingPlugins<string>(); float t = 100f;
            Action<float> run = sec => { for (float e = t + sec; t < e; t += 0.1f) w.Tick(t); };
            foreach (var p in state.Keys) { string q = p; w.Add(q, t, () => state[q], why => log.Add(q + ":" + (why ?? "ok"))); }
            w.Tick(t);
            Eq(0, log.Count, "not before the scripts have had some frames of their own");
            run(2);
            Eq("trusted:ok", string.Join("|", log), "the trusted one gets its settings, the other one waits");
            run(300);
            Eq(true, w.Has("asked") && !w.Has("trusted"), "still waiting for the user's answer after five minutes");
            state["asked"] = PluginState.Runs; run(2);
            Eq("trusted:ok|asked:ok", string.Join("|", log), "answered late: its settings are not lost");
        });
        Test("Waiting_EndsWhenTheScriptWillNeverRun", () =>
        {
            foreach (var c in new[] { new { S = PluginState.None, After = 12f, Too = 5f }, new { S = PluginState.Asking, After = 610f, Too = 590f }, new { S = PluginState.Gone, After = 1f, Too = 0f } })
            {
                string got = null; var w = new WaitingPlugins<string>();
                w.Add("p", 0f, () => c.S, why => got = why ?? "ok");
                for (float t = 0f; t < c.Too; t += 0.5f) w.Tick(t);
                Eq(null, got, c.S + ": still waiting at " + c.Too + " s");
                for (float t = c.Too; t < c.After; t += 0.5f) w.Tick(t);
                Eq(true, got != null && got != "ok" && w.Count == 0, c.S + ": given up with a reason: " + got);
            }
        });
        Test("Waiting_ADenyEndsIt_ALateCompileDoesNot", () =>
        {
            var s = PluginState.Asking; string got = null; var w = new WaitingPlugins<string>();
            w.Add("p", 0f, () => s, why => got = why ?? "ok");
            for (float t = 0f; t < 60f; t += 0.5f) w.Tick(t);
            s = PluginState.None; // answered: VaM starts the scripts (or, denied, never)
            for (float t = 60f; t < 65f; t += 0.5f) w.Tick(t);
            Eq(null, got, "the ten seconds count from the answer");
            for (float t = 65f; t < 75f; t += 0.5f) w.Tick(t);
            Eq(true, got != null && got != "ok", "denied: " + got);
        });
        Test("Waiting_KeepsTheOrder_AndStopsAtASceneLoad", () =>
        {
            var log = new List<string>(); var w = new WaitingPlugins<string>(); var s = PluginState.Asking;
            w.Add("p", 0f, () => s, null); // the hub added it: later settings wait behind this
            Eq(true, w.Has("p"), "known as starting");
            w.Add("p", 0f, () => s, why => log.Add("A=1"));
            s = PluginState.Runs; for (int i = 0; i < 5; i++) w.Tick(1f);
            w.Add("p", 1f, () => s, why => log.Add("A=2"));
            for (int i = 0; i < 40; i++) w.Tick(1f);
            Eq("A=1|A=2", string.Join("|", log), "the newer value last");
            w.Add("p", 2f, () => s, why => log.Add("other scene"));
            w.Clear(); for (int i = 0; i < 40; i++) w.Tick(3f);
            Eq(2, log.Count, "nothing is applied into another scene"); Eq(false, w.Has("p"), "forgotten");
        });
        Test("Studio_AnOldCommandFileIsNotApplied", () =>
        {
            var now = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
            Eq(true, StudioRules.Fresh(now.AddSeconds(-2), now), "just written");
            Eq(true, StudioRules.Fresh(now.AddSeconds(-299), now), "VaM was busy for a while");
            Eq(false, StudioRules.Fresh(now.AddSeconds(-301), now), "left over");
            Eq(false, StudioRules.Fresh(now.AddDays(-1), now), "yesterday's");
        });
        Test("Studio_SaveOnlyBelowSavesScene", () =>
        {
            Eq("Saves\\scene\\Mine\\a.json", StudioRules.SavePath("Saves/scene/Mine/a.json"), "a scene file below Saves\\scene");
            Eq(null, StudioRules.SavePath("Saves/scene/../../BepInEx/x.json"), "no ..");
            Eq(null, StudioRules.SavePath("C:/Windows/x.json"), "no absolute path");
            Eq(null, StudioRules.SavePath("Saves/scene/a.txt"), "only .json");
            Eq(null, StudioRules.SavePath("Custom/a.json"), "only Saves\\scene");
        });
        Test("Studio_SaveCountsOnlyAWholeSceneFile", () =>
        {
            Eq(true, StudioRules.WholeScene("{ \n   \"atoms\" : [ ]\n}\n"), "a complete file");
            Eq(false, StudioRules.WholeScene(null), "no file");
            Eq(false, StudioRules.WholeScene(""), "empty file");
            Eq(false, StudioRules.WholeScene("{ \n   \"atoms\" : [ {"), "cut off (disk full)");
        });
        Test("Studio_HubPluginNumbers_FindThePluginTheHubMeans", () =>
        {
            // the file has plugin#0; a launch-profile kit then took plugin#1 in VaM; the hub adds its own "plugin#1", VaM calls it plugin#2
            var running = new List<string> { "scene's", "kit's" };
            var hub = new HubPlugins<string, string>();
            hub.Add("Person", "plugin#0", "scene's");
            Eq(null, hub.Find("Person", "plugin#1", running), "the kit's plugin is not in the hub's scene: never removed for it");
            running.Add("hub's");
            hub.Add("Person", "plugin#1", "hub's");
            Eq("hub's", hub.Find("Person", "plugin#1", running), "the hub's own plugin, not the kit's");
            Eq("scene's", hub.Find("Person", "plugin#0", running), "the scene's plugin");
            Eq(null, hub.Find("Person#2", "plugin#0", running), "another Person's numbers are their own");
            running.Remove("scene's");
            Eq(null, hub.Find("Person", "plugin#0", running), "removed in VaM meanwhile");
            hub.Add("Person", "plugin#0", "kit's"); // Undo adds a plugin under the freed number again
            Eq("kit's", hub.Find("Person", "plugin#0", running), "a number used again means the newer plugin");
            hub.Clear();
            Eq(null, hub.Find("Person", "plugin#1", running), "a scene load starts over");
        });
        Test("Studio_PluginNumberOfAStorable", () =>
        {
            Eq("plugin#12", StudioRules.PluginKey("plugin#12_VamTimeline.AtomPlugin"), "a plugin's settings");
            Eq(null, StudioRules.PluginKey("headControl"), "not a plugin");
            Eq(null, StudioRules.PluginKey("plugin#1"), "no class");
            Eq(null, StudioRules.PluginKey(null), "null");
        });
        Test("Studio_SameScene", () =>
        {
            Eq(true, StudioRules.SameScene("Saves/scene/a.json", "Saves\\scene\\A.json"), "slashes and case");
            Eq(true, StudioRules.SameScene("Author.TestScene.1:/Saves/scene/Author/TestScene.json", "Author.TestScene.1:/Saves/scene/Author/TestScene.json"), "package scene");
            Eq(false, StudioRules.SameScene("Saves/scene/a.json", "Saves/scene/b.json"), "another scene");
            Eq(false, StudioRules.SameScene("", "Saves/scene/b.json"), "no scene given");
            Eq(true, StudioRules.SameScene("C:/VaM/Saves/scene/x/a.json", "Saves/scene/x/a.json"), "the hub's full path ends with VaM's");
            Eq(false, StudioRules.SameScene("Saves/scene/xa.json", "Saves/scene/x/a.json"), "the end must start at a folder boundary");
        });
        Test("Clashes_OneOfEachIsFine", () =>
        {
            Eq(0, Clashes.Check(new Dictionary<string, List<string>> { { "Person", new List<string> { "plugin#0_MacGruber.PostMagic", "plugin#1_TittyMagic.Script" } } }, new[] { "TittyMagic", "Naturalis" }).Count, "none");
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

    private static void Eq(object expected, object actual) { Eq(expected, actual, "value"); }
    private static int CountChanges(string ignored, int n) { return n; }
}
