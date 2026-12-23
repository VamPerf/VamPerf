using System;
using System.Collections.Generic;
using System.IO;
using VamPerf.SkinShader;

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
    private static string F(string name) { return Path.Combine(_dir, name); }

    private static int Main()
    {
        Test("SaveLoad_RoundTrip", () =>
        {
            SliderStore.Save(F("s.txt"), new SliderValues { Sss = 0.25f, RedEdges = 0f, Trans = 1f, Spec2 = 0.5f });
            var v = SliderStore.Load(F("s.txt")).Current;
            Eq(0.25f, v.Sss, "Sss"); Eq(0f, v.RedEdges, "RedEdges"); Eq(1f, v.Trans, "Trans"); Eq(0.5f, v.Spec2, "Spec2");
        });
        Test("Load_ZeroFilled_FallsBackToBak", () =>
        {
            SliderStore.Save(F("z.txt"), new SliderValues { Sss = 0.4f });
            SliderStore.Save(F("z.txt"), new SliderValues { Sss = 0.6f }); // first save is now z.txt.bak
            File.WriteAllBytes(F("z.txt"), new byte[64]);                     // what a power cut leaves
            var v = SliderStore.Load(F("z.txt")).Current;
            Eq(0.4f, v.Sss, "Sss from .bak");
        });
        Test("Load_ClampsAndRejectsGarbage", () =>
        {
            File.WriteAllText(F("g.txt"), "Sss=1.7\nTrans=NaN\nRedEdges=abc\nSpec2=-0.3\n");
            var v = SliderStore.Load(F("g.txt")).Current;
            Eq(1f, v.Sss, "Sss clamped"); Eq(0f, v.Trans, "Trans NaN"); Eq(0f, v.RedEdges, "RedEdges garbage"); Eq(0f, v.Spec2, "Spec2 clamped");
        });
        Test("Load_Missing_ReturnsNull", () => { Eq(null, SliderStore.Load(F("none.txt")), "missing file"); });
        // presets: Cinematic = the hand-tuned full look, Natural / Soft = milder
        Test("Presets_StockIsAllZero", () =>
        {
            var s = SkinPresets.Get("Stock");
            Eq(0f, s.Sss, "Sss"); Eq(0f, s.RedEdges, "RedEdges"); Eq(0f, s.Trans, "Trans"); Eq(0f, s.Spec2, "Spec2");
        });
        Test("Presets_ValuesAsSpecified", () =>
        {
            var n = SkinPresets.Get("Natural"); Eq("0.35 0.4 0.15 0.4", string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} {1} {2} {3}", n.Sss, n.RedEdges, n.Trans, n.Spec2), "Natural");
            var s = SkinPresets.Get("Soft"); Eq("0.8 0.5 0.25 0.25", string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} {1} {2} {3}", s.Sss, s.RedEdges, s.Trans, s.Spec2), "Soft");
            var c = SkinPresets.Get("Cinematic"); Eq("0.64 0.83 0.23 0.87 0.45", string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} {1} {2} {3} {4}", c.Sss, c.RedEdges, c.Trans, c.Spec2, c.Thin), "Cinematic");
        });
        Test("Presets_MyLookIsNotBuiltIn", () => { Eq(null, SkinPresets.Get("My look"), "My look"); Eq(null, SkinPresets.Get("bogus"), "unknown"); });
        Test("Presets_MatchWithinTolerance", () =>
        {
            Eq("Natural", SkinPresets.Match(new SliderValues { Sss = 0.352f, RedEdges = 0.4f, Trans = 0.15f, Spec2 = 0.398f, Thin = 0.45f }), "near Natural");
            Eq(null, SkinPresets.Match(new SliderValues { Sss = 0.36f, RedEdges = 0.4f, Trans = 0.15f, Spec2 = 0.4f, Thin = 0.45f }), "0.01 off");
            Eq("Stock", SkinPresets.Match(new SliderValues { Thin = 0.7f }), "Stock ignores thinness");
        });
        Test("Presets_FormatParse_RoundTripAndGarbage", () =>
        {
            var v = new SliderValues { Sss = 0.6397849f, RedEdges = 0.8333333f, Trans = 0.2311828f, Spec2 = 0.8655914f, Thin = 0.4548387f };
            var back = SkinPresets.Parse(SkinPresets.Format(v));
            Eq(v.Sss, back.Sss, "Sss"); Eq(v.RedEdges, back.RedEdges, "RedEdges"); Eq(v.Trans, back.Trans, "Trans"); Eq(v.Spec2, back.Spec2, "Spec2"); Eq(v.Thin, back.Thin, "Thin");
            Eq(null, SkinPresets.Parse(""), "empty"); Eq(null, SkinPresets.Parse("hello"), "garbage");
            Eq(1f, SkinPresets.Parse("Sss=3;Thin=9").Sss, "clamped 0..1"); Eq(4f, SkinPresets.Parse("Sss=3;Thin=9").Thin, "thin clamped 0.1..4");
        });
        Test("Copy_RoundTrip_PresetAndMyLook", () =>
        {
            var mine = new SliderValues { Sss = 0.6397849f, RedEdges = 0.8333333f, Trans = 0.2311828f, Spec2 = 0.8655914f, Thin = 0.4548387f };
            SliderStore.Save(F("c.txt"), SkinPresets.Get("Soft"), "Soft", mine);
            var c = SliderStore.Load(F("c.txt"));
            Eq(0.8f, c.Current.Sss, "current Sss"); Eq(0.45f, c.Current.Thin, "current Thin"); Eq("Soft", c.Preset, "preset");
            Eq(0.6397849f, c.MyLook.Sss, "my Sss"); Eq(0.4548387f, c.MyLook.Thin, "my Thin"); Eq(0.8655914f, c.MyLook.Spec2, "my Spec2");
        });
        Test("Copy_OldFormat_DefaultsThinNoPresetNoMyLook", () =>
        {
            File.WriteAllText(F("o.txt"), "Sss=0.5\nRedEdges=1\nTrans=0\nSpec2=0\n");
            var c = SliderStore.Load(F("o.txt"));
            Eq(0.5f, c.Current.Sss, "Sss"); Eq(1f, c.Current.Thin, "Thin default"); Eq(null, c.Preset, "no preset"); Eq(null, c.MyLook, "no my look");
        });
        // recovery only when the cfg lost our section (zero-filled -> BepInEx recreated it); a test cfg written with an
        // explicit all-zero section must NOT pick up the user's tuned copy
        Test("Recover_WhenSectionMissingAndCopyHasValues", () =>
        {
            Eq(true, SliderStore.ShouldRecover(false, new SliderValues { Trans = 0.3f }), "recover");
        });
        Test("NoRecover_WhenSectionPresentEvenIfAllZero", () =>
        {
            Eq(false, SliderStore.ShouldRecover(true, new SliderValues { Trans = 0.3f }), "section present");
        });
        Test("NoRecover_WhenCopyMissing", () => { Eq(false, SliderStore.ShouldRecover(false, null), "no copy"); });
        // the user picked Stock (current all 0) with My look saved, then a power cut zero-filled the cfg:
        // the copy must still be taken, or My look is lost
        Test("Recover_WhenCopyAllZero_KeepsMyLook", () => { Eq(true, SliderStore.ShouldRecover(false, new SliderValues()), "copy all zero"); });
        // the "we are setting entries" flag must be released when a cfg save throws inside, or every later
        // slider move is ignored for the rest of the session
        Test("Reentry_ReleasedWhenBodyThrows", () =>
        {
            var g = new Reentry(); bool inside = false;
            try { g.Run(() => { inside = g.Active; throw new IOException("cfg locked"); }); } catch (IOException) { }
            Eq(true, inside, "active inside"); Eq(false, g.Active, "released after the throw");
        });
        // "Custom" preset: hand moves go to Custom, My look changes only when the user saves it on purpose
        Test("Presets_NamesIncludeCustom_NotBuiltIn", () =>
        {
            Eq(true, Array.IndexOf(SkinPresets.Names, "Custom") >= 0, "Custom listed"); Eq(null, SkinPresets.Get("Custom"), "no built-in values");
        });
        Test("Label_BuiltInThenMyLookThenCustom", () =>
        {
            var mine = new SliderValues { Sss = 0.1f, RedEdges = 0.2f, Thin = 0.45f };
            Eq("Cinematic", SkinPresets.Label(SkinPresets.Get("Cinematic"), mine), "built-in");
            Eq("My look", SkinPresets.Label(new SliderValues { Sss = 0.1f, RedEdges = 0.2f, Thin = 0.45f }, mine), "my look");
            Eq("Custom", SkinPresets.Label(new SliderValues { Sss = 0.3f }, mine), "custom"); Eq("Custom", SkinPresets.Label(new SliderValues { Sss = 0.3f }, null), "no my look");
        });
        Test("Look_HandMove_KeepsMyLook_SelectsCustom", () =>
        {
            var mine = new SliderValues { Sss = 0.6f, Thin = 0.45f };
            var look = new SkinLook { Current = SkinPresets.Get("Cinematic"), Preset = "Cinematic", MyLook = mine };
            look.HandMove(new SliderValues { Sss = 0.2f, Spec2 = 0.5f });
            Eq(0.6f, look.MyLook.Sss, "my look untouched"); Eq("Custom", look.Preset, "preset"); Eq(0.2f, look.Custom.Sss, "custom values"); Eq(0.5f, look.Current.Spec2, "current");
        });
        Test("Look_ChooseCustom_BringsBackHandTuning", () =>
        {
            var look = new SkinLook { Current = new SliderValues(), Preset = "Stock" };
            look.HandMove(new SliderValues { RedEdges = 0.7f });
            Eq(true, look.Choose("Cinematic"), "choose built-in"); Eq(0.83f, look.Current.RedEdges, "cinematic values");
            Eq(true, look.Choose("Custom"), "choose custom"); Eq(0.7f, look.Current.RedEdges, "hand tuning back"); Eq("Custom", look.Preset, "label");
        });
        Test("Look_SaveMyLook_StoresCurrent", () =>
        {
            var look = new SkinLook { Current = new SliderValues(), Preset = "Stock" };
            look.HandMove(new SliderValues { Trans = 0.3f, Thin = 2f });
            look.SaveMyLook();
            Eq(0.3f, look.MyLook.Trans, "my look = current"); Eq(2f, look.MyLook.Thin, "thin too"); Eq("My look", look.Preset, "label");
            look.HandMove(new SliderValues { Trans = 0.9f }); Eq(0.3f, look.MyLook.Trans, "later hand move leaves it");
        });
        Test("Look_ChooseWithoutValues_RefusesAndKeepsState", () =>
        {
            var look = new SkinLook { Current = SkinPresets.Get("Soft"), Preset = "Soft" };
            Eq(false, look.Choose("My look"), "no my look yet"); Eq(false, look.Choose("Custom"), "no custom yet"); Eq("Soft", look.Preset, "label kept"); Eq(0.8f, look.Current.Sss, "values kept");
        });
        Test("Look_FixLabel_AtStart", () =>
        {
            var a = new SkinLook { Current = SkinPresets.Get("Natural"), Preset = "Custom" }; a.FixLabel(); Eq("Natural", a.Preset, "values = Natural");
            var b = new SkinLook { Current = new SliderValues { Sss = 0.33f }, Preset = "Stock", Custom = new SliderValues { Sss = 0.9f } }; b.FixLabel();
            Eq("Custom", b.Preset, "own values"); Eq(0.33f, b.Custom.Sss, "custom = what is set (not stale)");
        });
        Test("Copy_RoundTrip_Custom", () =>
        {
            SliderStore.Save(F("cu.txt"), new SliderValues { Sss = 0.2f }, "Custom", null, new SliderValues { Sss = 0.2f, Thin = 3f });
            var c = SliderStore.Load(F("cu.txt"));
            Eq("Custom", c.Preset, "preset"); Eq(0.2f, c.Custom.Sss, "custom Sss"); Eq(3f, c.Custom.Thin, "custom Thin"); Eq(null, c.MyLook, "no my look");
        });
        Test("HasSection_FindsHeaderLine", () =>
        {
            Eq(true, SliderStore.HasSection("[General]\r\nEnabled = true\r\n\r\n[Skin Upgrades]\r\nTranslucency = 0\r\n", "Skin Upgrades"), "header");
        });
        Test("HasSection_FalseOnZeroFilledOrOther", () =>
        {
            Eq(false, SliderStore.HasSection(new string('\0', 64), "Skin Upgrades"), "zero-filled");
            Eq(false, SliderStore.HasSection("## [Skin Upgrades] mentioned in a comment\n[Skin]\n", "Skin Upgrades"), "comment only");
        });
        Test("Keywords_OnlyNonZero", () =>
        {
            var k = SliderStore.Keywords(new SliderValues { Sss = 0.1f, Spec2 = 1f });
            Eq("VAMPERF_SSS,VAMPERF_SPEC2", string.Join(",", k), "keywords");
        });
        // a slider dragged "to 0" often stops at 0.001-0.004; below 0.005 it counts as 0 (no keyword, no cost)
        Test("Snap_BelowHalfPercentIsOff", () =>
        {
            Eq(0f, SliderStore.Snap(0.0049f), "0.0049"); Eq(0f, SliderStore.Snap(0.001f), "0.001"); Eq(0.005f, SliderStore.Snap(0.005f), "0.005 stays");
            Eq(0.64f, SliderStore.Snap(0.64f), "normal value"); Eq(0f, SliderStore.Snap(-1f), "negative"); Eq(0f, SliderStore.Snap(float.NaN), "NaN");
            Eq("VAMPERF_TRANS", string.Join(",", SliderStore.Keywords(new SliderValues { Sss = 0.004f, RedEdges = 0.001f, Trans = 0.005f })), "keywords of snapped values");
            var s = SliderStore.Snapped(new SliderValues { Sss = 0.004f, Spec2 = 0.3f, Thin = 0.45f });
            Eq(0f, s.Sss, "snapped copy Sss"); Eq(0.3f, s.Spec2, "snapped copy Spec2"); Eq(0.45f, s.Thin, "thin untouched");
        });
        // tuning values outside the four sliders (specular roughness; since v0.3 pores, sweat, flush...)
        // were not in the flushed copy, so a zero-filled cfg lost them
        Test("Copy_RoundTrip_Extras", () =>
        {
            var x = new Dictionary<string, float> { { "Roughness1", 0.25f }, { "Roughness2", 0.7f }, { "Pores", 0.6f } };
            SliderStore.Save(F("x.txt"), new SliderValues { Sss = 0.2f }, "Custom", null, null, x);
            var c = SliderStore.Load(F("x.txt"));
            Eq(3, c.Extras.Count, "extras"); Eq(0.25f, c.Extras["Roughness1"], "Roughness1"); Eq(0.7f, c.Extras["Roughness2"], "Roughness2"); Eq(0.6f, c.Extras["Pores"], "Pores");
            Eq(0.2f, c.Current.Sss, "sliders still there"); Eq("Custom", c.Preset, "preset still there");
        });
        Test("Copy_Extras_OldCopyHasNone_GarbageIgnored", () =>
        {
            File.WriteAllText(F("xo.txt"), "Sss=0.5\nX.Pores=abc\nX.Sweat=NaN\nX.Flush=0.4\nX.=1\n");
            var c = SliderStore.Load(F("xo.txt"));
            Eq(1, c.Extras.Count, "only the good one"); Eq(0.4f, c.Extras["Flush"], "Flush");
            File.WriteAllText(F("xn.txt"), "Sss=0.5\n");
            Eq(0, SliderStore.Load(F("xn.txt")).Extras.Count, "none in an old copy");
        });
        // every drag event in the settings window saved + flushed the cfg and the copy; now one save
        // 0.3 s after the last change (and at once when asked: plugin shutdown)
        Test("Debounce_OneSaveAfterTheLastChange", () =>
        {
            var d = new Debounce(0.3f);
            Eq(false, d.Due(0f), "nothing pending");
            d.Touch(10f); d.Touch(10.1f); d.Touch(10.2f);
            Eq(false, d.Due(10.4f), "0.2 s after the last change"); Eq(true, d.Pending, "pending");
            Eq(true, d.Due(10.51f), "0.31 s after the last change"); Eq(false, d.Due(10.6f), "only once"); Eq(false, d.Pending, "not pending");
            d.Touch(20f); Eq(true, d.Take(), "taken at once (shutdown)"); Eq(false, d.Take(), "nothing left"); Eq(false, d.Due(30f), "nothing later");
        });

        // v0.3 sweat / flush (SkinLiveModel): per Person, from body motion (m/s); speed = the "Sweat and flush speed" slider
        Func<SkinLiveModel, float, float, float, float, SkinLiveModel> run = (m, seconds, motion, speed, dt) =>
        {
            for (float t = 0; t < seconds; t += dt) m.Step(dt, motion, speed);
            return m;
        };
        Test("Live_RestBuildsSweatSlowly_NoFlush", () =>
        {
            var m = run(new SkinLiveModel(), 600f, 0f, 1f, 0.1f);
            if (m.Sweat < 0.18f || m.Sweat > SkinLiveModel.RestSweat + 1e-4f) throw new Exception("sweat after 10 min at rest: " + m.Sweat);
            if (run(new SkinLiveModel(), 30f, 0f, 1f, 0.1f).Sweat > 0.08f) throw new Exception("rest sweat appears too fast");
            Eq(0f, m.Flush, "flush at rest");
        });
        Test("Live_ExertionBuildsBoth", () =>
        {
            var m = run(new SkinLiveModel(), 180f, 1f, 1f, 0.1f);
            if (m.Sweat < 0.6f) throw new Exception("sweat after 3 min hard motion: " + m.Sweat);
            if (m.Flush < 0.8f) throw new Exception("flush after 3 min hard motion: " + m.Flush);
        });
        Test("Live_AfterExertion_FlushFadesFasterThanSweat", () =>
        {
            var m = run(run(new SkinLiveModel(), 180f, 1f, 1f, 0.1f), 120f, 0f, 1f, 0.1f);
            if (m.Flush > 0.2f) throw new Exception("flush 2 min after: " + m.Flush);
            if (m.Sweat < 0.4f) throw new Exception("sweat 2 min after: " + m.Sweat);
        });
        Test("Live_SpeedScalesTime", () =>
        {
            float a = run(new SkinLiveModel(), 300f, 0.5f, 1f, 0.1f).Sweat, b = run(new SkinLiveModel(), 150f, 0.5f, 2f, 0.1f).Sweat;
            if (Math.Abs(a - b) > 0.02f) throw new Exception("speed 2 for 150 s " + b + " vs speed 1 for 300 s " + a);
            var z = run(new SkinLiveModel(), 60f, 1f, 0f, 0.1f);
            Eq(0f, z.Sweat, "speed 0 sweat"); Eq(0f, z.Flush, "speed 0 flush");
        });
        Test("Live_StableAtLargeSteps", () =>
        {
            var m = run(new SkinLiveModel(), 2000f, 5f, 4f, 100f);
            if (m.Sweat < 0f || m.Sweat > 1f || m.Flush < 0f || m.Flush > 1f || float.IsNaN(m.Sweat)) throw new Exception("out of range: " + m.Sweat + " / " + m.Flush);
            m.Step(0.1f, float.NaN, 1f); // a bad motion sample (teleport, NaN) must not poison the state
            if (float.IsNaN(m.Sweat) || float.IsNaN(m.Flush)) throw new Exception("NaN after a bad sample");
        });
        Test("Quality_OursOnlyAtVaMsHighShaderQuality", () =>
        {
            Eq(true, SkinPresets.BelowHighShaderQuality(250), "VaM's Shader Quality Low (shader LOD 250)");
            Eq(true, SkinPresets.BelowHighShaderQuality(400), "Medium (400)");
            Eq(false, SkinPresets.BelowHighShaderQuality(600), "High (600)");
            Eq(false, SkinPresets.BelowHighShaderQuality(int.MaxValue), "Unity's default (never set)");
        });
        // v0.7: SkinLive publishes each Person's exertion for LivingCharacter (AppDomain "VamPerf.Life.Exertion")
        Test("Exertion_PublishedOnlyWhenAValueMovesEnough", () =>
        {
            var last = new Dictionary<string, float> { { "Person", 0.30f }, { "Person#2", 0.00f } };
            Eq(false, SkinLiveModel.ExertionChanged(last, new Dictionary<string, float> { { "Person", 0.31f }, { "Person#2", 0.01f } }), "small moves: kept");
            Eq(true, SkinLiveModel.ExertionChanged(last, new Dictionary<string, float> { { "Person", 0.33f }, { "Person#2", 0.00f } }), "a move above 0.02: new");
            Eq(true, SkinLiveModel.ExertionChanged(last, new Dictionary<string, float> { { "Person", 0.27f }, { "Person#2", 0.00f } }), "a FALL above 0.02: new");
        });
        Test("Exertion_PublishedWhenPersonsChange", () =>
        {
            var last = new Dictionary<string, float> { { "Person", 0.30f } };
            Eq(true, SkinLiveModel.ExertionChanged(last, new Dictionary<string, float> { { "Person", 0.30f }, { "Person#2", 0f } }), "a Person added");
            Eq(true, SkinLiveModel.ExertionChanged(last, new Dictionary<string, float>()), "a Person gone");
            Eq(true, SkinLiveModel.ExertionChanged(last, new Dictionary<string, float> { { "Person#3", 0.30f } }), "same count, another Person (renamed): new");
            Eq(true, SkinLiveModel.ExertionChanged(null, new Dictionary<string, float> { { "Person", 0f } }), "nothing published yet");
            Eq(false, SkinLiveModel.ExertionChanged(null, new Dictionary<string, float>()), "nothing to publish");
        });
        // v0.6 cloth: which worn items get the fabric shader (values from the Scene B scene's dump)
        Test("Cloth_FabricItemsOfAClothedScene", () =>
        {
            var ex = ClothRules.ParseExclude(ClothRules.DefaultExclude);
            Eq(true, ClothRules.Eligible("Author:Outfit Top", true, 0.46f, 2400, ex), "top: normal map, sheen, queue 2400");
            Eq(true, ClothRules.Eligible("Author:Outfit Boots", true, 0.46f, 2400, ex), "boots");
            Eq(true, ClothRules.Eligible("HarliHeels", true, 0.46f, 2400, ex), "shoes");
        });
        Test("Cloth_HairLashesBrowsEyesStayVaMs", () =>
        {
            var ex = ClothRules.ParseExclude(ClothRules.DefaultExclude);
            Eq(false, ClothRules.Eligible("Author:Outfit Hair", false, 0f, 2400, ex), "hair item: no sheen colour");
            Eq(false, ClothRules.Eligible("Author:Outfit Lashes", false, 0f, 2400, ex), "lashes");
            Eq(false, ClothRules.Eligible("Author:Outfit Brows", false, 0.46f, 2400, ex), "brows: no normal map");
            Eq(false, ClothRules.Eligible("Someone:Enhanced Eyes Realastic", true, 0.46f, 2251, ex), "eye item: another queue");
            Eq(false, ClothRules.Eligible("Someone:Hair With Normals", true, 0.4f, 2400, ex), "a hair item that passes the rule: excluded by name");
        });
        Test("Cloth_ExcludeMatchesWordsNotParts", () =>
        {
            var ex = ClothRules.ParseExclude(ClothRules.DefaultExclude);
            // "brow" kept "Brown Jacket" out, "tear" "Tearaway", "lash" "Slashed", "hair" "Chair"
            foreach (var item in new[] { "Someone:Brown Jacket", "Someone:Tearaway Pants", "Someone:Slashed Top", "Someone:Office Chair Dress" })
                Eq(true, ClothRules.Eligible(item, true, 0.46f, 2400, ex), "a fabric item: " + item);
            // the words themselves, plural, and joined words still match
            foreach (var item in new[] { "Author:Outfit Brows", "Someone:Long Lashes", "Someone:HairBun", "Someone:Eyebrows", "Someone:Eyelashes Long", "Someone:Enhanced Eyes" })
                Eq(false, ClothRules.Eligible(item, true, 0.46f, 2400, ex), "not fabric: " + item);
        });
        Test("Cloth_ExcludeListParsing", () =>
        {
            var ex = ClothRules.ParseExclude(" Belt , ,SKIRT ");
            Eq(2, ex.Length, "empty parts dropped");
            Eq(false, ClothRules.Eligible("Author:Outfit Belt Skirt", true, 0.46f, 2400, ex), "case-insensitive part of the name");
            Eq(true, ClothRules.Eligible("Author:Outfit Top", true, 0.46f, 2400, ClothRules.ParseExclude("")), "empty list excludes nothing");
        });

        int failed = 0;
        foreach (var t in Tests)
        {
            _dir = Path.Combine(Path.GetTempPath(), "vamperf_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            try { t.Value(); Console.WriteLine("PASS " + t.Key); }
            catch (Exception e) { failed++; Console.WriteLine("FAIL " + t.Key + ": " + e.Message); }
            finally { try { Directory.Delete(_dir, true); } catch { } }
        }
        Console.WriteLine((Tests.Count - failed) + " passed, " + failed + " failed");
        return failed;
    }
}
