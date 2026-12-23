using System;
using System.Diagnostics;
using System.Threading;
using BepInEx.Logging;
using UnityEngine;
using Valve.VR;

namespace VamPerf.SmartLoading
{
    /// <summary>
    /// VR loading screen ("the same artwork as a large floating screen in a calm dark space via the
    /// compositor ... so the motion stays smooth while VaM is frozen"). While VaM is frozen in a scene load the SteamVR
    /// compositor shows a calm dark room (our skybox override) and a large 16:9 screen with the scene's artwork (an overlay,
    /// world-locked ahead of the viewer) and a thin progress line under it (a second overlay). A background thread moves
    /// the screen's texture window (slow Ken Burns zoom / pan) and slides the line's window (eased progress: ProgressEase)
    /// about 30 times a second: no VaM main thread needed. The same steps as Valve's own SteamVR_LoadLevel (VaM ships it):
    /// FadeGrid(in) + SetSkyboxOverride + overlays; at the end FadeGrid(out) + ClearSkyboxOverride + hide. While a plugin
    /// permission list waits (PluginTrust) the app is faded back in, so VaM's panel can be seen and clicked.
    /// OpenVR only; every call guarded; Stop() is safe to call any time. NOT yet tested in a headset.
    /// </summary>
    internal sealed class VrLoadingEnvironment : IDisposable
    {
        private const string Key = "dev.vamperf.smartloading", Key2 = "dev.vamperf.smartloading.next", LineKey = "dev.vamperf.smartloading.line";
        private const double ShotSeconds = 9, Crossfade = 1.6; // as the desktop overlay
        private readonly ManualLogSource _log;
        private Texture2D[] _sky;
        private Texture2D _lineTex;
        private ulong _screen, _next, _line;
        private Texture[] _cards = new Texture[0];
        private Texture_t[] _ptrs = new Texture_t[0]; // native pointers of the cards, taken on the MAIN thread at Start (before:
                                                      // the animation thread used to call GetNativeTexturePtr itself)
        private volatile bool _active, _ready;
        private bool _appShown, _failed;
        private volatile float _real, _last = -1f;
        private Thread _thread;
        private sealed class StopFlag { public volatile bool Stop; }
        private StopFlag _stop; // one per animation thread: an old thread that outlived its Join never runs again
        private int _cardResends;
        private readonly Stopwatch _clock = new Stopwatch();

        public VrLoadingEnvironment(ManualLogSource log) { _log = log; }

        public bool Active { get { return _active; } }

        public static bool Available
        {
            get
            {
                try { return UnityEngine.XR.XRSettings.enabled && UnityEngine.XR.XRSettings.loadedDeviceName == "OpenVR" && OpenVR.Compositor != null && OpenVR.Overlay != null; }
                catch (Exception) { return false; }
            }
        }

        /// <summary>Fade the app out to our room and show the artwork screen (card = the artwork with title) ahead of the viewer.</summary>
        public void Start(Texture[] cards, float distanceM, float widthM, float lastSeconds)
        {
            if (_active || _failed || !Available) return;
            try
            {
                var comp = OpenVR.Compositor; var ovl = OpenVR.Overlay;
                if (_sky == null) _sky = MakeSky();
                if (_lineTex == null) _lineTex = MakeLine();
                var tex = new Texture_t[6];
                for (int i = 0; i < 6; i++) tex[i] = Tex(_sky[i]);
                var err = comp.SetSkyboxOverride(tex);
                if (err != EVRCompositorError.None) _log.LogWarning("SmartLoading VR: skybox override refused (" + err + "): the grid shows instead");
                comp.FadeGrid(0.6f, true);
                _cards = cards ?? new Texture[0];
                var ptrs = new Texture_t[_cards.Length];
                for (int i = 0; i < ptrs.Length; i++) ptrs[i] = Tex(_cards[i]);
                _ptrs = ptrs;
                _screen = Overlay(Key, "VamPerf loading", _screen);
                _next = _cards.Length > 1 ? Overlay(Key2, "VamPerf loading (next shot)", _next) : _next;
                _line = Overlay(LineKey, "VamPerf loading progress", _line);
                var origin = comp.GetTrackingSpace();
                Vector3 pos; Quaternion rot; Ahead(origin, distanceM, out pos, out rot);
                float heightM = widthM * 9f / 16f;
                if (_screen != 0)
                {
                    ovl.SetOverlayWidthInMeters(_screen, widthM);
                    Place(_screen, origin, pos, rot);
                    if (_ptrs.Length > 0) { var t = _ptrs[0]; ovl.SetOverlayTexture(_screen, ref t); }
                    SetBounds(_screen, 0f, 1f, 0f, 1f);
                    ovl.SetOverlaySortOrder(_screen, 0);
                    ovl.ShowOverlay(_screen);
                }
                if (_next != 0 && _cards.Length > 1)
                {
                    // the next shot fades in on top of the screen, then becomes the screen (v0.5: crossfade between shots)
                    ovl.SetOverlayWidthInMeters(_next, widthM);
                    Place(_next, origin, pos, rot);
                    var t = _ptrs[1]; ovl.SetOverlayTexture(_next, ref t);
                    ovl.SetOverlayAlpha(_next, 0f); ovl.SetOverlaySortOrder(_next, 1);
                    ovl.ShowOverlay(_next);
                }
                if (_line != 0)
                {
                    ovl.SetOverlayWidthInMeters(_line, widthM);
                    Place(_line, origin, pos + rot * (Vector3.down * (heightM / 2f + 0.012f)), rot);
                    var t = Tex(_lineTex); ovl.SetOverlayTexture(_line, ref t);
                    SetBounds(_line, 0.5f, 1f, 0f, 1f); // empty: the transparent half
                    ovl.ShowOverlay(_line);
                }
                _real = 0f; _ready = false; _last = lastSeconds; _appShown = false; _shownShot = 0; _cardResends = 10;
                _active = true; _clock.Reset(); _clock.Start();
                var stop = new StopFlag(); _stop = stop;
                _thread = new Thread(() => Animate(stop)) { IsBackground = true, Name = "VamPerf VR loading" };
                _thread.Start();
                _log.LogInfo("SmartLoading VR: loading screen on (skybox " + err + ", screen " + (_screen != 0) + ", line " + (_line != 0) + ", " + widthM.ToString("0.0") + " m at " + distanceM.ToString("0.0") + " m)");
            }
            catch (Exception ex) { Fail(ex); }
        }

        /// <summary>VaM's real progress (main thread); the thread eases toward it and creeps on during freezes.</summary>
        public void SetProgress(float real, bool ready)
        {
            _real = real; _ready = ready;
            // the card was rendered just before Start: hand its texture over again for the first frames (a texture handed
            // over in the frame it was rendered can show stale or blank)
            var ptrs = _ptrs; int n = ptrs.Length;
            if (_cardResends > 0 && _active && _screen != 0 && n > 0)
            {
                _cardResends--;
                int k = Math.Max(0, _shownShot); // the shot the thread shows now (it swaps them)
                try
                {
                    var t = ptrs[k % n]; OpenVR.Overlay.SetOverlayTexture(_screen, ref t);
                    if (_next != 0 && n > 1) { var u = ptrs[(k + 1) % n]; OpenVR.Overlay.SetOverlayTexture(_next, ref u); }
                }
                catch (Exception) { _cardResends = 0; }
            }
        }

        // ~30 Hz, off the main thread: Ken Burns on the screen's texture window, the progress line's window
        private void Animate(StopFlag stop)
        {
            var ease = new ProgressEase();
            double prev = 0;
            while (!stop.Stop)
            {
                try
                {
                    double t = _clock.Elapsed.TotalSeconds, dt = Math.Min(0.1, t - prev); prev = t;
                    float p = ease.Step((float)dt, _real, (float)t, _last, _ready);
                    // shots: each for ShotSeconds, the next one fading in over the last Crossfade seconds; each its own Ken Burns
                    var ptrs = _ptrs; int n = ptrs.Length; // native pointers only: no Unity call on this thread
                    if (n > 1 && _next != 0)
                    {
                        int k = (int)(t / ShotSeconds); double f = t - k * ShotSeconds;
                        if (k != _shownShot)
                        {
                            _shownShot = k; // the shot that faded in is now the screen; the one after it waits on top, invisible
                            var a = ptrs[k % n]; OpenVR.Overlay.SetOverlayTexture(_screen, ref a); // 1: the screen takes the shot the next overlay shows now
                            OpenVR.Overlay.SetOverlayAlpha(_next, 0f);                             // 2: then the next overlay goes invisible
                            var b = ptrs[(k + 1) % n]; OpenVR.Overlay.SetOverlayTexture(_next, ref b); // 3: and only then gets the following shot
                        }
                        Burns(_screen, f + ShotSeconds, k);
                        double cross = f > ShotSeconds - Crossfade ? (f - (ShotSeconds - Crossfade)) / Crossfade : 0;
                        OpenVR.Overlay.SetOverlayAlpha(_next, (float)(cross * cross * (3 - 2 * cross)));
                        Burns(_next, f, k + 1);
                    }
                    else if (_screen != 0) Burns(_screen, t, 0);
                    // progress line: a window over the half-white texture slides from the transparent half into the white one
                    if (_line != 0) { float u = 0.5f - 0.5f * p; SetBounds(_line, u, u + 0.5f, 0f, 1f); }
                }
                catch (Exception) { /* the overlay went away (SteamVR quit): stop moving */ return; }
                Thread.Sleep(33);
            }
        }

        private volatile int _shownShot = -1;

        // Ken Burns of one shot u seconds into its own motion: the visible part shrinks from 100 % to 88 % over two shot
        // lengths and drifts, a different way for each shot (as the desktop overlay)
        private static void Burns(ulong h, double u, int shot)
        {
            double k = Math.Min(1.0, u / (ShotSeconds * 2)), z = 1.0 - 0.12 * (k * k * (3 - 2 * k));
            int dir = ((shot % 4) + 4) % 4;
            double cx = 0.5 + (dir == 0 || dir == 3 ? -1 : 1) * 0.04 * k, cy = 0.5 + (dir < 2 ? -0.025 : 0.025) * k;
            float u0 = (float)Math.Max(0, Math.Min(1 - z, cx - z / 2)), v0 = (float)Math.Max(0, Math.Min(1 - z, cy - z / 2));
            SetBounds(h, u0, u0 + (float)z, v0, v0 + (float)z);
        }

        /// <summary>Show the app (true: e.g. a permission list waits for a click) or our room (false).</summary>
        public void ShowApp(bool show)
        {
            if (!_active || show == _appShown) return;
            try
            {
                OpenVR.Compositor.FadeGrid(0.3f, !show);
                // overlays are drawn over the app: the screen and line step aside while the user answers in VaM's panel
                foreach (var h in new[] { _screen, _ptrs.Length > 1 ? _next : 0UL, _line }) if (h != 0) { if (show) OpenVR.Overlay.HideOverlay(h); else OpenVR.Overlay.ShowOverlay(h); } // one card: no "next"
                _appShown = show; _log.LogInfo("SmartLoading VR: app " + (show ? "shown (waiting for input), screen hidden" : "faded out again"));
            }
            catch (Exception ex) { Fail(ex); }
        }

        /// <summary>Fade back into the scene and take everything down (safe to call any time).</summary>
        public void Stop(float fadeSeconds)
        {
            if (!_active) return;
            _active = false; if (_stop != null) _stop.Stop = true;
            try { if (_thread != null && !_thread.Join(200)) _log.LogWarning("SmartLoading VR: animation thread still running"); } catch (Exception) { }
            _thread = null;
            try
            {
                OpenVR.Compositor.FadeGrid(Mathf.Max(0f, fadeSeconds), false);
                OpenVR.Compositor.ClearSkyboxOverride();
                if (_screen != 0) OpenVR.Overlay.HideOverlay(_screen);
                if (_next != 0) OpenVR.Overlay.HideOverlay(_next);
                if (_line != 0) OpenVR.Overlay.HideOverlay(_line);
                _log.LogInfo("SmartLoading VR: loading screen off (fade in " + fadeSeconds.ToString("0.0") + " s)");
            }
            catch (Exception ex) { _log.LogWarning("SmartLoading VR: stop failed: " + ex.Message); }
        }

        private ulong Overlay(string key, string name, ulong have)
        {
            if (have != 0) return have;
            ulong h = 0;
            var e = OpenVR.Overlay.FindOverlay(key, ref h);
            if (e != EVROverlayError.None) e = OpenVR.Overlay.CreateOverlay(key, name, ref h);
            if (e != EVROverlayError.None) { _log.LogWarning("SmartLoading VR: overlay '" + name + "' not created (" + e + ")"); return 0; }
            return h;
        }

        private static Texture_t Tex(Texture t) { return new Texture_t { handle = t.GetNativeTexturePtr(), eType = ETextureType.DirectX, eColorSpace = EColorSpace.Auto }; }

        // D3D: Unity's render textures are stored upside down -> v flipped (as Valve's SteamVR_LoadLevel does)
        private static void SetBounds(ulong h, float u0, float u1, float v0, float v1)
        {
            var b = new VRTextureBounds_t { uMin = u0, uMax = u1, vMin = 1f - v0, vMax = 1f - v1 };
            OpenVR.Overlay.SetOverlayTextureBounds(h, ref b);
        }

        // world-locked: distanceM ahead of where the viewer looks at the load start, level, slightly low, facing the viewer
        private static void Ahead(ETrackingUniverseOrigin origin, float distanceM, out Vector3 pos, out Quaternion rot)
        {
            var poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
            OpenVR.System.GetDeviceToAbsoluteTrackingPose(origin, 0f, poses);
            var hmd = new SteamVR_Utils.RigidTransform(poses[OpenVR.k_unTrackedDeviceIndex_Hmd].mDeviceToAbsoluteTracking);
            Vector3 fwd = hmd.rot * Vector3.forward; fwd.y = 0f;
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
            fwd.Normalize();
            pos = hmd.pos + fwd * distanceM - 0.12f * Vector3.up;
            rot = Quaternion.LookRotation(fwd);
        }

        private static void Place(ulong h, ETrackingUniverseOrigin origin, Vector3 pos, Quaternion rot)
        {
            var m = new SteamVR_Utils.RigidTransform(pos, rot).ToHmdMatrix34();
            OpenVR.Overlay.SetOverlayTransformAbsolute(h, origin, ref m);
        }

        // a calm dark room: vertically symmetric gradient (dark above and below, a soft band at the horizon), so the
        // DirectX up/down flip of the faces cannot turn it upside down; top and bottom faces the edge colour
        private static Texture2D[] MakeSky()
        {
            const int n = 128;
            Color edge = new Color(0.035f, 0.04f, 0.06f), band = new Color(0.12f, 0.13f, 0.18f);
            var faces = new Texture2D[6];
            for (int f = 0; f < 6; f++)
            {
                var t = new Texture2D(n, n, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp };
                var px = new Color[n * n];
                for (int y = 0; y < n; y++)
                {
                    float v = (y + 0.5f) / n * 2f - 1f;
                    Color c = f >= 4 ? edge : Color.Lerp(band, edge, Mathf.SmoothStep(0f, 1f, Mathf.Abs(v)));
                    for (int x = 0; x < n; x++) px[y * n + x] = c;
                }
                t.SetPixels(px); t.Apply(false, true);
                faces[f] = t;
            }
            return faces;
        }

        // 2048 x 8: left half white (the done part), right half transparent; the overlay shows a half-width window of it
        private static Texture2D MakeLine()
        {
            const int w = 2048, h = 8;
            var t = new Texture2D(w, h, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            var px = new Color32[w * h];
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) px[y * w + x] = x < w / 2 ? new Color32(255, 255, 255, 230) : new Color32(255, 255, 255, 0);
            t.SetPixels32(px); t.Apply(false, true);
            return t;
        }

        private void Fail(Exception ex)
        {
            _failed = true;
            _log.LogWarning("SmartLoading VR: " + ex.Message + ": loading screen off for this session");
            _active = true; // a failure inside Start may come after the fade-out: always fade back in and clear
            Stop(0f);
        }

        public void Dispose()
        {
            Stop(0f);
            try { if (OpenVR.Overlay != null) { if (_screen != 0) OpenVR.Overlay.DestroyOverlay(_screen); if (_next != 0) OpenVR.Overlay.DestroyOverlay(_next); if (_line != 0) OpenVR.Overlay.DestroyOverlay(_line); } } catch (Exception) { }
            _screen = _next = _line = 0;
            if (_sky != null) foreach (var t in _sky) if (t != null) UnityEngine.Object.Destroy(t);
            if (_lineTex != null) UnityEngine.Object.Destroy(_lineTex);
            _sky = null; _lineTex = null;
        }
    }
}
