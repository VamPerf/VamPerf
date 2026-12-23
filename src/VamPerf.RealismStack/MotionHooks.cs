using System;
using HarmonyLib;
using UnityEngine;

namespace VamPerf.RealismStack
{
    /// <summary>Motion vectors, VaM side: postfixes on VaM's two buffer draws (DAZSkinV2 / DAZSkinWrap DrawMeshGPU) record what was drawn (MotionVectors.cs is free of VaM's types: the stereo harness uses it).</summary>
    internal static partial class MV
    {
        private static AccessTools.FieldRef<DAZSkinV2, Mesh> _skinMesh;
        private static AccessTools.FieldRef<DAZSkinV2, bool> _skinSmooth, _skinSuspend;
        private static AccessTools.FieldRef<DAZSkinWrap, Mesh> _wrapMesh;
        private static AccessTools.FieldRef<DAZSkinWrap, ComputeBuffer> _wrapDraw, _wrapDelayed;
        private static AccessTools.FieldRef<DAZSkinWrap, bool> _wrapSuspend;

        /// <summary>Patches the two draw methods; false (logged by the caller) when VaM's code is not as expected.</summary>
        public static string Install(Harmony h)
        {
            var skinDraw = AccessTools.Method(typeof(DAZSkinV2), "DrawMeshGPU", Type.EmptyTypes);
            var wrapDraw = AccessTools.Method(typeof(DAZSkinWrap), "DrawMeshGPU", new[] { typeof(bool) });
            if (skinDraw == null || wrapDraw == null) return "VaM's DrawMeshGPU methods not found";
            try
            {
                _skinMesh = AccessTools.FieldRefAccess<DAZSkinV2, Mesh>("mesh");
                _skinSmooth = AccessTools.FieldRefAccess<DAZSkinV2, bool>("_useSmoothing");
                _skinSuspend = AccessTools.FieldRefAccess<DAZSkinV2, bool>("_renderSuspend");
                _wrapMesh = AccessTools.FieldRefAccess<DAZSkinWrap, Mesh>("mesh");
                _wrapDraw = AccessTools.FieldRefAccess<DAZSkinWrap, ComputeBuffer>("_drawVerticesBuffer");
                _wrapDelayed = AccessTools.FieldRefAccess<DAZSkinWrap, ComputeBuffer>("_delayedVertsBuffer");
                _wrapSuspend = AccessTools.FieldRefAccess<DAZSkinWrap, bool>("_renderSuspend");
            }
            catch (Exception e) { return "VaM's skin fields not as expected: " + e.Message; }
            try
            {
                h.Patch(skinDraw, postfix: new HarmonyMethod(typeof(MV), nameof(SkinPost)));
                h.Patch(wrapDraw, postfix: new HarmonyMethod(typeof(MV), nameof(WrapPost)));
            }
            catch (Exception e) { h.UnpatchSelf(); return "VaM's draw methods could not be patched: " + e.Message; }
            // simulated hair (GPUTools): VaM calls HairRender.Dispatch every frame; without it hair keeps camera motion only
            var hairDispatch = AccessTools.Method(typeof(GPUTools.Hair.Scripts.Runtime.Render.HairRender), "Dispatch", Type.EmptyTypes);
            try
            {
                _hairData = AccessTools.FieldRefAccess<GPUTools.Hair.Scripts.Runtime.Render.HairRender, GPUTools.Hair.Scripts.Runtime.Data.HairDataFacade>("data");
                _hairRend = AccessTools.FieldRefAccess<GPUTools.Hair.Scripts.Runtime.Render.HairRender, MeshRenderer>("rend");
                if (hairDispatch != null) h.Patch(hairDispatch, postfix: new HarmonyMethod(typeof(MV), nameof(HairPost)));
            }
            catch (Exception) { _hairData = null; } // hair keeps camera motion only
            return null;
        }

        public static float HairSplat = 0.006f; // half width of the ribbon along a strand (m): covers VaM's strands drawn between guide strands
        private static bool _hairLayoutLogged;
        private static AccessTools.FieldRef<GPUTools.Hair.Scripts.Runtime.Render.HairRender, GPUTools.Hair.Scripts.Runtime.Data.HairDataFacade> _hairData;
        private static AccessTools.FieldRef<GPUTools.Hair.Scripts.Runtime.Render.HairRender, MeshRenderer> _hairRend;

        private static void HairPost(GPUTools.Hair.Scripts.Runtime.Render.HairRender __instance)
        {
            if (!On || _hairData == null) return;
            try
            {
                var rend = _hairRend(__instance);
                if (rend == null || !rend.enabled || !rend.gameObject.activeInHierarchy) return;
                var d = _hairData(__instance);
                var buf = d != null ? d.TessRenderParticles : null;
                if (buf == null || buf.ComputeBuffer == null || d.Particles == null) return;
                int n = (int)d.TessFactor.y * d.Particles.Count;
                if (!_hairLayoutLogged) { _hairLayoutLogged = true; LogHairLayout(buf.ComputeBuffer, n, d); }
                RecordHair(__instance, buf.ComputeBuffer, n, HairSplat);
            }
            catch (Exception e) { Fail(e); }
        }

        // once per session: how GPUTools orders the render particles (the ribbons join neighbours with the same RootIndex)
        private static void LogHairLayout(ComputeBuffer buf, int n, GPUTools.Hair.Scripts.Runtime.Data.HairDataFacade d)
        {
            if (RealismMotionCheck.Log == null) return;
            int m = Math.Min(n, 4096);
            var a = new GPUTools.Hair.Scripts.Runtime.Render.TessRenderParticle[m];
            buf.GetData(a, 0, 0, m);
            var runs = new System.Text.StringBuilder(); int run = 1, strands = 0; float maxStep = 0f;
            for (int i = 1; i < m; i++)
            {
                if (a[i].RootIndex == a[i - 1].RootIndex) { run++; maxStep = Mathf.Max(maxStep, (a[i].Position - a[i - 1].Position).magnitude); continue; }
                if (strands++ < 8) runs.Append(run).Append(' ');
                run = 1;
            }
            RealismMotionCheck.Log("motion vectors: hair layout " + n + " points (guide points " + d.Particles.Count + ", segments " + d.Size.y + ", tess " + d.TessFactor.y
                + "): first runs of one RootIndex " + runs + "; " + strands + " root changes in the first " + m + ", longest step within a run "
                + (maxStep * 100f).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " cm, interpolation " + a[0].Interpolation + " / " + a[Math.Min(1, m - 1)].Interpolation);
        }

        private static void SkinPost(DAZSkinV2 __instance)
        {
            if (!On) return;
            try
            {
                var s = __instance;
                if (_skinSuspend(s) || DAZSkinV2.staticDraw) return;
                var cur = s.delayDisplayOneFrame ? s.delayedVertsBuffer : _skinSmooth(s) ? s.smoothedVertsBuffer : s.rawVertsBuffer;
                var m = Matrix4x4.identity; m.m03 += s.drawOffset.x; m.m13 += s.drawOffset.y; m.m23 += s.drawOffset.z;
                Record(s, _skinMesh(s), m, cur, s.GPUuseSimpleMaterial && s.GPUsimpleMaterial != null, s.materialsEnabled, s.GPUmaterials);
            }
            catch (Exception e) { Fail(e); }
        }

        private static void WrapPost(DAZSkinWrap __instance, bool noDelay)
        {
            if (!On) return;
            try
            {
                var w = __instance;
                if (_wrapSuspend(w) || DAZSkinV2.staticDraw) return;
                var cur = w.skin != null && w.skin.delayDisplayOneFrame && !noDelay ? _wrapDelayed(w) : _wrapDraw(w);
                Record(w, _wrapMesh(w), Matrix4x4.identity, cur, w.GPUuseSimpleMaterial && w.GPUsimpleMaterial != null, w.materialsEnabled, w.GPUmaterials);
            }
            catch (Exception e) { Fail(e); }
        }

    }
}
