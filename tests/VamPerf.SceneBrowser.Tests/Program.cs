using System;
using System.Collections.Generic;
using VamPerf.SceneBrowser;

// Tiny test runner (no packages): each test throws on failure; exit code = number of failures.
internal static class Program
{
    private static readonly List<KeyValuePair<string, Action>> Tests = new List<KeyValuePair<string, Action>>();
    private static void Test(string name, Action body) { Tests.Add(new KeyValuePair<string, Action>(name, body)); }
    private static void Eq(object expected, object actual, string what)
    {
        if (!Equals(expected, actual)) throw new Exception(what + ": expected " + expected + ", got " + actual);
    }

    private static int Main()
    {
        Test("Split_PackageEntries", () =>
        {
            string p, s;
            Eq(true, SceneClasses.Split("Author.TestScene.1:/Saves/scene/Author/TestScene.json", out p, out s), "package entry");
            Eq("Author.TestScene.1", p, "package"); Eq("Saves/scene/Author/TestScene.json", s, "path");
            foreach (string v in new[] { null, "", "Saves/scene/x.json", "C:/VaM/Saves/scene/x.json", "C:\\x.json", "Saves/scene/a.b.1:/x.json", "a.b.1:/" })
                Eq(false, SceneClasses.Split(v, out p, out s), "not a package entry '" + v + "'");
        });
        Test("KindOf_ExactPackageAndPath_CaseInsensitive", () =>
        {
            var c = new SceneClasses();
            c.Add("Author.Scene_B.1", "Saves/scene/Scene B.json", "main");
            c.Add("Author.Scene_B.1", "Saves/scene/Scene B lite.json", "lite");
            c.Add("A.Look.2", "Saves/scene/demo.json", "lookdemo");
            Eq("main", c.KindOf("Author.Scene_B.1:/Saves/scene/Scene B.json"), "main");
            Eq("lite", c.KindOf("author.scene_b.1:/saves/scene/scene b lite.json"), "case");
            Eq("lookdemo", c.KindOf("A.Look.2:/Saves/scene/demo.json"), "look demo");
            Eq(null, c.KindOf("A.Look.3:/Saves/scene/demo.json"), "another version is not classified");
            Eq(null, c.KindOf("Saves/scene/demo.json"), "loose file");
            Eq(null, c.KindOf("A.Look.2:/Saves/scene/other.json"), "scene not in the file (subscene)");
            Eq(2, c.Packages, "packages");
        });
        Test("Label_PutsTheClassInFront_AndLeavesOthers", () =>
        {
            Eq("[Main] TestScene", SceneClasses.Label("TestScene", "main"), "main");
            Eq("[Variant] Scene A 2", SceneClasses.Label("Scene A 2", "variant"), "variant");
            Eq("[Lite] R", SceneClasses.Label("R", "lite"), "lite");
            Eq("[Look demo] R", SceneClasses.Label("R", "lookdemo"), "look demo");
            Eq("R", SceneClasses.Label("R", null), "unclassified");
            Eq("R", SceneClasses.Label("R", "future-kind"), "unknown class");
        });

        int failed = 0;
        foreach (var t in Tests)
        {
            try { t.Value(); Console.WriteLine("PASS " + t.Key); }
            catch (Exception e) { failed++; Console.WriteLine("FAIL " + t.Key + ": " + e.Message); }
        }
        Console.WriteLine(failed == 0 ? "all " + Tests.Count + " passed" : failed + " of " + Tests.Count + " failed");
        return failed;
    }
}
