using System;
using System.Collections.Generic;

namespace VamPerf.SkinShader
{
    /// <summary>
    /// v0.6 cloth (Unity-free, unit-tested): which worn items get the fabric shader. VaM draws every wrapped item (clothing,
    /// hair items, lashes, brows, eye items) with one clothing shader, so: a normal map, a sheen colour above 0 and VaM's
    /// clothing queue 2400 (the Scene B scene: top, shorts, skirt, gloves, boots, suit, shoes pass; hair and lashes have no sheen
    /// colour, brows no normal map, eye items other queues), and no word of the item's name (or its plural) on the exclude list.
    /// </summary>
    internal static class ClothRules
    {
        public const string DefaultExclude = "hair,lash,eyelash,brow,eyebrow,eye,tear";
        public const int ClothQueue = 2400;

        public static string[] ParseExclude(string list)
        {
            var r = new List<string>();
            foreach (var p in (list ?? "").Split(','))
            {
                string t = p.Trim();
                if (t.Length > 0) r.Add(t);
            }
            return r.ToArray();
        }

        public static bool Eligible(string itemName, bool hasNormalMap, float specColorMax, int queue, string[] exclude)
        {
            if (!hasNormalMap || specColorMax <= 0.001f || queue != ClothQueue) return false;
            var words = Words(itemName);
            foreach (var e in exclude)
            {
                string t = e.ToLowerInvariant();
                foreach (var w in words) if (w == t || w == t + "s" || w == t + "es") return false; // a whole word or its plural ("brow" kept "Brown Jacket" out)
            }
            return true;
        }

        // the words of an item name, lower case: split at anything that is not a letter and where a lower-case letter meets an
        // upper-case one ("Author:Outfit Brows" -> author, outfit, brows; "HairBun" -> hair, bun)
        internal static List<string> Words(string name)
        {
            var r = new List<string>();
            var sb = new System.Text.StringBuilder();
            string s = name ?? "";
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool split = !char.IsLetter(c) || (char.IsUpper(c) && i > 0 && char.IsLower(s[i - 1]));
                if (split && sb.Length > 0) { r.Add(sb.ToString().ToLowerInvariant()); sb.Length = 0; }
                if (char.IsLetter(c)) sb.Append(c);
            }
            if (sb.Length > 0) r.Add(sb.ToString().ToLowerInvariant());
            return r;
        }
    }
}
