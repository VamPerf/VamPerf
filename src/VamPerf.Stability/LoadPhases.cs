using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace VamPerf.Stability
{
    /// <summary>
    /// Where a scene load spends its time, step by step: VaM names each step of SuperController.LoadCo in its loading text
    /// (UpdateLoadingStatus: "Loading Atom X", "Restoring atom X", "Waiting for async load from ..."); a postfix on that
    /// method takes the time at every change. A step lasts until the next one starts (or the load ends), so the time of a
    /// step includes everything VaM does before it names the next. Log (the longest steps) + loadphases_*.csv (all).
    /// </summary>
    internal static class LoadPhases
    {
        private static readonly List<KeyValuePair<string, long>> Steps = new List<KeyValuePair<string, long>>();
        private static readonly Stopwatch Clock = new Stopwatch();
        private static string _csv; // the file; appended per load, no handle held
        private static int _load;
        private static bool _open;

        // VaM's image loader (one worker thread, one image at a time, handed over once per frame): how long its queue was busy
        private static System.Reflection.FieldInfo _queued;
        private static int _lastQueued, _images, _peak;
        private static float _texFirst = -1f, _texLast = -1f, _readyAt = -1f, _begun = -1f;
        private static bool _texOpen;
        private static string _texScene = "";

        /// <summary>Every frame: follows the image queue from the start of a load until it has been empty for 2 s after the load.</summary>
        public static void Tick(bool loading, float now)
        {
            if (!_texOpen) return;
            var il = ImageLoaderThreaded.singleton;
            if (il == null) return;
            if (_queued == null) _queued = typeof(ImageLoaderThreaded).GetField("numRealQueuedImages", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            if (_queued == null) { _texOpen = false; return; }
            object qv = _queued.GetValue(il);
            if (!(qv is int)) { _texOpen = false; return; }
            int q = (int)qv;
            if (q > 0) { if (_texFirst < 0f) _texFirst = now; _texLast = now; if (q > _peak) _peak = q; }
            if (q < _lastQueued) _images += _lastQueued - q;
            _lastQueued = q;
            if (!loading && _readyAt < 0f) _readyAt = now;
            if (!loading && q == 0 && now - Math.Max(_readyAt, _texLast) > 2f)
            {
                _texOpen = false;
                if (_images > 0)
                    StabilityPlugin.Log.LogInfo(string.Format(CultureInfo.InvariantCulture, "textures of load {0} ('{1}'): {2} images through VaM's loader, its queue busy from {3:F1} s to {4:F1} s after the load began ({5:F1} s, up to {6} waiting); the scene was ready at {7:F1} s",
                        _load, _texScene, _images, _texFirst - _begun, _texLast - _begun, _texLast - _texFirst, _peak, _readyAt - _begun));
            }
        }

        public static void StopTextures() { _texOpen = false; }

        public static void Begin()
        {
            Steps.Clear();
            Clock.Reset(); Clock.Start();
            _open = true;
            _texOpen = true; _lastQueued = 0; _images = 0; _peak = 0; _texFirst = _texLast = _readyAt = -1f; _begun = UnityEngine.Time.realtimeSinceStartup;
            Steps.Add(new KeyValuePair<string, long>("Start: old scene cleared, VaM's memory pass", 0));
        }

        // postfix of SuperController.UpdateLoadingStatus(string)
        public static void Status(string txt)
        {
            if (!_open || txt == null) return;
            if (Steps.Count > 0 && Steps[Steps.Count - 1].Key == txt) return; // "Waiting for async load from X" is set every frame
            Steps.Add(new KeyValuePair<string, long>(txt, Clock.ElapsedTicks));
        }

        /// <summary>A step of our own after VaM's load (settle, clean-up).</summary>
        public static void Mark(string txt) { Status(txt); }

        public static void End(string scene)
        {
            if (!_open) return;
            _open = false;
            Clock.Stop();
            _load++; _texScene = scene;
            long total = Clock.ElapsedTicks;
            double ms = 1000.0 / Stopwatch.Frequency;
            var rows = new List<KeyValuePair<string, double>>();
            for (int i = 0; i < Steps.Count; i++)
                rows.Add(new KeyValuePair<string, double>(Steps[i].Key, ((i + 1 < Steps.Count ? Steps[i + 1].Value : total) - Steps[i].Value) * ms));
            var csv = new StringBuilder();
            if (_csv == null)
            {
                _csv = Path.Combine(StabilityPlugin.OutDir, "loadphases_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
                csv.AppendLine("load,scene,order,step,ms");
            }
            for (int i = 0; i < rows.Count; i++)
                csv.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3},{4:F1}", _load, scene.Replace(',', ';'), i, rows[i].Key.Replace(',', ';'), rows[i].Value));
            StabilityPlugin.Append(_csv, csv.ToString().TrimEnd('\r', '\n'));
            rows.Sort((a, b) => b.Value.CompareTo(a.Value));
            var sb = new StringBuilder();
            for (int i = 0; i < rows.Count && i < 8; i++)
                sb.Append(i == 0 ? "" : "; ").Append(rows[i].Key).Append(' ').Append((rows[i].Value / 1000.0).ToString("F2", CultureInfo.InvariantCulture)).Append(" s");
            StabilityPlugin.Log.LogInfo("load " + _load + " of '" + scene + "': " + (total * ms / 1000.0).ToString("F1", CultureInfo.InvariantCulture) + " s in " + rows.Count + " steps (ready "
                + UnityEngine.Time.realtimeSinceStartup.ToString("F1", CultureInfo.InvariantCulture) + " s after VaM started); longest: " + sb);
        }
    }
}
