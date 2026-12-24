using System;
using System.Collections.Generic;
using System.Globalization;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace VamPerf.SmartReflections
{
    /// <summary>
    /// SmartReflections (v0.2 tasks 6 + 7, off by default). Runtime only; VaM's saved mirror and scene settings are never
    /// changed and everything goes back when a part is switched off or the plugin is removed.
    /// - Mirrors (VaM's MirrorReflection renders a reflection camera for every camera that sees the mirror, in
    ///   OnWillRenderObject; Unity calls that only while the mirror is visible, so unseen mirrors already cost nothing):
    ///   MaxMirrorTextureSize caps the reflection texture (VaM's own value stays in its setting and comes back);
    ///   HalfRateWhenStill re-renders a mirror only every second frame while the viewing camera has not moved (the last
    ///   reflection stays on the mirror; things moving IN the mirror then update at half rate).
    /// - Reflection probes: realtime probes that refresh every frame are switched to "by script" and rendered every
    ///   ProbeEveryNFrames frames (their own time-slicing mode kept).
    /// </summary>
    [BepInPlugin(Guid, "VamPerf SmartReflections", "1.0.0")]
    public class SmartReflectionsPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.smartreflections";
        internal static int MirrorCap; // 0 = off
        internal static bool HalfRate;
        private static int _probeEvery; // 0 = off
        private static readonly Dictionary<MirrorReflection, int> _sizeBefore = new Dictionary<MirrorReflection, int>();
        // per mirror (VaM renders every camera's reflection into the mirror's one texture): the last render's frame, camera,
        // that camera's pose, and whether more than one camera rendered it in that frame (then never skipped)
        private static readonly Dictionary<MirrorReflection, Last> _last = new Dictionary<MirrorReflection, Last>();
        private struct Last { public int Frame, Cam; public bool Multi; public Vector3 Pos; public Quaternion Rot; }
        private static AccessTools.FieldRef<MirrorReflection, int> TextureSize; // looked up in Awake (missing field on a patched build -> cap off)
        private static int _skipped, _rendered;
        private readonly Dictionary<ReflectionProbe, ReflectionProbeRefreshMode> _probes = new Dictionary<ReflectionProbe, ReflectionProbeRefreshMode>();
        private Harmony _harmony;
        private float _nextFind, _nextLog, _loadedAt;
        private bool _wasLoading = true, _on = true;
        private readonly List<KeyValuePair<float, bool>> _steps = new List<KeyValuePair<float, bool>>();
        private int _stepNext;
        private ConfigEntry<int> _capCfg, _probeCfg;
        private ConfigEntry<bool> _halfCfg;
        private GameObject _testProbe;
        private bool _wantTestProbe;
        private ReflectionProbeTimeSlicingMode _testSlicing = ReflectionProbeTimeSlicingMode.NoTimeSlicing;
        private readonly Dictionary<ReflectionProbe, int> _probeRender = new Dictionary<ReflectionProbe, int>();   // the refresh each probe is working on
        private int _probeStarts, _probeWaits;

        private void Awake()
        {
            if (!Config.Bind("General", "Enabled", false, "Turn SmartReflections on/off (off by default).").Value)
            {
                Logger.LogInfo("SmartReflections disabled in config.");
                return;
            }
            _capCfg = Config.Bind("Mirrors", "MaxMirrorTextureSize", 0, new ConfigDescription("Cap for each mirror's reflection texture (512, 1024, 2048); 0 = off (VaM's setting as is, default 1024). The mirror's own setting is not changed.", new AcceptableValueList<int>(0, 512, 1024, 2048)));
            _halfCfg = Config.Bind("Mirrors", "HalfRateWhenStill", false, "Re-render a mirror only every second frame while the camera looking at it has not moved (things moving in the mirror then update at half rate).");
            _probeCfg = Config.Bind("ReflectionProbes", "ProbeEveryNFrames", 0, new ConfigDescription("Realtime reflection probes that refresh every frame, all faces at once (no time slicing), are rendered only every N frames; 0 = off. Time-sliced probes are left to Unity.", new AcceptableValueRange<int>(0, 30)));
            foreach (var s in Config.Bind("Test", "Steps", "", "Test only: all parts on/off at seconds after a load, e.g. 20:on;40:off (starts off when set).").Value.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int c = s.IndexOf(':');
                if (c > 0 && float.TryParse(s.Substring(0, c).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float t)) _steps.Add(new KeyValuePair<float, bool>(t, s.Substring(c + 1).Trim().ToLowerInvariant() != "off"));
            }
            _wantTestProbe = Config.Bind("Test", "AddRealtimeProbe", false, "Test only: add one realtime every-frame reflection probe near the Persons after each load (scenes rarely have one).").Value;
            try { _testSlicing = (ReflectionProbeTimeSlicingMode)Enum.Parse(typeof(ReflectionProbeTimeSlicingMode), Config.Bind("Test", "ProbeTimeSlicing", "NoTimeSlicing", "Test only: time slicing of the test probe: NoTimeSlicing, AllFacesAtOnce (9 frames per refresh) or IndividualFaces (14 frames).").Value.Trim(), true); }
            catch (Exception) { _testSlicing = ReflectionProbeTimeSlicingMode.NoTimeSlicing; }
            if (_steps.Count > 0) _on = false;
            // compatibility rule: a non-vanilla Assembly-CSharp may lack the field / method: skip that part and log, never fail
            try { TextureSize = AccessTools.FieldRefAccess<MirrorReflection, int>("_textureSize"); }
            catch (Exception e) { TextureSize = null; Logger.LogWarning("SmartReflections: MirrorReflection._textureSize not found (" + e.Message + "): mirror cap off"); }
            Config.SettingChanged += (o, e) => Sync();
            Sync();
            _harmony = new Harmony(Guid);
            var m = AccessTools.Method(typeof(MirrorReflection), "OnWillRenderObject");
            if (m == null || m.GetParameters().Length != 0) Logger.LogWarning("SmartReflections: MirrorReflection.OnWillRenderObject() not found: mirror parts off");
            else
            {
                try { _harmony.Patch(m, prefix: new HarmonyMethod(typeof(SmartReflectionsPlugin), nameof(MirrorPrefix))); }
                catch (Exception e) { Logger.LogWarning("SmartReflections: cannot patch MirrorReflection.OnWillRenderObject (" + e.Message + "): mirror parts off"); }
            }
            Logger.LogInfo("SmartReflections on: mirror cap " + _capCfg.Value + ", half rate when still " + _halfCfg.Value + ", probes every " + _probeCfg.Value + " frames" + (_steps.Count > 0 ? " (test steps)" : ""));
        }

        private void Sync()
        {
            MirrorCap = _on ? _capCfg.Value : 0;
            HalfRate = _on && _halfCfg.Value;
            _probeEvery = _on ? _probeCfg.Value : 0;
            if (MirrorCap == 0) RestoreMirrors();
            if (_probeEvery == 0) RestoreProbes();
        }

        // false = skip this render (the mirror keeps its last reflection)
        private static bool MirrorPrefix(MirrorReflection __instance)
        {
            if (MirrorCap > 0 && TextureSize != null)
            {
                ref int size = ref TextureSize(__instance);
                if (size > MirrorCap) { if (!_sizeBefore.ContainsKey(__instance)) _sizeBefore[__instance] = size; size = MirrorCap; }
            }
            if (!HalfRate) return true;
            var cam = Camera.current;
            if (cam == null) return true;
            var t = cam.transform;
            int f = Time.frameCount, id = cam.GetInstanceID();
            if (_last.TryGetValue(__instance, out var l))
            {
                if (l.Frame == f) { if (l.Cam != id) { l.Multi = true; _last[__instance] = l; } _rendered++; return true; } // a 2nd camera this frame
                // skip only if this same single camera rendered it last frame and has not moved (the texture holds its view);
                // after a skip the gap is 2 frames, so the next frame renders again
                if (f - l.Frame == 1 && !l.Multi && l.Cam == id && (t.position - l.Pos).sqrMagnitude < 1e-6f && Quaternion.Angle(t.rotation, l.Rot) < 0.05f)
                { _skipped++; return false; }
            }
            _last[__instance] = new Last { Frame = f, Cam = id, Pos = t.position, Rot = t.rotation };
            _rendered++;
            return true;
        }

        private void Update()
        {
            if (_harmony == null) return;
            var sc = SuperController.singleton;
            if (sc == null || sc.isLoading) { _wasLoading = true; return; }
            float now = Time.realtimeSinceStartup;
            if (_wasLoading)
            {
                // give back what survives the load (Load Merge keeps atoms) instead of only forgetting it
                _wasLoading = false; _loadedAt = now; _stepNext = 0; RestoreProbes(); RestoreMirrors();
                if (_steps.Count > 0) { _on = false; Sync(); }
                if (_wantTestProbe) AddTestProbe();
            }
            while (_stepNext < _steps.Count && now - _loadedAt >= _steps[_stepNext].Key)
            {
                _on = _steps[_stepNext++].Value; Sync();
                Logger.LogInfo("smart reflections test step " + DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + ": " + (_on ? "on" : "off"));
            }
            if (_probeEvery > 0)
            {
                if (now >= _nextFind) { FindProbes(); _nextFind = now + 2f; }
                int f = Time.frameCount;
                int i = 0;
                foreach (var p in _probes.Keys)
                {
                    if (p != null && p.isActiveAndEnabled && (f + i) % _probeEvery == 0)
                    {
                        // a time-sliced probe needs 9 or 14 frames for one refresh: never start the next one before it is done
                        // (what Unity does with a second RenderProbe() during a sliced refresh is not documented; waiting is safe)
                        if (_probeRender.TryGetValue(p, out int id) && !p.IsFinishedRendering(id)) _probeWaits++;
                        else { _probeRender[p] = p.RenderProbe(); _probeStarts++; }
                    }
                    i++;
                }
            }
            if (now >= _nextLog && (_skipped + _rendered + _probeStarts) > 0)
            {
                Logger.LogInfo("smart reflections: mirror renders " + _rendered + ", skipped " + _skipped + " (last 10 s); mirrors capped " + _sizeBefore.Count + ", probes throttled " + _probes.Count + (_probes.Count > 0 ? " (refreshes started " + _probeStarts + ", put off while one was running " + _probeWaits + ")" : ""));
                _skipped = 0; _rendered = 0; _probeStarts = 0; _probeWaits = 0; _nextLog = now + 10f;
            }
        }

        private void FindProbes()
        {
            foreach (var p in FindObjectsOfType<ReflectionProbe>())
                // only probes that render all six faces in one frame: a time-sliced probe already spreads its work, and throttling it
                // gained nothing (work 5.55 -> 5.53 ms), so Unity keeps refreshing those itself
                if (p != null && !_probes.ContainsKey(p) && p.mode == ReflectionProbeMode.Realtime && p.refreshMode == ReflectionProbeRefreshMode.EveryFrame
                    && p.timeSlicingMode == ReflectionProbeTimeSlicingMode.NoTimeSlicing)
                { _probes[p] = p.refreshMode; p.refreshMode = ReflectionProbeRefreshMode.ViaScripting; }
        }

        private void AddTestProbe()
        {
            if (_testProbe != null) Destroy(_testProbe);
            _testProbe = new GameObject("VamPerfTestProbe");
            _testProbe.transform.position = new Vector3(0f, 1.2f, 0f);
            var p = _testProbe.AddComponent<ReflectionProbe>();
            p.mode = ReflectionProbeMode.Realtime; p.refreshMode = ReflectionProbeRefreshMode.EveryFrame;
            p.timeSlicingMode = _testSlicing; p.resolution = 256; p.size = new Vector3(10f, 5f, 10f);
            Logger.LogInfo("smart reflections test: added a realtime every-frame reflection probe at (0, 1.2, 0), time slicing " + _testSlicing);
        }

        private void RestoreMirrors()
        {
            // the mirror's own setting wins (the user may have changed Texture Size while it was capped)
            foreach (var kv in _sizeBefore)
            {
                if (kv.Key == null || TextureSize == null) continue;
                int size = kv.Value;
                var j = kv.Key.GetStringChooserJSONParam("textureSize");
                if (j != null && int.TryParse(j.val, out int s) && s > 0) size = s;
                TextureSize(kv.Key) = size;
            }
            _sizeBefore.Clear(); _last.Clear();
        }

        private void RestoreProbes()
        {
            foreach (var kv in _probes) if (kv.Key != null) kv.Key.refreshMode = kv.Value;
            _probes.Clear(); _probeRender.Clear();
        }

        private void OnDestroy()
        {
            if (_harmony == null) return;
            MirrorCap = 0; HalfRate = false; _probeEvery = 0;
            RestoreMirrors(); RestoreProbes();
            _harmony.UnpatchSelf();
            if (_testProbe != null) Destroy(_testProbe);
        }
    }
}
