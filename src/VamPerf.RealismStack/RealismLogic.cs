using System;

namespace VamPerf.RealismStack
{
    /// <summary>
    /// Other post-processing stacks a scene can run as plugins (v0.5): while one is there our filmic / tone-map slot
    /// stands down (it grades the picture itself; two gradings stack up), AO and contact shadows stay. Recognised by the
    /// plugin's own class name or VaM's storable id ("plugin#N_Class"), as VaM shows them; nothing of theirs is opened.
    /// Unity-free (tests\VamPerf.RealismStack.Tests).
    /// </summary>
    public static class PostStacks
    {
        private static readonly string[][] Known =
        {
            new[] { "postmagic", "PostMagic" },            // MacGruber.PostMagic
            new[] { "colortone", "Colortone" },            // TiSeb.Colortone
            new[] { "postprocessing", "Post Processing" }, // moyashi.PostProcessing (Hub 37521)
        };

        /// <summary>The stack's name, or null.</summary>
        public static string Match(string typeOrStoreId)
        {
            if (string.IsNullOrEmpty(typeOrStoreId)) return null;
            string s = typeOrStoreId.ToLowerInvariant();
            foreach (var k in Known) if (s.Contains(k[0])) return k[1];
            return null;
        }
    }

    /// <summary>
    /// Colour look-up tables for our grade pass (v0.5): the user's own Custom/Images/LUT, and the community packs, which
    /// keep theirs in folders named LUT / LUTs / LUT32 / ..._LUT_PACK (PostMagic's layout and others), as 2D strips
    /// (Unity's layout: size*size x size, e.g. 1024x32; red along x in a slice, blue = the slice, green up).
    /// </summary>
    public static class LutCatalog
    {
        public const string OwnFolder = "Custom/Images/LUT";

        /// <summary>A .png inside a folder whose name is LUT-like ("LUT", "LUTs", "LUT32", "BooMoon_LUT_PACK"; not "Fluted").</summary>
        public static bool IsLutPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string p = path.Replace('\\', '/');
            int colon = p.IndexOf(":/", StringComparison.Ordinal);
            if (colon >= 0) p = p.Substring(colon + 2);
            if (!p.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return false;
            var parts = p.Split('/');
            for (int i = 0; i < parts.Length - 1; i++) if (LutWord(parts[i])) return true; // folders only, not the file name
            return false;
        }

        private static bool LutWord(string seg)
        {
            string u = seg.ToUpperInvariant();
            for (int i = u.IndexOf("LUT", StringComparison.Ordinal); i >= 0; i = u.IndexOf("LUT", i + 1, StringComparison.Ordinal))
            {
                bool before = i == 0 || !char.IsLetter(u[i - 1]);
                bool after = i + 3 >= u.Length || !char.IsLetter(u[i + 3]) || (u[i + 3] == 'S' && (i + 4 >= u.Length || !char.IsLetter(u[i + 4])));
                if (before && after) return true;
            }
            return false;
        }

        /// <summary>The cube size of a strip (32 for 1024x32), 0 when the picture is not a LUT strip.</summary>
        public static int StripSize(int width, int height) { return height >= 8 && height <= 128 && width == height * height ? height : 0; }

        /// <summary>"MarsLUT32 (MacGruber.PostMagic.4)" for a package file, "my look" for the user's own.</summary>
        public static string DisplayName(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string p = path.Replace('\\', '/');
            int colon = p.IndexOf(":/", StringComparison.Ordinal);
            string file = p.Substring(p.LastIndexOf('/') + 1);
            int dot = file.LastIndexOf('.');
            if (dot > 0) file = file.Substring(0, dot);
            return colon > 0 ? file + " (" + p.Substring(0, colon) + ")" : file;
        }
    }
}
