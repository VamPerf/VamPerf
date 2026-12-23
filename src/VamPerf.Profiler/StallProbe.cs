using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Test only: what happens in the frames of a periodic stall (a 35-95 ms GPU wait every 2.00 s in scenes with VaM's default women).
    /// Survey at the window start (reflection probes, every scene camera incl. disabled ones, realtime GI, shadowed lights, mirrors), then per
    /// frame the events that can put sudden GPU work or a GPU->CPU wait into a frame: camera renders (per name), ReflectionProbe.RenderProbe,
    /// ComputeBuffer.GetData, Texture2D.ReadPixels / Apply, GC; callers of the read-backs by name. stallprobe_*.csv per frame + a summary line:
    /// events in stall frames (and the frame before) against the average frame. Patches only managed Unity wrappers; nothing is changed.
    /// </summary>
    internal static class StallProbe
    {
        public static float StartAfter = -1f, Length = 30f, StallMs = 25f;
        private static float _start = -1f, _end;
        private static bool _patched, _surveyed;
        private static int _cams, _probes, _getData, _readPixels, _apply;
        private static readonly StringBuilder _camNames = new StringBuilder(), _callers = new StringBuilder();
        private static readonly Dictionary<string, int> _camsPerWindow = new Dictionary<string, int>();
        private static int _frames;
        private sealed class Row { public float T, Ms; public int Cams, Probes, GetData, ReadPixels, Apply, Gc; public string CamNames, Callers; }
        private static readonly List<Row> Rows = new List<Row>(16384);
        private static int _gc0;

        public static void Install(Harmony h)
        {
            if (StartAfter < 0 || _patched) return;
            _patched = true;
            var count = new HarmonyMethod(typeof(StallProbe).GetMethod(nameof(Count), BindingFlags.Static | BindingFlags.NonPublic));
            int n = 0;
            foreach (var t in new[] { typeof(ReflectionProbe), typeof(ComputeBuffer), typeof(Texture2D) })
                foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                {
                    if (m.IsGenericMethodDefinition || m.GetMethodBody() == null) continue;   // extern: no body to patch
                    if (!(m.Name == "RenderProbe" || m.Name == "GetData" || m.Name == "ReadPixels" || m.Name == "Apply")) continue;
                    try { h.Patch(m, count); n++; } catch (Exception e) { FramePhases.Log("StallProbe: could not watch " + t.Name + "." + m.Name + ": " + e.Message); }
                }
            Camera.onPreCull += c => { if (_start < 0 || Time.realtimeSinceStartup < _start) return; _cams++; if (_camNames.Length < 300) _camNames.Append(c.name).Append('+'); };
            FramePhases.Log("StallProbe: watching " + n + " Unity methods (RenderProbe, GetData, ReadPixels, Apply) + camera renders");
        }

        private static void Count(MethodBase __originalMethod)
        {
            if (_start < 0 || Time.realtimeSinceStartup < _start) return;
            switch (__originalMethod.Name) { case "RenderProbe": _probes++; break; case "GetData": _getData++; break; case "ReadPixels": _readPixels++; break; default: _apply++; break; }
            if (_callers.Length < 300)
            {
                var f = new StackTrace(2, false).GetFrame(0); var cm = f != null ? f.GetMethod() : null;
                _callers.Append(__originalMethod.Name).Append('<').Append(cm != null ? cm.DeclaringType + "." + cm.Name : "?").Append('+');
            }
        }

        public static void OnSceneLoaded()
        {
            if (StartAfter < 0) return;
            _start = Time.realtimeSinceStartup + StartAfter; _end = _start + Length; _surveyed = false;
            Rows.Clear(); _camsPerWindow.Clear(); _frames = 0; Reset();
        }

        private static void Reset() { _cams = _probes = _getData = _readPixels = _apply = 0; _camNames.Length = 0; _callers.Length = 0; _gc0 = GC.CollectionCount(0); }

        /// <summary>Every frame (profiler Update): closes the previous frame's row.</summary>
        public static void OnUpdate()
        {
            if (_start < 0) return;
            float now = Time.realtimeSinceStartup;
            if (now < _start) return;
            if (!_surveyed) { _surveyed = true; Survey(); Reset(); return; }
            Rows.Add(new Row { T = now - _start + StartAfter, Ms = Time.unscaledDeltaTime * 1000f, Cams = _cams, Probes = _probes, GetData = _getData, ReadPixels = _readPixels,
                Apply = _apply, Gc = GC.CollectionCount(0) - _gc0, CamNames = _camNames.ToString(), Callers = _callers.ToString() });
            Reset();
            if (now > _end) { Write(); _start = -1f; }
        }

        private static void Survey()
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new StringBuilder("StallProbe survey: ");
            sb.Append("realtimeReflectionProbes=").Append(QualitySettings.realtimeReflectionProbes).Append(", GI updateThreshold=").Append(DynamicGI.updateThreshold.ToString(inv))
              .Append(", lightmaps=").Append(LightmapSettings.lightmaps != null ? LightmapSettings.lightmaps.Length : 0).Append("; probes:");
            foreach (var p in UnityEngine.Object.FindObjectsOfType<ReflectionProbe>())
                sb.Append(' ').Append(p.name).Append('[').Append(p.mode).Append('/').Append(p.refreshMode).Append('/').Append(p.timeSlicingMode).Append(' ').Append(p.resolution).Append(p.enabled ? "" : " off").Append(']');
            sb.Append("; cameras:");
            foreach (var c in Resources.FindObjectsOfTypeAll<Camera>())
                if (c != null && c.gameObject.scene.IsValid())
                    sb.Append(' ').Append(c.name).Append('[').Append(c.enabled && c.gameObject.activeInHierarchy ? "on" : "off").Append(c.targetTexture != null ? " rt " + c.targetTexture.width + "x" + c.targetTexture.height : "").Append(']');
            int lights = 0, shadowed = 0;
            foreach (var l in UnityEngine.Object.FindObjectsOfType<Light>()) if (l.isActiveAndEnabled) { lights++; if (l.shadows != LightShadows.None) shadowed++; }
            sb.Append("; lights ").Append(lights).Append(" (").Append(shadowed).Append(" shadowed); mirrors ").Append(UnityEngine.Object.FindObjectsOfType<MirrorReflection>().Length);
            FramePhases.Log(sb.ToString());
        }

        private static void Write()
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string file = Path.Combine(ProfilerPlugin.OutDir, "stallprobe_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", inv) + ".csv");
            using (var w = new StreamWriter(file))
            {
                w.WriteLine("t_s,frame_ms,cams,probes,getdata,readpixels,apply,gc,cam_names,callers");
                foreach (var r in Rows) w.WriteLine(string.Format(inv, "{0:F3},{1:F2},{2},{3},{4},{5},{6},{7},{8},{9}", r.T, r.Ms, r.Cams, r.Probes, r.GetData, r.ReadPixels, r.Apply, r.Gc, r.CamNames.Replace(',', ';'), r.Callers.Replace(',', ';')));
            }
            // stall frames (and the frame before each, where the GPU work may have been queued) against all frames
            var all = new double[6]; var st = new double[6]; var pre = new double[6]; int ns = 0;
            var stallCams = new Dictionary<string, int>(); var stallCallers = new Dictionary<string, int>();
            for (int i = 0; i < Rows.Count; i++)
            {
                var r = Rows[i]; Add(all, r);
                if (r.Ms <= StallMs || i == 0) continue;
                ns++; Add(st, r); Add(pre, Rows[i - 1]);
                foreach (var x in (r.CamNames + Rows[i - 1].CamNames).Split('+')) if (x.Length > 0) { int k; stallCams.TryGetValue(x, out k); stallCams[x] = k + 1; }
                foreach (var x in (r.Callers + Rows[i - 1].Callers).Split('+')) if (x.Length > 0) { int k; stallCallers.TryGetValue(x, out k); stallCallers[x] = k + 1; }
            }
            Func<double[], double, string> fmt = (a, n) => n <= 0 ? "-" : string.Format(inv, "cams {0:F2} probes {1:F2} getdata {2:F2} readpixels {3:F2} apply {4:F2} gc {5:F2}", a[0] / n, a[1] / n, a[2] / n, a[3] / n, a[4] / n, a[5] / n);
            var sb = new StringBuilder();
            sb.Append("StallProbe: ").Append(Rows.Count).Append(" frames, ").Append(ns).Append(" over ").Append(StallMs.ToString(inv)).Append(" ms. Per frame, all: ").Append(fmt(all, Rows.Count))
              .Append(" | stall frames: ").Append(fmt(st, ns)).Append(" | frame before: ").Append(fmt(pre, ns)).Append(" | cameras in stall + before frames:");
            foreach (var kv in stallCams) sb.Append(' ').Append(kv.Key).Append(" x").Append(kv.Value);
            sb.Append(" | read-back / upload callers there:");
            foreach (var kv in stallCallers) sb.Append(' ').Append(kv.Key).Append(" x").Append(kv.Value);
            FramePhases.Log(sb.ToString());
        }

        private static void Add(double[] a, Row r) { a[0] += r.Cams; a[1] += r.Probes; a[2] += r.GetData; a[3] += r.ReadPixels; a[4] += r.Apply; a[5] += r.Gc; }
    }
}
