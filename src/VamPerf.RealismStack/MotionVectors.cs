using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace VamPerf.RealismStack
{
    /// <summary>
    /// Motion vectors (the input DLSS needs). VaM draws skin and wrapped items with Graphics.DrawMesh from a
    /// world-space position buffer; postfixes on the two draw methods record what was drawn this frame, the camera pass draws the
    /// same meshes again with this frame's and last frame's positions. Everything else: Unity's own motion vectors.
    /// </summary>
    internal static partial class MV
    {
        public static bool On;            // the slot (config or DLSS's VamPerf.MotionVectors.Want)
        public static bool SkipHair;      // test only ([Test] MotionHairPair): this frame without the hair pass
        public static bool HairMark;      // test only ([Test] MotionHairMark): the hair pass writes one flat vector
        public static bool Debug;         // debug view over the picture
        public static Material Mat;       // Hidden/VamPerf/Realism/Motion (from the realism bundle)
        public static ComputeShader Copy; // VamPerfMotionCopy
        public static int Kernel = -1, KernelHair = -1;

        public sealed class Item
        {
            public Mesh Mesh; public Matrix4x4 M; public ComputeBuffer Cur, Prev; public bool HasPrev; public int Frame;
            public bool Hair; public int Count; // simulated hair: Cur = GPUTools' render particles (56 bytes each), Count of them in use
            public readonly List<int> Subs = new List<int>(); public Material Mat;
        }
        public static readonly Dictionary<UnityEngine.Object, Item> Items = new Dictionary<UnityEngine.Object, Item>();

        public static string Error;
        internal static void Fail(Exception e) { if (Error == null) Error = e.GetType().Name + ": " + e.Message; On = false; }

        /// <summary>No "before" for anything (scene load, camera jump): vectors are 0 for one frame instead of the whole jump; DLSS reads the frame as its reset.</summary>
        public static int ResetFrame = -1;
        public static void Reset()
        {
            foreach (var it in Items.Values) { it.HasPrev = false; if (it.Mat != null) it.Mat.SetFloat("_VamPerfHasPrev", 0f); }
            ResetFrame = Time.frameCount;
            AppDomain.CurrentDomain.SetData("VamPerf.MotionVectors.Reset", Time.frameCount);
        }

        internal static void Record(UnityEngine.Object owner, Mesh mesh, Matrix4x4 m, ComputeBuffer cur, bool simple, bool[] enabled, Material[] mats)
        {
            if (mesh == null || cur == null || Mat == null) return;
            Item it; if (!Items.TryGetValue(owner, out it)) Items[owner] = it = new Item { Mat = new Material(Mat) { hideFlags = HideFlags.DontSave } };
            if (it.Cur != cur || it.Prev == null || it.Prev.count != cur.count)
            {
                if (it.Prev == null || it.Prev.count != cur.count) { if (it.Prev != null) it.Prev.Release(); it.Prev = new ComputeBuffer(cur.count, 12); it.HasPrev = false; }
                it.Cur = cur;
                it.Mat.SetBuffer("verts", cur); it.Mat.SetBuffer("_VamPerfPrevVerts", it.Prev);
            }
            if (it.Frame < Time.frameCount - 1) it.HasPrev = false; // not drawn last frame (hidden, suspended): its "before" is stale
            it.Mesh = mesh; it.M = m; it.Frame = Time.frameCount;
            it.Subs.Clear();
            for (int i = 0; i < mesh.subMeshCount; i++)
                if (simple || (enabled != null && i < enabled.Length && enabled[i] && mats != null && i < mats.Length && mats[i] != null)) it.Subs.Add(i);
            it.Mat.SetFloat("_VamPerfHasPrev", it.HasPrev ? 1f : 0f);
        }

        /// <summary>Simulated hair (GPUTools): its render particles (world space, 56 bytes each), count in use, ribbon half width in m.</summary>
        internal static void RecordHair(UnityEngine.Object owner, ComputeBuffer cur, int count, float size)
        {
            if (cur == null || count <= 0 || Mat == null || KernelHair < 0) return;
            count = Math.Min(count, cur.count);
            Item it; if (!Items.TryGetValue(owner, out it)) Items[owner] = it = new Item { Hair = true, Mat = new Material(Mat) { hideFlags = HideFlags.DontSave } };
            if (it.Cur != cur || it.Prev == null || it.Prev.count != cur.count)
            {
                if (it.Prev == null || it.Prev.count != cur.count) { if (it.Prev != null) it.Prev.Release(); it.Prev = new ComputeBuffer(cur.count, 12); it.HasPrev = false; }
                it.Cur = cur;
                it.Mat.SetBuffer("_VamPerfHairNow", cur); it.Mat.SetBuffer("_VamPerfPrevVerts", it.Prev);
            }
            if (it.Frame < Time.frameCount - 1) it.HasPrev = false;
            it.Count = count; it.Frame = Time.frameCount;
            it.Mat.SetFloat("_VamPerfHairSize", size);
            it.Mat.SetInt("_VamPerfHairCount", count);
            it.Mat.SetFloat("_VamPerfHairMark", HairMark ? 1f : 0f);
            it.Mat.SetFloat("_VamPerfHasPrev", it.HasPrev ? 1f : 0f);
        }

        /// <summary>After the camera's render: this frame's positions become the "before" of the next frame (GPU order).</summary>
        public static void CopyDrawn()
        {
            if (Copy == null || Kernel < 0) return;
            int f = Time.frameCount;
            foreach (var it in Items.Values)
            {
                if (it.Frame != f || it.Cur == null || !it.Cur.IsValid()) continue;
                int k = it.Hair ? KernelHair : Kernel, n = it.Hair ? it.Count : it.Cur.count;
                if (k < 0) continue;
                Copy.SetBuffer(k, it.Hair ? "_SrcHair" : "_Src", it.Cur); Copy.SetBuffer(k, "_Dst", it.Prev); Copy.SetInt("_Count", n);
                Copy.Dispatch(k, (n + 63) / 64, 1, 1);
                it.HasPrev = true;
            }
        }

        private static readonly List<UnityEngine.Object> Gone = new List<UnityEngine.Object>();
        /// <summary>Drops destroyed skins / wraps and ones not drawn for 300 frames.</summary>
        public static void Prune(bool all = false)
        {
            Gone.Clear();
            foreach (var kv in Items) if (all || kv.Key == null || Time.frameCount - kv.Value.Frame > 300) Gone.Add(kv.Key);
            foreach (var k in Gone) { var it = Items[k]; if (it.Prev != null) it.Prev.Release(); if (it.Mat != null) UnityEngine.Object.Destroy(it.Mat); Items.Remove(k); }
        }
    }

    /// <summary>
    /// The motion-vector pass on one camera: Unity's motion + depth, then every buffer-drawn mesh of this frame, into
    /// _VamPerfMotionVectors (RG16F) and _VamPerfDepth (R32F raw depth); VR: double-wide like the eye texture.
    /// </summary>
    [RequireComponent(typeof(Camera))]
    public sealed class RealismMotionPass : MonoBehaviour
    {
        private Camera _cam;
        private CommandBuffer _cb;
        private RenderTexture _mv, _depth, _zbuf;
        private readonly Matrix4x4[] _curVP = new Matrix4x4[2], _prevVP = new Matrix4x4[2];
        private bool _hasPrevVP;
        private Vector3 _lastPos;
        private int _pruneAt;
        private RenderTargetIdentifier[] _mrt;

        private void OnPreCull() // before every OnPreRender: DLSS reads the reset there, in this same frame
        {
            if (!MV.On) return;
            var pos = transform.position;
            if (_hasPrevVP && (pos - _lastPos).sqrMagnitude > 1f) MV.Reset(); // a jump of over 1 m in one frame (teleport, scene load position)
            _lastPos = pos;
        }

        private void OnPreRender()
        {
            if (!MV.On || MV.Mat == null) { if (_cb != null) _cb.Clear(); return; } // MV.Fail mid-frame: the buffer must not replay old draws
            if (_cam == null) _cam = GetComponent<Camera>();
            if (MV.ResetFrame == Time.frameCount) _hasPrevVP = false;
            bool stereo = Eyes.DoubleWide(_cam);
            int w = stereo ? 2 * UnityEngine.XR.XRSettings.eyeTextureWidth : _cam.pixelWidth, h = stereo ? UnityEngine.XR.XRSettings.eyeTextureHeight : _cam.pixelHeight;
            if (_mv == null || _mv.width != w || _mv.height != h) Targets(w, h);
            for (int e = 0; e < 2; e++)
            {
                var p = stereo ? _cam.GetStereoNonJitteredProjectionMatrix(e == 1 ? Camera.StereoscopicEye.Right : Camera.StereoscopicEye.Left) : _cam.nonJitteredProjectionMatrix;
                _curVP[e] = p * Eyes.View(_cam, stereo ? e : 0, stereo);
                if (!_hasPrevVP) _prevVP[e] = _curVP[e];
            }
            Shader.SetGlobalMatrixArray("_VamPerfCurVP", _curVP);
            Shader.SetGlobalMatrixArray("_VamPerfPrevVP", _prevVP);
            Shader.SetGlobalVector("_VamPerfMotionSize", new Vector4(w, h, 1f / w, 1f / h));

            _cb.Clear();
            _cb.SetRenderTarget(_mrt, _zbuf);
            _cb.DrawProcedural(Matrix4x4.identity, MV.Mat, 0, MeshTopology.Triangles, 3);
            int f = Time.frameCount;
            foreach (var it in MV.Items.Values)
                if (it.Frame == f && !it.Hair && it.Mesh != null) foreach (int s in it.Subs) _cb.DrawMesh(it.Mesh, it.M, it.Mat, s, 1);
            foreach (var it in MV.Items.Values) // hair after the meshes: its splats pass in front of the skin they cover
                if (it.Frame == f && it.Hair && it.Count > 0 && !MV.SkipHair) _cb.DrawProcedural(Matrix4x4.identity, it.Mat, 2, MeshTopology.Points, it.Count);
        }

        private void OnPostRender()
        {
            if (!MV.On) return;
            MV.CopyDrawn();
            for (int e = 0; e < 2; e++) _prevVP[e] = _curVP[e];
            _hasPrevVP = true;
            if (++_pruneAt % 120 == 0) MV.Prune();
        }

        private void Targets(int w, int h)
        {
            Release();
            _mv = new RenderTexture(w, h, 0, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear) { name = "VamPerfMotionVectors", filterMode = FilterMode.Point };
            _depth = new RenderTexture(w, h, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear) { name = "VamPerfDepth", filterMode = FilterMode.Point };
            _zbuf = new RenderTexture(w, h, 24, RenderTextureFormat.Depth) { name = "VamPerfMotionZ" };
            _mv.Create(); _depth.Create(); _zbuf.Create();
            _mrt = new RenderTargetIdentifier[] { _mv, _depth };
            Shader.SetGlobalTexture("_VamPerfMotionVectors", _mv);
            Shader.SetGlobalTexture("_VamPerfDepth", _depth);
            _cb = new CommandBuffer { name = "VamPerf motion vectors" };
            _cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, _cb);
        }

        private void Release()
        {
            if (_cb != null) { if (_cam != null) _cam.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, _cb); _cb.Release(); _cb = null; }
            foreach (var t in new[] { _mv, _depth, _zbuf }) if (t != null) { t.Release(); Destroy(t); }
            _mv = _depth = _zbuf = null;
            Shader.SetGlobalTexture("_VamPerfMotionVectors", null); Shader.SetGlobalTexture("_VamPerfDepth", null);
        }

        private void OnDisable() { Release(); _hasPrevVP = false; }
        private void OnDestroy() { Release(); }
    }

    /// <summary>
    /// Test ([Test] MotionCheck): two frames in a row; last frame's picture moved by the vectors must match this frame's picture
    /// better than last frame's picture as it is. Mean abs luma difference (0..255) over all pixels and over the moving ones
    /// (vector over 1 px), logged; mvcheck_*_now / _warp / _before.png written. Desktop only (mono).
    /// </summary>
    [RequireComponent(typeof(Camera))]
    public sealed class RealismMotionCheck : MonoBehaviour
    {
        public static string OutDir;
        public static int Pending;                // checks asked for (one per test time)
        public static System.Action<string> Log;
        private RenderTexture _before;
        private int _state;                       // 0 idle, 1 = "before" taken this frame

        private void OnRenderImage(RenderTexture src, RenderTexture dst)
        {
            try
            {
                if (_state == 0 && Pending > 0 && MV.On)
                {
                    if (_before == null || _before.width != src.width || _before.height != src.height)
                    {
                        if (_before != null) { _before.Release(); Destroy(_before); }
                        _before = new RenderTexture(src.width, src.height, 0, RenderTextureFormat.ARGB32);
                    }
                    Graphics.Blit(src, _before);
                    _state = 1;
                }
                else if (_state == 1)
                {
                    _state = 0; Pending--;
                    // every picture through the same 8-bit copy as "before" (src is the camera's linear HDR target: read directly it is
                    // linear, i.e. far darker than the sRGB copy); the vectors through a float RGBA copy (ReadPixels takes no RGHalf)
                    var warp = RenderTexture.GetTemporary(src.width, src.height, 0, RenderTextureFormat.ARGB32);
                    var cur = RenderTexture.GetTemporary(src.width, src.height, 0, RenderTextureFormat.ARGB32);
                    Graphics.Blit(_before, warp, MV.Mat, 4);
                    Graphics.Blit(src, cur);
                    var mvTex = Shader.GetGlobalTexture("_VamPerfMotionVectors") as RenderTexture;
                    RenderTexture mvf = null;
                    if (mvTex != null) { mvf = RenderTexture.GetTemporary(mvTex.width, mvTex.height, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear); Graphics.Blit(mvTex, mvf); }
                    var now = Read(cur, TextureFormat.RGB24); var w = Read(warp, TextureFormat.RGB24); var b = Read(_before, TextureFormat.RGB24);
                    var mv = mvf != null ? Read(mvf, TextureFormat.RGBAFloat) : null;
                    RenderTexture.ReleaseTemporary(warp); RenderTexture.ReleaseTemporary(cur); if (mvf != null) RenderTexture.ReleaseTemporary(mvf);
                    Color32[] cn = now.GetPixels32(), cw = w.GetPixels32(), cb = b.GetPixels32();
                    Color[] cm = mv != null && mv.width == now.width && mv.height == now.height ? mv.GetPixels() : null;
                    double ew = 0, eb = 0, mw = 0, mb = 0; int moving = 0; float maxPx = 0f;
                    float px = 1f / now.width;
                    for (int i = 0; i < cn.Length; i++)
                    {
                        float ln = L(cn[i]), dw = Mathf.Abs(L(cw[i]) - ln), db = Mathf.Abs(L(cb[i]) - ln);
                        ew += dw; eb += db;
                        if (cm == null) continue;
                        float len = new Vector2(cm[i].r * now.width, cm[i].g * now.height).magnitude; // in pixels
                        if (len > maxPx) maxPx = len;
                        if (len > 1f) { mw += dw; mb += db; moving++; }
                    }
                    string stamp = System.DateTime.Now.ToString("HHmmss_fff");
                    System.IO.File.WriteAllBytes(System.IO.Path.Combine(OutDir, "mvcheck_" + stamp + "_now.png"), now.EncodeToPNG());
                    System.IO.File.WriteAllBytes(System.IO.Path.Combine(OutDir, "mvcheck_" + stamp + "_warp.png"), w.EncodeToPNG());
                    System.IO.File.WriteAllBytes(System.IO.Path.Combine(OutDir, "mvcheck_" + stamp + "_before.png"), b.EncodeToPNG());
                    Log(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "motion check {0}: all pixels: moved {1:F2} / as before {2:F2}; moving pixels ({3:F1} %, longest vector {7:F1} px): moved {4:F2} / as before {5:F2}{6}",
                        stamp, ew / cn.Length, eb / cn.Length, 100.0 * moving / cn.Length, moving > 0 ? mw / moving : 0, moving > 0 ? mb / moving : 0, cm == null ? " (vectors not readable)" : "", maxPx));
                    foreach (var t in new[] { now, w, b, mv }) if (t != null) Destroy(t);
                }
            }
            catch (System.Exception e) { Pending = 0; _state = 0; Log("motion check failed: " + e.Message); }
            Graphics.Blit(src, dst);
        }

        private static float L(Color32 c) { return 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b; }

        private static Texture2D Read(RenderTexture rt, TextureFormat f)
        {
            var old = RenderTexture.active; RenderTexture.active = rt;
            var t = new Texture2D(rt.width, rt.height, f, false, true);
            t.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0, false); t.Apply(false);
            RenderTexture.active = old;
            return t;
        }

        private void OnDestroy() { if (_before != null) { _before.Release(); Destroy(_before); } }
    }

    /// <summary>Debug view of the motion vectors over the picture; attached only while [MotionVectors] DebugView is on.</summary>
    [RequireComponent(typeof(Camera))]
    public sealed class RealismMotionDebug : MonoBehaviour
    {
        private Camera _cam;
        private void Awake() { _cam = GetComponent<Camera>(); }
        private void OnRenderImage(RenderTexture src, RenderTexture dst)
        {
            if (!MV.On || MV.Mat == null) { Graphics.Blit(src, dst); return; }
            Eyes.Set(MV.Mat, _cam, Eyes.DoubleWide(_cam), Eyes.TargetWidth(dst, src)); // in VR each eye showed both eyes
            Graphics.Blit(src, dst, MV.Mat, 3);
        }
    }
}
