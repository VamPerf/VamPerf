using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VamPerf.SkinShader
{
    /// <summary>The four skin-upgrade sliders, 0..1 each (0 = VaM's stock look and cost), + translucency thinness (0.1..4).</summary>
    internal sealed class SliderValues
    {
        public float Sss, RedEdges, Trans, Spec2;
        public float Thin = 1f;
        public bool AnyOn { get { return Sss > 0f || RedEdges > 0f || Trans > 0f || Spec2 > 0f; } }
    }

    /// <summary>What the flushed copy holds: the current values, the chosen preset and the user's own look ("My look").</summary>
    internal sealed class SliderCopy
    {
        public SliderValues Current;
        public string Preset;       // null in copies written before presets existed
        public SliderValues MyLook; // null when none was saved
        public SliderValues Custom; // the last hand-tuned values; null when none
        // tuning values outside the four sliders, by name (specular roughness, pores, sweat, flush ...); empty in old copies
        public readonly System.Collections.Generic.Dictionary<string, float> Extras = new System.Collections.Generic.Dictionary<string, float>();
    }

    /// <summary>One save a short while after the LAST change instead of one per change (a slider drag in the settings window
    /// fires dozens of change events; each save rewrites and flushes two files). Times in seconds, any clock.</summary>
    internal sealed class Debounce
    {
        private readonly float _delay;
        private float _last;
        public bool Pending { get; private set; }
        public Debounce(float delaySeconds) { _delay = delaySeconds; }
        public void Touch(float now) { _last = now; Pending = true; }
        /// <summary>True once, when a change is pending and the delay has passed since the last one.</summary>
        public bool Due(float now) { if (!Pending || now - _last < _delay) return false; Pending = false; return true; }
        /// <summary>True once if a change is pending, whatever the time (shutdown).</summary>
        public bool Take() { bool p = Pending; Pending = false; return p; }
    }

    /// <summary>Set while we change config entries ourselves (preset, start), so their change events are not taken as hand
    /// moves. Always released, also when a cfg save inside throws (else every later slider move would be ignored).</summary>
    internal sealed class Reentry
    {
        public bool Active { get; private set; }
        public void Run(Action body) { Active = true; try { body(); } finally { Active = false; } }
    }

    /// <summary>
    /// Unity-free slider persistence (unit-tested in tests\VamPerf.SkinShader.Tests). A power cut can zero-fill files
    /// written shortly before, so the tuned values also live in a copy written through to disk: temp file
    /// with write-through + FlushFileBuffers, then File.Replace (the previous copy becomes .bak). Load falls back to .bak.
    /// </summary>
    internal static class SliderStore
    {
        internal const string KwSss = "VAMPERF_SSS", KwRedEdge = "VAMPERF_REDEDGE", KwTrans = "VAMPERF_TRANS", KwSpec2 = "VAMPERF_SPEC2";

        // The raw handle, NOT FileStream.SafeFileHandle: VaM's old Mono makes a new owning SafeFileHandle on every access of that
        // property and does not keep it; its finalizer closes the handle number again at some later garbage collection, when
        // Windows has long given that number to another file ("Invalid handle" errors on other plugins' files).
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FlushFileBuffers(IntPtr handle);

#pragma warning disable 618 // FileStream.Handle is marked obsolete on newer runtimes (the unit tests build there); it is the safe one here
        private static bool Flush(FileStream fs) { return FlushFileBuffers(fs.Handle); }
#pragma warning restore 618

        internal static void Save(string path, SliderValues v, string preset = null, SliderValues myLook = null, SliderValues custom = null,
            System.Collections.Generic.IDictionary<string, float> extras = null)
        {
            string tmp = path + ".tmp";
            var sb = new StringBuilder(Lines("", v));
            if (preset != null) sb.Append("Preset=").Append(preset).Append('\n');
            if (myLook != null) sb.Append(Lines("MyLook.", myLook));
            if (custom != null) sb.Append(Lines("Custom.", custom));
            if (extras != null)
                foreach (var kv in extras) sb.Append("X.").Append(kv.Key).Append('=').Append(kv.Value.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
            byte[] bytes = Encoding.ASCII.GetBytes(sb.ToString());
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush();
                Flush(fs);
            }
            if (File.Exists(path)) File.Replace(tmp, path, path + ".bak");
            else File.Move(tmp, path);
        }

        private static string Lines(string prefix, SliderValues v)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}Sss={1:R}\n{0}RedEdges={2:R}\n{0}Trans={3:R}\n{0}Spec2={4:R}\n{0}Thin={5:R}\n",
                prefix, v.Sss, v.RedEdges, v.Trans, v.Spec2, v.Thin);
        }

        /// <summary>The copy, else its .bak; null when neither holds a value (missing, zero-filled, unreadable).</summary>
        internal static SliderCopy Load(string path) { return Parse(path) ?? Parse(path + ".bak"); }

        private static SliderCopy Parse(string file)
        {
            try
            {
                if (!File.Exists(file)) return null;
                var c = new SliderCopy { Current = new SliderValues() };
                int n = 0;
                foreach (string line in File.ReadAllText(file, Encoding.ASCII).Split('\n'))
                {
                    string[] p = line.Split('=');
                    if (p.Length != 2) continue;
                    string key = p[0].Trim();
                    if (key == "Preset") { c.Preset = p[1].Trim(); continue; }
                    SliderValues target = c.Current;
                    if (key.StartsWith("MyLook.")) { if (c.MyLook == null) c.MyLook = new SliderValues(); target = c.MyLook; key = key.Substring(7); }
                    else if (key.StartsWith("Custom.")) { if (c.Custom == null) c.Custom = new SliderValues(); target = c.Custom; key = key.Substring(7); }
                    float x;
                    bool ok = float.TryParse(p[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out x) && !float.IsNaN(x) && !float.IsInfinity(x);
                    if (key.StartsWith("X.")) { if (ok && key.Length > 2) c.Extras[key.Substring(2)] = x; continue; } // the entry's own range clamps it
                    float v01 = ok ? Math.Max(0f, Math.Min(1f, x)) : 0f;
                    switch (key)
                    {
                        case "Sss": target.Sss = v01; break;
                        case "RedEdges": target.RedEdges = v01; break;
                        case "Trans": target.Trans = v01; break;
                        case "Spec2": target.Spec2 = v01; break;
                        case "Thin": target.Thin = ok ? Math.Max(0.1f, Math.Min(4f, x)) : 1f; break;
                        default: continue;
                    }
                    if (target == c.Current) n++;
                }
                return n > 0 ? c : null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        /// <summary>The cfg lost our whole section (a power cut zero-filled it and BepInEx recreated it) while a copy exists:
        /// take the copy, also when its values are all 0 (Stock chosen: My look and the preset still come back). A cfg that
        /// HAS the section keeps its values, even all 0 (test runs write one).</summary>
        internal static bool ShouldRecover(bool cfgHasSection, SliderValues saved)
        {
            return !cfgHasSection && saved != null;
        }

        /// <summary>True when the cfg text has a line "[section]" (BepInEx section header).</summary>
        internal static bool HasSection(string cfgText, string section)
        {
            if (cfgText == null) return false;
            string header = "[" + section + "]";
            foreach (string line in cfgText.Split('\n'))
                if (line.Trim() == header) return true;
            return false;
        }

        /// <summary>A slider below 0.005 counts as 0: a drag "to 0" in the settings window often stops at 0.001-0.004, which
        /// would keep the effect's shader keyword (its whole cost) for nothing visible. NaN and negatives are 0 too.</summary>
        internal static float Snap(float v) { return v >= 0.005f ? v : 0f; }

        /// <summary>The values the shader gets: each slider snapped (thinness as is).</summary>
        internal static SliderValues Snapped(SliderValues v)
        {
            return new SliderValues { Sss = Snap(v.Sss), RedEdges = Snap(v.RedEdges), Trans = Snap(v.Trans), Spec2 = Snap(v.Spec2), Thin = v.Thin };
        }

        /// <summary>Keywords to enable, in the order SSS, REDEDGE, TRANS, SPEC2: one per slider that is on (Snap).</summary>
        internal static string[] Keywords(SliderValues v)
        {
            var k = new System.Collections.Generic.List<string>();
            if (Snap(v.Sss) > 0f) k.Add(KwSss);
            if (Snap(v.RedEdges) > 0f) k.Add(KwRedEdge);
            if (Snap(v.Trans) > 0f) k.Add(KwTrans);
            if (Snap(v.Spec2) > 0f) k.Add(KwSpec2);
            return k.ToArray();
        }

        /// <summary>Push a file another writer just saved (BepInEx's cfg) through to disk; false if it cannot be opened.</summary>
        internal static bool FlushFile(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                    return Flush(fs);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
