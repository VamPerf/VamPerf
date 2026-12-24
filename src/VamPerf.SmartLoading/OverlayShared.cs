using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace VamPerf.SmartLoading
{
    /// <summary>
    /// What SmartLoading tells the loading overlay process (VamPerf.LoadingOverlay.exe), as a small key=value file the
    /// overlay polls (old Unity Mono's named pipes are unreliable; a file needs nothing but the disk). Shared source:
    /// compiled into the plugin (net35) and the overlay (net48). Unity-free (unit tests).
    /// </summary>
    public sealed class OverlayState
    {
        public int Seq;
        public string Nonce = "", Mode = "hidden"; // hidden | show | fadeout
        public bool Visible;
        public string Title = "", Creator = "", Step = "", Thumb = "", Music = "";
        public float Progress, LastSeconds = -1f, FadeSeconds = 0.6f, MusicVolume = 0.4f;
        public float MaxSeconds = 315f; // from the load start: the overlay goes by itself then, also when VaM never comes back
        public long LoadStartMs;
        public float[] Phases = new float[5];     // per phase 0..1 (packages, atoms, persons, textures, physics)
        public string[] Missing = new string[0], Trust = new string[0], Shots = new string[0];
        public int TrustToken, TrustMore; // PluginTrust's list token (an answer must name it) and how many packages follow the shown ones

        public void Save(string path) { if (!TrySave(path)) throw new IOException("state file busy: " + path); }

        /// <summary>false = the file stayed busy (the caller writes again in the next frame).</summary>
        public bool TrySave(string path)
        {
            var sb = new StringBuilder();
            Add(sb, "seq", Seq.ToString(CultureInfo.InvariantCulture)); Add(sb, "nonce", Nonce); Add(sb, "mode", Mode); Add(sb, "visible", Visible ? "1" : "0");
            Add(sb, "title", Title); Add(sb, "creator", Creator); Add(sb, "step", Step); Add(sb, "thumb", Thumb); Add(sb, "music", Music);
            Add(sb, "progress", F(Progress)); Add(sb, "last", F(LastSeconds)); Add(sb, "fade", F(FadeSeconds)); Add(sb, "volume", F(MusicVolume)); Add(sb, "limit", F(MaxSeconds));
            Add(sb, "start", LoadStartMs.ToString(CultureInfo.InvariantCulture));
            Add(sb, "trustToken", TrustToken.ToString(CultureInfo.InvariantCulture)); Add(sb, "trustMore", TrustMore.ToString(CultureInfo.InvariantCulture));
            var ph = new string[5]; for (int i = 0; i < 5; i++) ph[i] = F(i < Phases.Length ? Phases[i] : 0f);
            AddRaw(sb, "phases", Join(ph)); AddRaw(sb, "missing", Join(Missing)); AddRaw(sb, "trust", Join(Trust)); AddRaw(sb, "shots", Join(Shots));
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
            return ReplaceWith(tmp, path);
        }

        /// <summary>tmp -> path; the reader holds the file at most a moment (and lets it be deleted): a few quick tries.</summary>
        public static bool ReplaceWith(string tmp, string path)
        {
            for (int i = 0; ; i++)
            {
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(tmp, path);
                    return true;
                }
                catch (Exception e)
                {
                    if (!(e is IOException) && !(e is UnauthorizedAccessException)) throw;
                    if (i >= 3) return false;
                    System.Threading.Thread.Sleep(2);
                }
            }
        }

        /// <summary>How the overlay reads: shares read, write and delete, so the plugin's replace is never blocked by it.</summary>
        public static FileStream OpenForReading(string path) { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }

        /// <summary>null when missing, broken or zero-filled (the overlay then keeps what it has).</summary>
        public static OverlayState Load(string path)
        {
            string text;
            try
            {
                if (!File.Exists(path)) return null;
                using (var fs = OpenForReading(path)) using (var r = new StreamReader(fs, Encoding.UTF8)) text = r.ReadToEnd();
            }
            catch (Exception) { return null; }
            if (text.IndexOf('\0') >= 0) return null;
            var d = new Dictionary<string, string>();
            foreach (var line in text.Split('\n'))
            {
                int e = line.IndexOf('=');
                if (e > 0) d[line.Substring(0, e)] = line.Substring(e + 1).TrimEnd('\r');
            }
            if (!d.ContainsKey("seq")) return null;
            var s = new OverlayState();
            try
            {
                s.Seq = int.Parse(d["seq"], CultureInfo.InvariantCulture);
                s.Nonce = Un(Get(d, "nonce")); s.Mode = Un(Get(d, "mode")); s.Visible = Get(d, "visible") == "1";
                s.Title = Un(Get(d, "title")); s.Creator = Un(Get(d, "creator")); s.Step = Un(Get(d, "step")); s.Thumb = Un(Get(d, "thumb")); s.Music = Un(Get(d, "music"));
                s.Progress = P(Get(d, "progress"), 0f); s.LastSeconds = P(Get(d, "last"), -1f); s.FadeSeconds = P(Get(d, "fade"), 0.6f); s.MusicVolume = P(Get(d, "volume"), 0.4f); s.MaxSeconds = P(Get(d, "limit"), 315f);
                long st; s.LoadStartMs = long.TryParse(Get(d, "start"), NumberStyles.Integer, CultureInfo.InvariantCulture, out st) ? st : 0L;
                var ph = Split(Get(d, "phases")); for (int i = 0; i < 5 && i < ph.Length; i++) s.Phases[i] = P(ph[i], 0f);
                s.Missing = Split(Get(d, "missing")); s.Trust = Split(Get(d, "trust")); s.Shots = Split(Get(d, "shots"));
                int tt, tm;
                s.TrustToken = int.TryParse(Get(d, "trustToken"), NumberStyles.None, CultureInfo.InvariantCulture, out tt) ? tt : 0;
                s.TrustMore = int.TryParse(Get(d, "trustMore"), NumberStyles.None, CultureInfo.InvariantCulture, out tm) ? tm : 0;
            }
            catch (Exception) { return null; }
            return s;
        }

        private static string F(float v) { return v.ToString("0.####", CultureInfo.InvariantCulture); }
        private static float P(string s, float def) { float v; return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : def; }
        private static string Get(Dictionary<string, string> d, string k) { string v; return d.TryGetValue(k, out v) ? v : ""; }
        private static void Add(StringBuilder sb, string k, string v) { sb.Append(k).Append('=').Append(Esc(v ?? "")).Append('\n'); }
        private static void AddRaw(StringBuilder sb, string k, string escapedList) { sb.Append(k).Append('=').Append(escapedList).Append('\n'); }
        private static string Esc(string v) { return v.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "").Replace("|", "\\p"); }
        private static string Un(string v)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < v.Length; i++)
            {
                if (v[i] != '\\' || i + 1 >= v.Length) { sb.Append(v[i]); continue; }
                char c = v[++i];
                sb.Append(c == 'n' ? '\n' : c == 'p' ? '|' : c);
            }
            return sb.ToString();
        }
        private static string Join(string[] items)
        {
            if (items == null || items.Length == 0) return "";
            var e = new string[items.Length]; for (int i = 0; i < items.Length; i++) e[i] = Esc(items[i] ?? "");
            return string.Join("|", e); // Esc turned every '|' inside an item into \p
        }
        private static string[] Split(string v)
        {
            if (string.IsNullOrEmpty(v)) return new string[0];
            var parts = v.Split('|'); for (int i = 0; i < parts.Length; i++) parts[i] = Un(parts[i]);
            return parts;
        }
    }

    /// <summary>
    /// What the overlay sends back (answer.txt): a PluginTrust answer bound to this load (nonce) AND to the list the user saw
    /// (its token), or Escape (the user pressed Esc: drop the cover). Shared source.
    /// </summary>
    public static class AnswerFile
    {
        public const string Escape = "escape";

        public static void Write(string path, string nonce, string answer, int token)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, "nonce=" + nonce + "\nanswer=" + answer + "\ntoken=" + token.ToString(CultureInfo.InvariantCulture) + "\n");
            if (!OverlayState.ReplaceWith(tmp, path)) throw new IOException("answer file busy");
        }

        /// <summary>"Action@token", Escape, or null (none, another load's, or without a valid token); the file is consumed.</summary>
        public static string Take(string path, string nonce)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string n = null, a = null, t = null, text;
                using (var fs = OverlayState.OpenForReading(path)) using (var r = new StreamReader(fs, Encoding.UTF8)) text = r.ReadToEnd();
                File.Delete(path);
                foreach (var raw in text.Split('\n'))
                {
                    string line = raw.TrimEnd('\r');
                    if (line.StartsWith("nonce=", StringComparison.Ordinal)) n = line.Substring(6);
                    else if (line.StartsWith("answer=", StringComparison.Ordinal)) a = line.Substring(7);
                    else if (line.StartsWith("token=", StringComparison.Ordinal)) t = line.Substring(6);
                }
                if (n != nonce || string.IsNullOrEmpty(a)) return null;
                if (a == Escape) return Escape;
                int tok;
                if (t == null || !int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out tok)) return null;
                return a + "@" + tok.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception) { return null; }
        }
    }

    /// <summary>
    /// The progress the overlay shows: follows VaM's real steps, and between them moves on by time (the rest of the way in the
    /// rest of the last load's time, or asymptotically when unknown), so it never looks stuck during a freeze; never more than
    /// Headroom ahead of reality, never past 97 % before ready, never backwards; eased, so it glides instead of jumping.
    /// </summary>
    public sealed class ProgressEase
    {
        public const float Headroom = 0.2f;
        public const float HeadroomKnown = 0.5f; // the last time of this scene is known
        public float Value { get; private set; }

        public float Step(float dt, float real, float elapsed, float lastSeconds, bool ready)
        {
            float target, byTime = 0f;
            if (ready) target = 1f;
            else if (lastSeconds > 0f)
            {
                // a step that jumps ahead of the clock only slows the line down: it never waits for the clock
                target = real;
                byTime = Math.Min(real + HeadroomKnown, Value + (0.97f - Value) * dt / Math.Max(lastSeconds - elapsed, 0.35f * lastSeconds));
            }
            else
            {
                float est = 1f - (float)Math.Exp(-elapsed / 20f);
                float cap = Math.Min(0.97f, real + Headroom);
                float from = Math.Max(real, Value);
                float creep = cap - (cap - from) * (float)Math.Exp(-dt / 6f); // closes 1/6 of the gap to the cap per second
                target = Math.Max(real, Math.Min(cap, Math.Max(est, creep)));
            }
            float k = 1f - (float)Math.Exp(-dt / (ready ? 0.12f : 0.35f));
            float v = Math.Max(byTime, Value + (target - Value) * k);
            if (v < Value) v = Value;
            Value = Math.Min(1f, v);
            return Value;
        }

        public void Reset() { Value = 0f; }
    }
}
