using System;

namespace VamPerf.SkinShader
{
    /// <summary>
    /// Skin-upgrade presets (Unity-free, unit-tested). Stock = VaM's look. Natural / Soft = milder
    /// starting values; Cinematic = the hand-tuned full look. "My look" is not built in: it is the
    /// user's own look, kept by SkinUpgrades (moving a slider by hand stores it there). Translucency thinness 0.45 = the
    /// value the user tuned in session 1 (Natural/Soft had none given).
    /// </summary>
    internal static class SkinPresets
    {
        internal const string Stock = "Stock", Natural = "Natural", Soft = "Soft", Cinematic = "Cinematic", MyLook = "My look", Custom = "Custom";
        internal static readonly string[] Names = { Stock, Natural, Soft, Cinematic, MyLook, Custom };

        /// <summary>What these values are called: a built-in preset they equal, else "My look" if they equal it, else Custom.</summary>
        internal static string Label(SliderValues v, SliderValues myLook)
        {
            return Match(v) ?? (myLook != null && Same(myLook, v) ? MyLook : Custom);
        }

        private static bool Same(SliderValues p, SliderValues v)
        {
            return Near(p.Sss, v.Sss) && Near(p.RedEdges, v.RedEdges) && Near(p.Trans, v.Trans) && Near(p.Spec2, v.Spec2)
                && (p.Trans <= 0f || Near(p.Thin, v.Thin));
        }

        internal static SliderValues Copy(SliderValues v)
        {
            return v == null ? null : new SliderValues { Sss = v.Sss, RedEdges = v.RedEdges, Trans = v.Trans, Spec2 = v.Spec2, Thin = v.Thin };
        }

        /// <summary>A copy of a built-in preset's values; null for "My look" and unknown names.</summary>
        internal static SliderValues Get(string name)
        {
            switch (name)
            {
                case Stock: return new SliderValues { Thin = 0.45f };
                case Natural: return new SliderValues { Sss = 0.35f, RedEdges = 0.40f, Trans = 0.15f, Spec2 = 0.40f, Thin = 0.45f };
                case Soft: return new SliderValues { Sss = 0.80f, RedEdges = 0.50f, Trans = 0.25f, Spec2 = 0.25f, Thin = 0.45f };
                case Cinematic: return new SliderValues { Sss = 0.64f, RedEdges = 0.83f, Trans = 0.23f, Spec2 = 0.87f, Thin = 0.45f };
                default: return null;
            }
        }

        /// <summary>The built-in preset these slider values equal (each within 0.005), else null. Thinness only counts while
        /// translucency is on (it changes nothing otherwise).</summary>
        internal static string Match(SliderValues v)
        {
            foreach (string n in Names)
            {
                var p = Get(n);
                if (p != null && Same(p, v)) return n;
            }
            return null;
        }

        private static bool Near(float a, float b) { return Math.Abs(a - b) <= 0.005f; }

        /// <summary>"Sss=..;RedEdges=..;Trans=..;Spec2=..;Thin=.." (the "My look values" config entry).</summary>
        internal static string Format(SliderValues v)
        {
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, "Sss={0:R};RedEdges={1:R};Trans={2:R};Spec2={3:R};Thin={4:R}",
                v.Sss, v.RedEdges, v.Trans, v.Spec2, v.Thin);
        }

        /// <summary>Format's text back; null when it holds no slider value. Sliders clamped to 0..1, thinness to 0.1..4.</summary>
        internal static SliderValues Parse(string s)
        {
            var v = new SliderValues();
            int n = 0;
            foreach (string part in (s ?? "").Split(';'))
            {
                string[] p = part.Split('=');
                float x;
                if (p.Length != 2 || !float.TryParse(p[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out x)
                    || float.IsNaN(x) || float.IsInfinity(x)) continue;
                float c = Math.Max(0f, Math.Min(1f, x));
                switch (p[0].Trim())
                {
                    case "Sss": v.Sss = c; n++; break;
                    case "RedEdges": v.RedEdges = c; n++; break;
                    case "Trans": v.Trans = c; n++; break;
                    case "Spec2": v.Spec2 = c; n++; break;
                    case "Thin": v.Thin = Math.Max(0.1f, Math.Min(4f, x)); break;
                }
            }
            return n > 0 ? v : null;
        }

        /// <summary>VaM's "Shader Quality" (its settings, or GiveMeFPS) sets Shader.globalMaximumLOD 250 / 400 / 600 for Low / Medium /
        /// High. Our skin shaders have no cheaper version, so below High VaM's own skin
        /// (at the quality the user asked for) is shown.</summary>
        public static bool BelowHighShaderQuality(int globalMaximumLod) { return globalMaximumLod < 600; }
    }

    /// <summary>
    /// The preset state (Unity-free, unit-tested; SkinUpgrades mirrors it into the config entries). A hand move makes the
    /// values Custom (kept, so choosing Custom later brings them back); My look changes only by SaveMyLook.
    /// </summary>
    internal sealed class SkinLook
    {
        public SliderValues Current, MyLook, Custom;
        public string Preset;

        public void HandMove(SliderValues v)
        {
            Current = SkinPresets.Copy(v); Custom = SkinPresets.Copy(v); Preset = SkinPresets.Custom;
        }

        /// <summary>False (nothing changes) for an unknown name or My look / Custom without stored values.</summary>
        public bool Choose(string name)
        {
            var v = SkinPresets.Get(name) ?? (name == SkinPresets.MyLook ? MyLook : name == SkinPresets.Custom ? Custom : null);
            if (v == null) return false;
            Current = SkinPresets.Copy(v); Preset = name;
            return true;
        }

        public void SaveMyLook()
        {
            MyLook = SkinPresets.Copy(Current); Preset = SkinPresets.MyLook;
        }

        /// <summary>At start: the label follows the values; Custom then holds what is set.</summary>
        public void FixLabel()
        {
            Preset = SkinPresets.Label(Current, MyLook);
            if (Preset == SkinPresets.Custom) Custom = SkinPresets.Copy(Current);
        }
    }
}
