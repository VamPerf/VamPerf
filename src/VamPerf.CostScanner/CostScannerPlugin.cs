using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace VamPerf.CostScanner
{
    /// <summary>
    /// Cost Scanner (v0.2 task 8, off by default; a measuring tool): switches each atom of the loaded scene off and on again
    /// (VaM's own Atom.SetOn, restored afterwards), and in each state times identical renders of the current camera view
    /// (copied camera at the same pose, 1920x1080, VaM's MSAA, each render forced to finish on the GPU by a 1-pixel readback).
    /// "GPU ms" of the atom = render ms on - off: culling and submitting on the CPU plus the wait for the GPU, not GPU time alone.
    /// Order per atom off - on - on - off, so a scene that slowly gets faster or slower falls out.
    /// Each state's start is logged with seconds since the load, so CPU cost can be read from the profiler's per-frame phases. Writes a ranked list to the log and
    /// BepInEx\VamPerf\costscan_*.csv. Switching an atom off and on can disturb physics (a Person may settle again): scan
    /// a scene you can reload.
    /// </summary>
    [BepInPlugin(Guid, "VamPerf CostScanner", "1.0.0")]
    public class CostScannerPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.costscanner";
        private ConfigEntry<KeyboardShortcut> _key;
        private float _after, _state, _loadedAt;
        private string[] _skip;
        private int _max;
        private bool _wasLoading = true, _scanned, _running;
        private readonly List<Atom> _offNow = new List<Atom>();

        private void Awake()
        {
            if (!Config.Bind("General", "Enabled", false, "Turn the Cost Scanner on/off (a measuring tool; it switches atoms off and on while it scans).").Value)
            {
                Logger.LogInfo("CostScanner disabled in config.");
                return;
            }
            _key = Config.Bind("General", "ScanKey", new KeyboardShortcut(KeyCode.F12, KeyCode.LeftControl), "Press to scan the loaded scene now.");
            _after = Config.Bind("General", "ScanAfterSeconds", -1f, "Scan automatically this many seconds after each scene load; negative = only by the key.").Value;
            _state = Config.Bind("General", "StateSeconds", 2.5f, new ConfigDescription("Seconds of each of the four states per atom, off - on - on - off (the first second after a switch is not timed).", new AcceptableValueRange<float>(1.5f, 20f))).Value;
            _max = Config.Bind("General", "MaxAtoms", 40, "Scan at most this many atoms (in scene order).").Value;
            _skip = Config.Bind("General", "SkipTypes", "CoreControl,PlayerNavigationPanel,VRController,UIButton,UIToggle,UISlider,UIText,UIPopup,WindowCamera,SubScene,Empty",
                "Atom types never switched (VaM's core, UI and camera atoms; Empty atoms cost nothing).").Value.Split(',');
            Logger.LogInfo("CostScanner on" + (_after >= 0f ? ", scan " + _after + " s after each load" : "") + "; key " + _key.Value);
        }

        private void Update()
        {
            if (_key == null) return;
            var sc = SuperController.singleton;
            if (sc == null || sc.isLoading) { _wasLoading = true; return; }
            float now = Time.realtimeSinceStartup;
            if (_wasLoading) { _wasLoading = false; _loadedAt = now; _scanned = false; }
            if (_running)
            {
                // the GPU numbers time the current view: keep VaM's desktop camera still while scanning (mouse wheel input
                // moved it in test runs); runtime only, both values restored when the scan ends
                if (!sc.disableNavigation) sc.disableNavigation = true;
                var gso = MeshVR.GlobalSceneOptions.singleton;
                if (gso != null && !gso.disableNavigation) gso.disableNavigation = true;
                return;
            }
            if ((_after >= 0f && !_scanned && now - _loadedAt >= _after) || _key.Value.IsDown()) { _scanned = true; StartCoroutine(Scan()); }
        }

        private IEnumerator Scan()
        {
            _running = true;
            var sc = SuperController.singleton;
            var gs = MeshVR.GlobalSceneOptions.singleton;
            bool navBefore = sc.disableNavigation, gsoBefore = gs != null && gs.disableNavigation;
            var atoms = new List<Atom>();
            foreach (var a in sc.GetAtoms())
                if (a != null && a.on && Array.IndexOf(_skip, a.type) < 0 && atoms.Count < _max) atoms.Add(a);
            Logger.LogInfo("cost scan: " + atoms.Count + " atoms, " + _state + " s off, 2 x " + _state + " s on, " + _state + " s off each");
            var types = new StringBuilder("atom types VaM can add:");
            if (sc.atomPrefabs != null) foreach (var p in sc.atomPrefabs) if (p != null) types.Append(' ').Append(p.type);
            if (sc.atomAssets != null) foreach (var p in sc.atomAssets) if (p != null) types.Append(' ').Append(p.assetName).Append('(').Append(p.category).Append(')');
            Logger.LogInfo(types.ToString());
            var rows = new List<KeyValuePair<double, string>>();
            try
            {
                foreach (var a in atoms)
                {
                    if (sc == null || sc.isLoading) { Logger.LogWarning("cost scan stopped: a scene is loading"); break; }
                    if (a == null) continue;
                    double gOff = 0, gOn = 0;
                    for (int s = 0; s < 4 && a != null && !sc.isLoading; s++)
                    {
                        bool on = s == 1 || s == 2;
                        Mark(a, on ? "on" : "off");
                        a.SetOn(on); if (on) _offNow.Remove(a); else _offNow.Add(a);
                        yield return Wait(1f);
                        yield return new WaitForEndOfFrame(); // after VaM queued this frame's skin draws (DrawMesh)
                        if (on) gOn += GpuMs() / 2; else gOff += GpuMs() / 2;
                        yield return Wait(_state - 1f);
                    }
                    if (sc.isLoading || a == null) break; // the finally switches back what is still there
                    Mark(a, "end");
                    a.SetOn(true); _offNow.Remove(a);
                    yield return Wait(1f); // the atom is back before the next one is measured
                    rows.Add(new KeyValuePair<double, string>(gOn - gOff, a.uid + "," + a.type + "," + (gOn - gOff).ToString("F3", CultureInfo.InvariantCulture) + "," + gOn.ToString("F3", CultureInfo.InvariantCulture) + "," + gOff.ToString("F3", CultureInfo.InvariantCulture)));
                }
            }
            finally
            {
                RestoreAll(); _running = false;
                sc.disableNavigation = navBefore;
                if (gs != null) gs.disableNavigation = gsoBefore;
            }
            rows.Sort((x, y) => y.Key.CompareTo(x.Key));
            var sb = new StringBuilder("uid,type,gpu_ms,render_on_ms,render_off_ms\n");
            var log = new StringBuilder("cost scan, GPU ms per atom (render of the current view on - off, CPU + GPU, 1920x1080):");
            foreach (var r in rows) { sb.Append(r.Value).Append('\n'); var p = r.Value.Split(','); log.Append(' ').Append(p[0]).Append('=').Append(p[2]); }
            string file = Path.Combine(Path.Combine(Paths.BepInExRootPath, "VamPerf"), "costscan_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".csv");
            try { Directory.CreateDirectory(Path.GetDirectoryName(file)); File.WriteAllText(file, sb.ToString()); } catch (Exception e) { Logger.LogWarning("cost scan: cannot write " + file + ": " + e.Message); }
            Logger.LogInfo(log.ToString());
        }

        private void Mark(Atom a, string state)
        {
            Logger.LogInfo(string.Format(CultureInfo.InvariantCulture, "cost scan state {0:HH:mm:ss.fff} t_s={1:F2}: {2} ({3}) {4}",
                DateTime.Now, Time.realtimeSinceStartup - _loadedAt, a.uid, a.type, state));
        }

        private static IEnumerator Wait(float s) { float until = Time.realtimeSinceStartup + s; while (Time.realtimeSinceStartup < until) yield return null; }

        // median ms of 16 renders of the current view (after 2 warm-ups), each waited for on the GPU
        private double GpuMs()
        {
            var sc = SuperController.singleton;
            Camera src = sc != null && sc.MonitorCenterCamera != null && sc.MonitorCenterCamera.isActiveAndEnabled ? sc.MonitorCenterCamera : Camera.main;
            if (src == null) return double.NaN;
            var go = new GameObject("VamPerfCostCam"); RenderTexture rt = null; Texture2D px = null;
            try
            {
                var cam = go.AddComponent<Camera>();
                cam.CopyFrom(src); cam.stereoTargetEye = StereoTargetEyeMask.None; cam.enabled = false;
                rt = new RenderTexture(1920, 1080, 24) { antiAliasing = Mathf.Max(1, QualitySettings.antiAliasing) };
                cam.targetTexture = rt;
                px = new Texture2D(1, 1, TextureFormat.RGB24, false);
                var ms = new List<double>();
                var sw = new System.Diagnostics.Stopwatch();
                for (int i = 0; i < 18; i++)
                {
                    sw.Reset(); sw.Start();
                    cam.Render();
                    RenderTexture.active = rt; px.ReadPixels(new Rect(0, 0, 1, 1), 0, 0); RenderTexture.active = null;
                    sw.Stop();
                    if (i >= 2) ms.Add(sw.Elapsed.TotalMilliseconds);
                }
                ms.Sort();
                return (ms[7] + ms[8]) / 2;
            }
            finally
            {
                RenderTexture.active = null;
                if (px != null) Destroy(px);
                if (rt != null) { rt.Release(); Destroy(rt); }
                Destroy(go);
            }
        }

        private void RestoreAll()
        {
            foreach (var a in _offNow) if (a != null && !a.on) a.SetOn(true);
            if (_offNow.Count > 0) Logger.LogInfo("cost scan: switched " + _offNow.Count + " atom(s) back on");
            _offNow.Clear();
        }

        private void OnDestroy() { RestoreAll(); }
    }
}
