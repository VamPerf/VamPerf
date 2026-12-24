using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using VamPerf.PackageIndex;

namespace VamPerf.CpuBoost
{
    /// <summary>
    /// CpuBoost, part "PersistentSkinDraw": built because Graphics.DrawMesh seemed to allocate ~412 B per call. That
    /// garbage came from the Profiler's own test hook on DrawMesh, not from Unity, and measured again without it the part
    /// gains nothing (245-252 fps off, 246-247 on, 1 / 0 collections in 9 minutes). VaM still decides everything each frame (which zones, materials, shadows,
    /// its buffer bindings), but the Graphics.DrawMesh call inside DAZSkinV2.DrawMeshGPU and DAZSkinWrap.DrawMeshGPU is swapped
    /// (transpiler) for Record(): it notes slot, material, shadow, layer and matrix, and after VaM's method a persistent MeshRenderer per
    /// skin / wrap is brought in line with that, changing Unity state only when something changed (no per-frame allocation). A slot VaM
    /// did not draw this frame gets no material; a renderer whose owner did not draw this frame is hidden before any camera culls.
    /// Shadows per slot: two renderers per skin / wrap, one casting (ShadowCastingMode.On) and one not, each slot in the one VaM's call
    /// asked for (materials untouched: the camera depth texture is drawn with the ShadowCaster pass too, which RealismStack's AO / contact
    /// shadows need). Probes blended at the bounds as DrawMesh does, no motion vectors, no occlusion, an empty property
    /// block so Unity never batches them (VaM's shaders read the verts buffer by vertex id). Anything unexpected (a camera or property
    /// block given, a slot out of range) = Unity's own DrawMesh for that call.
    /// </summary>
    internal sealed class PersistentDraw
    {
        private static PersistentDraw _it;
        private static object _cur; // the skin / wrap whose DrawMeshGPU runs (main thread)
        private static MethodInfo _real;
        private static Material _nothing; // Unity draws an EMPTY slot of a MeshRenderer as the magenta error material

        private sealed class H
        {
            public object Owner; public GameObject Go, GoOff; public MeshRenderer R, ROff; public Mesh Mesh;
            public Material[] Want = new Material[0], On = new Material[0], Off = new Material[0]; public bool[] Cast = new bool[0];
            public bool Handle; // a control handle (FreeControllerV3): one mesh, keyed by its own material
            public int Frame = -1, Layer = -1; public bool Recv; public Matrix4x4 M, MSet = new Matrix4x4();
        }
        private readonly Dictionary<object, H> _h = new Dictionary<object, H>();
        private readonly List<H> _list = new List<H>();
        private readonly List<H> _pending = new List<H>(); // recorded during the current VaM draw method, committed after it
        private readonly ManualLogSource _log;
        private int _hiddenFrame = -1;
        private float _nextScan;
        private bool _failed;

        public PersistentDraw(ManualLogSource log) { _log = log; }

        public void Apply(Harmony h)
        {
            _real = typeof(Graphics).GetMethod("DrawMesh", new[] { typeof(Mesh), typeof(Matrix4x4), typeof(Material), typeof(int), typeof(Camera), typeof(int), typeof(MaterialPropertyBlock), typeof(bool), typeof(bool) });
            var skinDraw = Compat.Find(_log, typeof(DAZSkinV2), "DrawMeshGPU", typeof(void));
            var wrapDraw = Compat.Find(_log, typeof(DAZSkinWrap), "DrawMeshGPU", typeof(void), typeof(bool));
            if (_real == null || skinDraw == null || wrapDraw == null) throw new Exception("VaM's or Unity's draw methods are not as expected");
            var discard = Shader.Find("Custom/Discard"); // VaM's own hide shader (MaterialOptions.hideShader): a slot of ours that draws nothing
            if (discard == null) throw new Exception("VaM's Custom/Discard shader not found");
            _nothing = new Material(discard) { name = "VamPerf nothing", hideFlags = HideFlags.DontUnloadUnusedAsset };
            _it = this;
            const BindingFlags f = BindingFlags.Static | BindingFlags.NonPublic;
            var pre = new HarmonyMethod(typeof(PersistentDraw).GetMethod(nameof(Pre), f));
            var post = new HarmonyMethod(typeof(PersistentDraw).GetMethod(nameof(Post), f));
            var tr = new HarmonyMethod(typeof(PersistentDraw).GetMethod(nameof(Swap), f));
            try
            {
                h.Patch(skinDraw, pre, post, tr);
                h.Patch(wrapDraw, pre, post, tr);
                if (_swapped < 2) throw new Exception("Graphics.DrawMesh not found in VaM's draw methods (" + _swapped + " swapped)");
            }
            catch
            {
                _it = null; // Record falls back to Unity's DrawMesh; no PreCull / Tick would ever hide a renderer of ours
                h.Unpatch(skinDraw, HarmonyPatchType.All, h.Id); h.Unpatch(wrapDraw, HarmonyPatchType.All, h.Id);
                throw;
            }
            Camera.onPreCull += PreCull;
            _log.LogInfo("CpuBoost PersistentSkinDraw: " + _swapped + " DrawMesh calls in VaM's skin / wrap draws go to persistent renderers");
        }

        /// <summary>Also the control handles VaM draws in FreeControllerV3.Update (~5-10 kB of garbage per frame in edit mode).</summary>
        public void ApplyHandles(Harmony h)
        {
            var upd = Compat.Find(_log, typeof(FreeControllerV3), "Update", typeof(void));
            if (upd == null) throw new Exception("FreeControllerV3.Update is not as expected");
            int before = _swapped;
            const BindingFlags f = BindingFlags.Static | BindingFlags.NonPublic;
            h.Patch(upd, new HarmonyMethod(typeof(PersistentDraw).GetMethod(nameof(Pre), f)), new HarmonyMethod(typeof(PersistentDraw).GetMethod(nameof(Post), f)), new HarmonyMethod(typeof(PersistentDraw).GetMethod(nameof(Swap), f)));
            _log.LogInfo("CpuBoost PersistentSkinDraw: " + (_swapped - before) + " DrawMesh calls in VaM's control handles go to persistent renderers too");
        }

        private static int _swapped;
        private static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code)
        {
            var rec = typeof(PersistentDraw).GetMethod(nameof(Record), BindingFlags.Static | BindingFlags.NonPublic);
            foreach (var c in code)
            {
                if ((c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt) && c.operand is MethodInfo m && m == _real) { c.opcode = OpCodes.Call; c.operand = rec; _swapped++; }
                yield return c;
            }
        }

        private static void Pre(object __instance) { _cur = __instance; }
        private static void Post(object __instance)
        {
            var it = _it;
            _cur = null;
            if (it == null || it._pending.Count == 0) return; // nothing drawn this frame: PreCull hides it
            try { if (!it._failed) for (int i = 0; i < it._pending.Count; i++) it.Commit(it._pending[i]); }
            catch (Exception e) { it.Fail(e); }
            it._pending.Clear();
        }

        // same signature as the Graphics.DrawMesh it replaces
        private static void Record(Mesh mesh, Matrix4x4 matrix, Material material, int layer, Camera camera, int submesh, MaterialPropertyBlock props, bool castShadows, bool receiveShadows)
        {
            var it = _it; var owner = _cur;
            if (it == null || it._failed || owner == null || camera != null || props != null || mesh == null || material == null)
            { Graphics.DrawMesh(mesh, matrix, material, layer, camera, submesh, props, castShadows, receiveShadows); return; }
            bool handle = owner is FreeControllerV3;
            object key = handle ? (object)material : owner; // shortcut: a handle H stays (hidden) until its material is destroyed; fine for VaM's per-controller materials
            H h;
            if (!it._h.TryGetValue(key, out h)) { h = it.Make(key); h.Handle = handle; }
            int fr = Time.frameCount;
            if (handle && h.Frame == fr) { Graphics.DrawMesh(mesh, matrix, material, layer, camera, submesh, props, castShadows, receiveShadows); return; } // one material drawn twice in a frame
            if (h.Mesh != mesh) it.Rebind(h, mesh);
            if (submesh < 0 || submesh >= h.Want.Length) { Graphics.DrawMesh(mesh, matrix, material, layer, camera, submesh, props, castShadows, receiveShadows); return; }
            if (h.Frame != fr) { Array.Clear(h.Want, 0, h.Want.Length); h.Frame = fr; it._pending.Add(h); }
            h.Want[submesh] = material; h.Cast[submesh] = castShadows;
            h.Layer = layer; h.Recv = receiveShadows; h.M = matrix;
        }

        private H Make(object owner)
        {
            var h = new H { Owner = owner };
            string n = "VamPerfSkinDraw_" + ((owner as UnityEngine.Object) != null ? ((UnityEngine.Object)owner).name : "?");
            h.R = NewRenderer(n, ShadowCastingMode.On, out h.Go);
            h.ROff = NewRenderer(n + "_noshadow", ShadowCastingMode.Off, out h.GoOff);
            _h[owner] = h; _list.Add(h);
            return h;
        }

        private static readonly MaterialPropertyBlock Empty = new MaterialPropertyBlock();
        private static MeshRenderer NewRenderer(string name, ShadowCastingMode mode, out GameObject go)
        {
            go = new GameObject(name);
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<MeshFilter>();
            var r = go.AddComponent<MeshRenderer>();
            r.enabled = false;
            r.shadowCastingMode = mode;
            r.lightProbeUsage = LightProbeUsage.BlendProbes;
            r.reflectionProbeUsage = ReflectionProbeUsage.BlendProbes;
            r.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            r.allowOcclusionWhenDynamic = false;
            r.SetPropertyBlock(Empty); // never batched (VaM's skin shaders read the verts buffer by vertex id)
            return r;
        }

        private void Rebind(H h, Mesh mesh)
        {
            h.Mesh = mesh;
            h.Go.GetComponent<MeshFilter>().sharedMesh = mesh; h.GoOff.GetComponent<MeshFilter>().sharedMesh = mesh;
            int n = mesh.subMeshCount;
            h.Want = new Material[n]; h.On = new Material[n]; h.Off = new Material[n]; h.Cast = new bool[n];
            for (int i = 0; i < n; i++) { h.On[i] = _nothing; h.Off[i] = _nothing; }
            h.R.sharedMaterials = h.On; h.ROff.sharedMaterials = h.Off; h.Frame = -1;
        }

        private void Commit(H h)
        {
            bool on = false, off = false;
            for (int i = 0; i < h.Want.Length; i++)
            {
                var m = h.Want[i];
                Material a = m != null && h.Cast[i] ? m : _nothing, b = m != null && !h.Cast[i] ? m : _nothing;
                if (h.On[i] != a) { h.On[i] = a; on = true; }
                if (h.Off[i] != b) { h.Off[i] = b; off = true; }
            }
            if (on) h.R.sharedMaterials = h.On;
            if (off) h.ROff.sharedMaterials = h.Off;
            Sync(h.R, h.Go, h, HasAny(h.On));
            Sync(h.ROff, h.GoOff, h, HasAny(h.Off));
            h.MSet = h.M;
        }

        private static bool Same(Matrix4x4 a, Matrix4x4 b) { for (int i = 0; i < 16; i++) if (a[i] != b[i]) return false; return true; } // no boxing (Equals(object))
        private static bool HasAny(Material[] a) { for (int i = 0; i < a.Length; i++) if (a[i] != null && a[i] != _nothing) return true; return false; }

        private static void Sync(MeshRenderer r, GameObject go, H h, bool show)
        {
            if (r.receiveShadows != h.Recv) r.receiveShadows = h.Recv;
            if (go.layer != h.Layer) go.layer = h.Layer;
            if (!Same(h.M, h.MSet)) // exact: Unity's Matrix4x4 == is approximate, and MSet follows M every commit
            {
                var t = go.transform;
                t.position = h.M.GetColumn(3);
                t.rotation = h.M.rotation;
                t.localScale = h.M.lossyScale;
            }
            if (r.enabled != show) r.enabled = show;
        }
        // before any camera culls: a renderer whose skin / wrap was not drawn this frame shows nothing (VaM suspended or skipped it)
        private void PreCull(Camera c)
        {
            int fr = Time.frameCount;
            if (_hiddenFrame == fr) return;
            _hiddenFrame = fr;
            for (int i = 0; i < _list.Count; i++)
            {
                var h = _list[i];
                if (h.Frame == fr) continue;
                if (h.R != null && h.R.enabled) h.R.enabled = false;
                if (h.ROff != null && h.ROff.enabled) h.ROff.enabled = false;
            }
        }

        public void Tick(float now)
        {
            if (_failed || now < _nextScan) return;
            _nextScan = now + 2f;
            for (int i = _list.Count - 1; i >= 0; i--)
            {
                var h = _list[i];
                if (h.Owner is UnityEngine.Object o && o == null) { Destroy(h); _h.Remove(h.Owner); _list.RemoveAt(i); }
            }
        }

        private static void Destroy(H h) { if (h.Go != null) UnityEngine.Object.Destroy(h.Go); if (h.GoOff != null) UnityEngine.Object.Destroy(h.GoOff); }

        private void Fail(Exception e)
        {
            _failed = true;
            _log.LogError("CpuBoost PersistentSkinDraw stopped for this session (Unity's DrawMesh again): " + e);
            Stop();
            CpuBoostPlugin.Stopped("PersistentSkinDraw", e);
        }

        public void Stop()
        {
            _it = null; // Record falls back to Unity's DrawMesh from the next call on
            Camera.onPreCull -= PreCull;
            foreach (var h in _list) Destroy(h);
            _list.Clear(); _h.Clear(); _pending.Clear();
        }
    }
}
