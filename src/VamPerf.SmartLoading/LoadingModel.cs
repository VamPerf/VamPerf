using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace VamPerf.SmartLoading
{
    /// <summary>How long each scene took to load last time (scene path -> seconds), for the estimate. Unity-free (unit tests:
    /// tests\VamPerf.SmartLoading.Tests). File: one "seconds TAB scene" line per scene, newest last; bad lines are skipped (a
    /// zero-filled file after a power cut is simply empty).</summary>
    public sealed class LoadTimes
    {
        public const int MaxScenes = 200;
        private readonly List<KeyValuePair<string, float>> _order = new List<KeyValuePair<string, float>>(); // oldest first

        public float? Last(string scene)
        {
            for (int i = _order.Count - 1; i >= 0; i--) if (_order[i].Key == scene) return _order[i].Value;
            return null;
        }

        public void Record(string scene, float seconds)
        {
            if (string.IsNullOrEmpty(scene) || !(seconds > 0f) || float.IsInfinity(seconds)) return;
            _order.RemoveAll(kv => kv.Key == scene);
            _order.Add(new KeyValuePair<string, float>(scene, seconds));
            if (_order.Count > MaxScenes) _order.RemoveRange(0, _order.Count - MaxScenes);
        }

        public static LoadTimes Load(string path)
        {
            var t = new LoadTimes();
            string[] lines;
            try { if (!File.Exists(path)) return t; lines = File.ReadAllLines(path); }
            catch (Exception) { return t; }
            foreach (var line in lines)
            {
                int tab = line.IndexOf('\t');
                if (tab <= 0 || tab == line.Length - 1) continue;
                float s;
                if (!float.TryParse(line.Substring(0, tab), NumberStyles.Float, CultureInfo.InvariantCulture, out s)) continue;
                t.Record(line.Substring(tab + 1), s);
            }
            return t;
        }

        public void Save(string path)
        {
            var sb = new StringBuilder();
            foreach (var kv in _order) sb.Append(kv.Value.ToString("0.###", CultureInfo.InvariantCulture)).Append('\t').Append(kv.Key).Append('\n');
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, sb.ToString());
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }
    }

    /// <summary>v0.5 (crossfade between shots): a shot counts only when the view changed since the last one (moved more than
    /// 0.35 m or turned more than 20 degrees), so the 2-3 shots of a scene are really different pictures.</summary>
    public static class ShotRule
    {
        public static bool Different(double[] p0, double[] f0, double[] p1, double[] f1, double minMove = 0.35, double minAngleDeg = 20)
        {
            if (p0 == null || f0 == null) return true;
            double dx = p1[0] - p0[0], dy = p1[1] - p0[1], dz = p1[2] - p0[2];
            if (Math.Sqrt(dx * dx + dy * dy + dz * dz) > minMove) return true;
            double n0 = Math.Sqrt(f0[0] * f0[0] + f0[1] * f0[1] + f0[2] * f0[2]), n1 = Math.Sqrt(f1[0] * f1[0] + f1[1] * f1[1] + f1[2] * f1[2]);
            if (n0 < 1e-9 || n1 < 1e-9) return true;
            double c = (f0[0] * f1[0] + f0[1] * f1[1] + f0[2] * f1[2]) / (n0 * n1);
            return Math.Acos(Math.Max(-1.0, Math.Min(1.0, c))) * 180.0 / Math.PI > minAngleDeg;
        }
    }

    public enum LoadPhase { Packages, Atoms, Persons, Textures, Physics }

    /// <summary>
    /// The load's phases from VaM's own state (packages -> atoms -> persons -> textures -> physics) and when
    /// the scene is ready to be shown (settle, then fade): VaM's load done, its texture queue empty, VamPerf Stability done
    /// settling and our skin applied (null = that module absent). Phases never go backwards. Unity-free (unit tests).
    /// </summary>
    public sealed class PhaseTracker
    {
        public float MaxCoverSeconds = 20f; // after VaM's own load: show the scene anyway (a stuck queue never blocks it)
        public float MaxTotalSeconds = 300f; // from the load start, also while VaM still says "loading" (its load can die)
        public LoadPhase Phase { get; private set; }
        public float PhaseProgress { get; private set; }
        public bool Ready { get; private set; }
        public bool TimedOut { get; private set; }
        public bool EndedWhileLoading { get; private set; } // MaxTotalSeconds ran out before VaM's own load ended
        public float Overall { get { return Ready ? 1f : Math.Min(0.99f, ((int)Phase + PhaseProgress) / 5f); } }
        private float _vamDoneAt = -1f, _beginAt;
        private int _peakImages, _peakChars;

        public void Begin(float now)
        {
            Phase = LoadPhase.Packages; PhaseProgress = 0f; Ready = false; TimedOut = false; EndedWhileLoading = false;
            _vamDoneAt = -1f; _peakImages = 0; _peakChars = 0; _beginAt = now;
        }

        private void Advance(LoadPhase p)
        {
            if (p <= Phase) return;
            Phase = p; PhaseProgress = 0f;
        }

        /// <summary>VaM's loading status text (SuperController.UpdateLoadingStatus).</summary>
        public void Status(string text, float now)
        {
            if (text == null) return;
            if (text.StartsWith("Waiting for async load from", StringComparison.Ordinal)) Advance(LoadPhase.Persons);
            else if (text.StartsWith("Loading Atom", StringComparison.Ordinal) || text.StartsWith("Restoring atom", StringComparison.Ordinal) || text.StartsWith("Post-Restore", StringComparison.Ordinal)) Advance(LoadPhase.Atoms);
        }

        /// <summary>VaM's loading slider (2 steps per atom + 2).</summary>
        public void Slider(float value, float max)
        {
            if (Phase == LoadPhase.Atoms && max > 0f) PhaseProgress = Math.Max(PhaseProgress, Math.Min(1f, value / max));
        }

        /// <summary>VaM's "Character Load: ..." hold flags still waiting.</summary>
        public void CharacterFlags(int waiting)
        {
            if (Phase != LoadPhase.Persons) return;
            _peakChars = Math.Max(_peakChars, waiting);
            PhaseProgress = Math.Max(PhaseProgress, _peakChars > 0 ? 1f - (float)waiting / _peakChars : 1f); // never back
        }

        /// <param name="stabilityActive">VamPerf.Load.Active (null = Stability absent)</param>
        /// <param name="skinReady">VamPerf.Skin.Ready (null = SkinShader absent or off)</param>
        public void Update(float now, bool vamLoading, int imagesPending, bool? stabilityActive, bool? skinReady)
        {
            if (Ready) return;
            if (now - _beginAt > MaxTotalSeconds) { Ready = true; TimedOut = true; EndedWhileLoading = vamLoading; return; }
            if (vamLoading) return;
            if (_vamDoneAt < 0f) _vamDoneAt = now;
            bool textures = imagesPending <= 0, settled = stabilityActive != true, skin = skinReady != false;
            if (!textures)
            {
                Advance(LoadPhase.Textures);
                _peakImages = Math.Max(_peakImages, imagesPending);
                if (Phase == LoadPhase.Textures) PhaseProgress = Math.Max(PhaseProgress, 1f - (float)imagesPending / _peakImages);
            }
            else Advance(LoadPhase.Physics);
            if (Phase == LoadPhase.Physics) PhaseProgress = Math.Max(PhaseProgress, settled ? (skin ? 1f : 0.9f) : 0.5f);
            if (textures && settled && skin) { Ready = true; return; }
            if (now - _vamDoneAt > MaxCoverSeconds) { Ready = true; TimedOut = true; }
        }
    }

    public enum LoadEdge { None, Start, Restart }

    /// <summary>
    /// When a cover starts: only on a RISING edge of VaM's isLoading or of Stability's Load.Active (a flag
    /// that stays true after our cover ended by its limit, or after Esc, never brings the cover back); a new VaM load while
    /// our cover is still up after VaM's previous load ended (a second scene, "new scene", a merge) restarts it.
    /// </summary>
    public sealed class LoadGate
    {
        private bool _vamWas, _stabWas, _vamFell;

        public LoadEdge Step(bool inLoad, bool vamLoading, bool? stabilityActive)
        {
            bool stab = stabilityActive == true;
            // a Stability rise inside a VaM load that was already running is that same load, not a new one
            bool vamRise = vamLoading && !_vamWas, stabRise = stab && !_stabWas && !(vamLoading && _vamWas);
            if (inLoad && _vamWas && !vamLoading) _vamFell = true;
            _vamWas = vamLoading; _stabWas = stab;
            if (!inLoad)
            {
                if (!vamRise && !stabRise) return LoadEdge.None;
                _vamFell = false;
                return LoadEdge.Start;
            }
            if (vamRise && _vamFell) { _vamFell = false; return LoadEdge.Restart; }
            return LoadEdge.None;
        }
    }

    /// <summary>The lines SmartLoading adds under VaM's own loading status.</summary>
    public static class LoadText
    {
        public const int MaxNames = 6;

        /// <summary>At most two lines (VaM's loading panel has room for two under its status): time (+ estimate) and our
        /// phase on the first, the missing packages on the second.</summary>
        /// <param name="phase">VamPerf Stability's phase (null = none); shown only when VaM's own status text is not the same.</param>
        public static string During(float elapsed, float? lastSeconds, string phase, string vamStatus, string[] missing, bool showTime = true, int maxNames = MaxNames)
        {
            var sb = new StringBuilder();
            if (showTime)
            {
                sb.Append(Secs(elapsed));
                if (lastSeconds.HasValue)
                {
                    sb.Append("  (last time ").Append(Secs(lastSeconds.Value));
                    float left = lastSeconds.Value - elapsed;
                    if (left >= 1f) sb.Append(", about ").Append(Secs(left)).Append(" left");
                    sb.Append(')');
                }
            }
            if (!string.IsNullOrEmpty(phase) && phase != vamStatus) sb.Append(sb.Length > 0 ? "  -  " : "").Append(phase);
            AppendMissing(sb, missing, maxNames);
            string s = sb.ToString();
            return s.StartsWith("\n", StringComparison.Ordinal) ? s.Substring(1) : s;
        }

        public static string Summary(float seconds, string[] missing)
        {
            var sb = new StringBuilder("Scene ready in " + seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            AppendMissing(sb, missing, MaxNames);
            return sb.ToString();
        }

        private static string Secs(float s) { return Math.Round(s).ToString("0", CultureInfo.InvariantCulture) + " s"; }

        private static void AppendMissing(StringBuilder sb, string[] missing, int maxNames)
        {
            if (missing == null || missing.Length == 0) return;
            sb.Append("\nMissing packages (").Append(missing.Length).Append("): ");
            int n = Math.Min(Math.Max(1, maxNames), missing.Length);
            for (int i = 0; i < n; i++) sb.Append(i > 0 ? ", " : "").Append(missing[i]);
            if (missing.Length > n) sb.Append(" (+").Append(missing.Length - n).Append(" more)");
        }
    }
}
