using System;
using System.Collections.Generic;
using VamPerf.RealismStack;

// Tiny test runner (no packages): each test throws on failure; exit code = number of failures.
internal static class Program
{
    private static readonly List<KeyValuePair<string, Action>> Tests = new List<KeyValuePair<string, Action>>();
    private static void Test(string name, Action body) { Tests.Add(new KeyValuePair<string, Action>(name, body)); }
    private static void Eq(object expected, object actual, string what)
    {
        if (!Equals(expected, actual)) throw new Exception(what + ": expected " + expected + ", got " + actual);
    }

    private static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "read") // one-off check of a real .hdr file: size, mean, max
        {
            var im = HdrImage.Read(System.IO.File.ReadAllBytes(args[1])); double sum = 0; float max = 0;
            foreach (var v in im.Rgb) { sum += v; if (v > max) max = v; }
            Console.WriteLine(System.IO.Path.GetFileName(args[1]) + ": " + im.Width + " x " + im.Height + ", mean " + (sum / im.Rgb.Length).ToString("F3") + ", max " + max.ToString("F1"));
            return 0;
        }
        // v0.5 (user): our filmic / tone-map slot stands down while another post-processing stack runs in the scene
        Test("PostStacks_KnownStacksByTheirPluginNames", () =>
        {
            Eq("PostMagic", PostStacks.Match("MacGruber.PostMagic"), "type name");
            Eq("PostMagic", PostStacks.Match("plugin#0_MacGruber.PostMagic"), "storable id");
            Eq("Colortone", PostStacks.Match("TiSeb.Colortone.Colortone"), "Colortone");
            Eq("Post Processing", PostStacks.Match("plugin#2_moyashi.PostProcessing"), "moyashi's PostProcessing");
            Eq("Post Processing", PostStacks.Match("PostProcessingController"), "a PostProcessing plugin class");
            // Colortone is an asset, not a script : it comes through a CustomUnityAsset's asset URL
            Eq("Colortone", PostStacks.Match("TiSeb.Colortone.1:/Custom/Assets/TiSeb/Colortone.assetbundle"), "asset URL");
        });
        Test("PostStacks_OtherPluginsAndNullDoNotMatch", () =>
        {
            Eq(null, PostStacks.Match("VamTimeline.AtomPlugin"), "Timeline");
            Eq(null, PostStacks.Match("plugin#0_Glance"), "Glance");
            Eq(null, PostStacks.Match(null), "null");
            Eq(null, PostStacks.Match(""), "empty");
        });
        // v0.5 (user): LUTs from Custom/Images/LUT; community packs keep theirs in other folders (PostMagic's layout etc.)
        Test("Lut_FilesInAFolderNamedLikeALut", () =>
        {
            Eq(true, LutCatalog.IsLutPath("Custom/Images/LUT/my look.png"), "the user's own folder");
            Eq(true, LutCatalog.IsLutPath("Custom/Assets/MacGruber/PostMagic/LUT32/MarsLUT32.png"), "PostMagic layout");
            Eq(true, LutCatalog.IsLutPath("Custom/Assets/ICannotDie/LUT32/2024 Update 1/Retro 90s Films/a.png"), "nested");
            Eq(true, LutCatalog.IsLutPath("Custom/LUT/16 Dark Winter/Dark_Winter_01.png"), "Custom/LUT");
            Eq(true, LutCatalog.IsLutPath("Custom/Assets/SomeAuthor/LUTs/AmberLUT32.png"), "LUTs folder");
            Eq(true, LutCatalog.IsLutPath("Custom/Assets/MacGruber/PostMagic/BooMoon_LUT_PACK/Cinematic/x.png"), "folder name contains LUT");
        });
        Test("Lut_OtherImagesAreNotLuts", () =>
        {
            Eq(false, LutCatalog.IsLutPath("Custom/Atom/Person/Textures/Fluted_D.png"), "'lut' inside a word");
            Eq(false, LutCatalog.IsLutPath("Custom/Assets/MacGruber/PostMagic/Lens Dirt/LensDirt00.png"), "lens dirt");
            Eq(false, LutCatalog.IsLutPath("Custom/Images/LUT/readme.txt"), "not an image");
            Eq(false, LutCatalog.IsLutPath(null), "null");
        });
        Test("Lut_StripSizes", () =>
        {
            Eq(32, LutCatalog.StripSize(1024, 32), "1024x32");
            Eq(16, LutCatalog.StripSize(256, 16), "256x16");
            Eq(64, LutCatalog.StripSize(4096, 64), "4096x64");
            Eq(0, LutCatalog.StripSize(512, 512), "a square picture");
            Eq(0, LutCatalog.StripSize(1024, 31), "wrong height");
            Eq(0, LutCatalog.StripSize(4, 2), "too small");
        });
        Test("Lut_DisplayName", () =>
        {
            Eq("MarsLUT32 (MacGruber.PostMagic.4)", LutCatalog.DisplayName("MacGruber.PostMagic.4:/Custom/Assets/MacGruber/PostMagic/LUT32/MarsLUT32.png"), "package");
            Eq("my look", LutCatalog.DisplayName("Custom/Images/LUT/my look.png"), "own file");
            Eq("", LutCatalog.DisplayName(""), "none");
        });

        // v0.6: HDRI files as environment light: Radiance .hdr (RGBE) read without Unity
        Test("Hdr_ReadsRunLengthScanlines", () =>
        {
            var b = new List<byte>(System.Text.Encoding.ASCII.GetBytes("#?RADIANCE\nFORMAT=32-bit_rle_rgbe\nEXPOSURE=1\n\n-Y 2 +X 8\n"));
            // row 0: R run 8 x 128, G literal 8 x 64, B run 8 x 32, E run 8 x 129 -> (1, 0.5, 0.25)
            b.AddRange(new byte[] { 2, 2, 0, 8, 136, 128, 8, 64, 64, 64, 64, 64, 64, 64, 64, 136, 32, 136, 129 });
            // row 1: exponent 0 = black
            b.AddRange(new byte[] { 2, 2, 0, 8, 136, 200, 136, 200, 136, 200, 136, 0 });
            var img = HdrImage.Read(b.ToArray());
            Eq(8, img.Width, "width"); Eq(2, img.Height, "height");
            Eq(1f, img.Rgb[0], "r"); Eq(0.5f, img.Rgb[1], "g"); Eq(0.25f, img.Rgb[2], "b");
            Eq(1f, img.Rgb[3 * 7], "last pixel of row 0");
            Eq(0f, img.Rgb[3 * (8 + 3)], "row 1 black (exponent 0)");
        });
        Test("Hdr_ReadsFlatScanlines", () =>
        {
            var b = new List<byte>(System.Text.Encoding.ASCII.GetBytes("#?RGBE\nFORMAT=32-bit_rle_rgbe\n\n-Y 1 +X 2\n"));
            b.AddRange(new byte[] { 128, 64, 32, 129, 128, 128, 128, 130 }); // narrower than 8: plain RGBE pixels
            var img = HdrImage.Read(b.ToArray());
            Eq(2, img.Width, "width"); Eq(0.5f, img.Rgb[1], "g of pixel 0"); Eq(2f, img.Rgb[3], "r of pixel 1 (exponent 130)");
        });
        Test("Hdr_RejectsWhatItCannotRead", () =>
        {
            // (the orientation case carries its FORMAT line, so the orientation is what is refused; 8192 x 4096 =
            // above the 4096 x 2048 cap)
            foreach (var bad in new[] { "P6\n2 2\n255\n", "#?RADIANCE\nFORMAT=32-bit_rle_xyze\n\n-Y 1 +X 1\n", "#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n+X 4 -Y 2\n", "#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 4096 +X 8192\n" })
            {
                bool threw = false;
                try { HdrImage.Read(System.Text.Encoding.ASCII.GetBytes(bad + "\0\0\0\0\0\0\0\0")); } catch (FormatException) { threw = true; }
                Eq(true, threw, "refused: " + bad.Replace("\n", "|"));
            }
        });
        Test("Hdr_RejectsCutShortDataAndBadRuns", () =>
        {
            var head = System.Text.Encoding.ASCII.GetBytes("#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 2 +X 8\n");
            var cut = new List<byte>(head); cut.AddRange(new byte[] { 2, 2, 0, 8, 136, 128 }); // row 0 stops after one run
            var run = new List<byte>(head); run.AddRange(new byte[] { 2, 2, 0, 8, 137, 128, 8, 64, 64, 64, 64, 64, 64, 64, 64, 136, 32, 136, 129 }); // a run of 9 in a row of 8
            foreach (var bad in new[] { cut, run })
            {
                string msg = null;
                try { HdrImage.Read(bad.ToArray()); } catch (FormatException e) { msg = e.Message; }
                Eq(true, msg != null, "refused");
            }
        });
        Test("Hdr_SizeCapAcceptsA4kPanorama", () =>
        {
            string msg = null; // a 4096 x 2048 header passes the size check and fails only on the (missing) pixel data
            try { HdrImage.Read(System.Text.Encoding.ASCII.GetBytes("#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 2048 +X 4096\n\0\0\0\0")); } catch (FormatException e) { msg = e.Message; }
            Eq(true, msg != null && !msg.Contains("size"), "4K passes the size check: " + msg);
            msg = null; // 8192 x 4096 is refused for its size, before any pixel is read
            try { HdrImage.Read(System.Text.Encoding.ASCII.GetBytes("#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 4096 +X 8192\n\0\0\0\0")); } catch (FormatException e) { msg = e.Message; }
            Eq(true, msg != null && msg.Contains("size"), "8K refused for its size: " + msg);
        });
        Test("Hdr_EquirectDirections", () =>
        {
            float u, v;
            HdrImage.DirToUv(0f, 1f, 0f, out u, out v); Eq(0f, (float)Math.Round(v, 3), "up = top row");
            HdrImage.DirToUv(0f, -1f, 0f, out u, out v); Eq(1f, (float)Math.Round(v, 3), "down = bottom row");
            HdrImage.DirToUv(0f, 0f, 1f, out u, out v); Eq(0.5f, (float)Math.Round(u, 3), "forward (+z) = the middle"); Eq(0.5f, (float)Math.Round(v, 3), "horizon");
            HdrImage.DirToUv(1f, 0f, 0f, out u, out v); Eq(0.75f, (float)Math.Round(u, 3), "+x a quarter to the right");
        });
        Test("Hdr_HalfAveragesAndSampleWraps", () =>
        {
            var img = new HdrImage(2, 2, new float[] { 1, 1, 1, 3, 3, 3, 1, 1, 1, 3, 3, 3 });
            var h = img.Half();
            Eq(1, h.Width, "half width"); Eq(2f, h.Rgb[0], "average");
            float r, g, b2;
            img.Sample(0.999f, 0.25f, out r, out g, out b2); // u wraps: halfway between the last column (3) and the first (1)
            Eq(true, r > 1.5f && r < 2.5f, "wraps across the seam: " + r);
        });
        Test("Hdr_KneeKeepsNormalValuesAndLimitsSources", () =>
        {
            Eq(0.5f, HdrImage.Knee(0.5f, 1f, 3f), "below the start unchanged");
            Eq(1f, HdrImage.Knee(1f, 1f, 3f), "continuous at the start");
            float a = HdrImage.Knee(2f, 1f, 3f), b = HdrImage.Knee(51f, 1f, 3f), c = HdrImage.Knee(40000f, 1f, 3f);
            Eq(true, a > 1f && a < 2f, "compressed above the start: " + a);
            Eq(true, a < b && b < c, "monotonic: " + a + " " + b + " " + c);
            Eq(true, c < 3f && c > 2.99f, "approaches the maximum: " + c);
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
