using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using BepInEx.Logging;
using HarmonyLib;

namespace VamPerf.Profiler
{
    /// <summary>
    /// v0.5 step 1 for "parallel texture decoding": how the time of every image that goes through VaM's loader splits
    /// between its worker thread and the main thread. Measured from outside, with a timer around two of VaM's methods
    /// (ImageLoaderThreaded.QueuedImage.Process = worker: read / decode; .Finish = main thread: texture creation and upload):
    /// per image the worker ms, the wait between "worker done" and "main thread takes it" (VaM hands over once per frame), the
    /// main-thread ms, size, format, whether it came ready-made from VaM's disk cache, and whether it is a thumbnail.
    /// Nothing is changed. Log summary per scene load + texturetimes_*.csv (one row per image).
    /// </summary>
    internal static class TextureTimes
    {
        public static bool On;
        private sealed class Row
        {
            public string Path; public bool Thumb, Cached; public int W, H; public string Format;
            public double WorkerMs, WaitMs, MainMs; public long WorkerEnd; public double At;
        }
        private static readonly Dictionary<object, Row> Open = new Dictionary<object, Row>();
        private static readonly List<Row> Done = new List<Row>();
        private static readonly object Gate = new object();
        private static ManualLogSource _log;
        private static int _mainThread, _load;
        private static long _t0 = Stopwatch.GetTimestamp();
        private static FieldInfo _path, _thumb, _pre, _w, _h, _fmt;

        public static void Apply(Harmony harmony, ManualLogSource log)
        {
            _log = log;
            _mainThread = Thread.CurrentThread.ManagedThreadId;
            Type q = AccessTools.TypeByName("ImageLoaderThreaded+QueuedImage");
            if (q == null) { log.LogWarning("[TextureTimes] ImageLoaderThreaded.QueuedImage not found"); On = false; return; }
            const BindingFlags f = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            _path = q.GetField("imgPath", f); _thumb = q.GetField("isThumbnail", f); _pre = q.GetField("preprocessed", f);
            _w = q.GetField("width", f); _h = q.GetField("height", f); _fmt = q.GetField("textureFormat", f);
            const BindingFlags s = BindingFlags.Static | BindingFlags.NonPublic;
            Type me = typeof(TextureTimes);
            try
            {
                harmony.Patch(AccessTools.Method(q, "Process"), new HarmonyMethod(me.GetMethod(nameof(Pre), s)), new HarmonyMethod(me.GetMethod(nameof(ProcessPost), s)));
                harmony.Patch(AccessTools.Method(q, "Finish"), new HarmonyMethod(me.GetMethod(nameof(Pre), s)), new HarmonyMethod(me.GetMethod(nameof(FinishPost), s)));
            }
            catch (Exception e) { log.LogWarning("[TextureTimes] could not patch: " + e.Message); On = false; }
        }

        private static double Ms(long ticks) { return ticks * 1000.0 / Stopwatch.Frequency; }
        private static void Pre(out long __state) { __state = Stopwatch.GetTimestamp(); }

        // worker thread (VaM calls Process again for an image that is already processed: such a call returns at once; it is timed
        // like any other and adds its ~0 ms to that image)
        private static void ProcessPost(object __instance, long __state)
        {
            long now = Stopwatch.GetTimestamp();
            double ms = Ms(now - __state);
            lock (Gate)
            {
                Row r;
                if (!Open.TryGetValue(__instance, out r)) Open[__instance] = r = new Row();
                r.WorkerMs += ms;
                r.WorkerEnd = now;
            }
        }

        // main thread
        private static void FinishPost(object __instance, long __state)
        {
            long now = Stopwatch.GetTimestamp();
            Row r;
            lock (Gate)
            {
                if (!Open.TryGetValue(__instance, out r)) r = new Row();   // taken from VaM's cache without a Process call
                Open.Remove(__instance);
            }
            try
            {
                r.MainMs = Ms(now - __state);
                r.WaitMs = r.WorkerEnd != 0 ? Ms(__state - r.WorkerEnd) : 0;
                r.At = Ms(now - _t0) / 1000.0;
                r.Path = _path != null ? _path.GetValue(__instance) as string : null;
                r.Thumb = _thumb != null && (bool)_thumb.GetValue(__instance);
                r.Cached = _pre != null && (bool)_pre.GetValue(__instance);
                r.W = _w != null ? (int)_w.GetValue(__instance) : 0;
                r.H = _h != null ? (int)_h.GetValue(__instance) : 0;
                r.Format = _fmt != null ? _fmt.GetValue(__instance).ToString() : "";
                lock (Gate) Done.Add(r);
            }
            catch { }
        }

        /// <summary>Summary of what arrived since the last call (called some seconds after a load and at exit).</summary>
        public static void Report(string why)
        {
            if (!On) return;
            List<Row> rows;
            lock (Gate) { if (Done.Count == 0) return; rows = new List<Row>(Done); Done.Clear(); }
            _load++;
            var sb = new StringBuilder("at_s,thumbnail,from_disk_cache,width,height,format,worker_ms,wait_ms,main_ms,path\r\n");
            foreach (Row r in rows)
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0:F2},{1},{2},{3},{4},{5},{6:F1},{7:F1},{8:F1},{9}", r.At, r.Thumb ? 1 : 0, r.Cached ? 1 : 0, r.W, r.H, r.Format, r.WorkerMs, r.WaitMs, r.MainMs, (r.Path ?? "").Replace(',', ';')));
            try { File.WriteAllText(Path.Combine(ProfilerPlugin.OutDir, "texturetimes_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + _load + ".csv"), sb.ToString()); }
            catch (Exception e) { _log.LogWarning("[TextureTimes] csv: " + e.Message); }
            foreach (bool thumbs in new[] { false, true })
                foreach (bool cached in new[] { true, false })
                {
                    int n = 0; double worker = 0, wait = 0, main = 0, mainMax = 0; long pixels = 0;
                    foreach (Row r in rows)
                    {
                        if (r.Thumb != thumbs || r.Cached != cached) continue;
                        n++; worker += r.WorkerMs; wait += r.WaitMs; main += r.MainMs; pixels += (long)r.W * r.H;
                        if (r.MainMs > mainMax) mainMax = r.MainMs;
                    }
                    if (n == 0) continue;
                    _log.LogInfo(string.Format(CultureInfo.InvariantCulture,
                        "[TextureTimes] {0} ({1}): {2} {3} {4}, {5:F0} megapixels: worker thread {6:F0} ms ({7:F1} each), waiting for the main thread {8:F0} ms ({9:F1} each), main thread {10:F0} ms ({11:F1} each, longest {12:F0})",
                        why, _load, n, thumbs ? "thumbnails" : "textures", cached ? "from VaM's disk cache" : "decoded", pixels / 1e6, worker, worker / n, wait, wait / n, main, main / n, mainMax));
                }
        }
    }
}
