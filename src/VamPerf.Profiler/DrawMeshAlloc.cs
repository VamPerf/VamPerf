using System;
using System.Collections;
using System.Diagnostics;
using BepInEx.Logging;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Test only (DrawMeshAllocAfterSeconds): does Unity's Graphics.DrawMesh (the overload VaM's DAZSkinV2.DrawMeshGPU uses) make
    /// garbage? The serial alloc survey put ~12 kB per Person per frame into DAZCharacterRun.LateUpdate, which only calls it.
    /// In one LateUpdate: 2000 calls, then a busy wait of the same length (what VaM's other threads allocate meanwhile), 5 rounds;
    /// the lowest of each gives bytes per call against the background. One log line; the drawn triangles are culled (tiny, far).
    /// </summary>
    internal sealed class DrawMeshAlloc : MonoBehaviour
    {
        public static void Begin(ManualLogSource log, float seconds)
        {
            var go = new GameObject("VamPerf_DrawMeshAlloc");
            DontDestroyOnLoad(go);
            var c = go.AddComponent<DrawMeshAlloc>();
            c._log = log; c._at = Time.realtimeSinceStartup + seconds;
        }

        private ManualLogSource _log;
        private float _at;

        private void LateUpdate()
        {
            if (Time.realtimeSinceStartup < _at) return;
            enabled = false;
            try { Probe(); } catch (Exception e) { _log.LogWarning("DrawMeshAlloc failed: " + e.Message); }
            Destroy(gameObject);
        }

        private void Probe()
        {
            var mesh = new Mesh { vertices = new[] { Vector3.zero, Vector3.right * 1e-4f, Vector3.up * 1e-4f }, triangles = new[] { 0, 1, 2 } };
            var mat = new Material(Shader.Find("Standard"));
            var m = Matrix4x4.TRS(new Vector3(0f, -1e4f, 0f), Quaternion.identity, Vector3.one);
            var mpb = new MaterialPropertyBlock();
            var on = UnityEngine.Rendering.ShadowCastingMode.On;
            Run("VaM's form (bool shadows, no block)", () => Graphics.DrawMesh(mesh, m, mat, 0, null, 0, null, true, true));
            Run("ShadowCastingMode, no block", () => Graphics.DrawMesh(mesh, m, mat, 0, null, 0, null, on, true));
            Run("full form (anchor null, light probes)", () => Graphics.DrawMesh(mesh, m, mat, 0, null, 0, null, on, true, null, true));
            Run("bool shadows, reused block", () => Graphics.DrawMesh(mesh, m, mat, 0, null, 0, mpb, true, true));
            Run("full form, reused block", () => Graphics.DrawMesh(mesh, m, mat, 0, null, 0, mpb, on, true, null, true));
            Run("shortest form (mesh, matrix, material, layer)", () => Graphics.DrawMesh(mesh, m, mat, 0));
            Run("nothing (the loop alone)", () => { });
        }

        private void Run(string what, Action call)
        {
            const int N = 2000;
            long drawMin = long.MaxValue, idleMin = long.MaxValue;
            var sw = new Stopwatch();
            for (int r = 0; r < 5; r++)
            {
                long h0 = GC.GetTotalMemory(false); sw.Reset(); sw.Start();
                for (int i = 0; i < N; i++) call();
                sw.Stop(); long d = GC.GetTotalMemory(false) - h0; long ticks = sw.ElapsedTicks;
                long h1 = GC.GetTotalMemory(false); sw.Reset(); sw.Start();
                while (sw.ElapsedTicks < ticks) { }
                long idle = GC.GetTotalMemory(false) - h1;
                if (d >= 0) drawMin = Math.Min(drawMin, d); // < 0 = a collection ran inside: round left out
                if (idle >= 0) idleMin = Math.Min(idleMin, idle);
            }
            _log.LogInfo("DrawMeshAlloc: " + what + ": " + (drawMin / (double)N).ToString("F1") + " B per call (" + N + " calls, lowest of 5; idle " + idleMin + " B)");
        }
    }
}