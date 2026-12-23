using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BepInEx.Logging;
using UnityEngine;

namespace VamPerf.SkinShader
{
    /// <summary>
    /// Test only (Test.Calibrate, CalibrateMode Tess; skin v2): does our tessellated twin reproduce VaM's
    /// tessellated skin geometry? A deliberately COARSE sphere (smooth vertex normals) with copies of a tessellated zone's
    /// material is drawn by VaM's tessellated shader, by our twin and by VaM's plain shader (= no tessellation, to show how
    /// large the effect is). Phong tessellation rounds the polyhedron, so a different tessellation factor, partitioning or
    /// Phong formula shows at the silhouette. Logged per sphere coarseness and light angle: silhouette pixels that differ
    /// (XOR) between stock-tess and ours, and between stock-tess and stock-plain, plus the colour ratio ours/stock inside.
    /// Scene lights are off during the test and restored after; nothing of VaM's is changed (material copies only).
    /// </summary>
    internal static class SkinCalibrateTess
    {
        private const int Size = 256;
        private const float SphereR = 0.06f, CamDist = 0.5f, LightDist = 2f;
        private static readonly int[][] Levels = { new[] { 6, 12 }, new[] { 12, 24 } };
        private static readonly float[] Alphas = { 0f, 60f };

        public static IEnumerator Run(Atom person, Material tessMat, Shader stockTess, string stockKeywords, Shader oursTess, string outDir, ManualLogSource log)
        {
            var inv = CultureInfo.InvariantCulture;
            var sc = SuperController.singleton;
            if (person == null || tessMat == null || sc == null) { log.LogError("tess check: no tessellated zone of ours"); yield break; }
            var lightJs = new List<JSONStorable>(); var lightOn = new List<bool>();
            foreach (var a in sc.GetAtoms())
            {
                var js = a.GetStorableByID("Light");
                if (js is AdjustLightV2) { lightJs.Add(js); lightOn.Add(js.GetBoolJSONParam("on").val); js.GetBoolJSONParam("on").val = false; }
            }
            GameObject camGo = null, lightGo = null, sphereGo = null;
            RenderTexture rt = null; Texture2D read = null; Mesh mesh = null;
            var mats = new List<Material>(); var buffers = new List<ComputeBuffer>();
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            try
            {
                Directory.CreateDirectory(outDir);
                var plain = Shader.Find("Custom/Subsurface/GlossNMCullComputeBuff");
                var mStock = new Material(tessMat) { shader = stockTess }; mStock.shaderKeywords = (stockKeywords ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var mOurs = new Material(tessMat) { shader = oursTess };
                var mPlain = plain != null ? new Material(tessMat) { shader = plain } : null;
                mats.Add(mStock); mats.Add(mOurs); if (mPlain != null) mats.Add(mPlain);
                log.LogInfo(string.Format(inv, "tess check: material {0}, _Tess {1:G4} _TessPhong {2:G4} _TessTex {3}; plain shader {4}", tessMat.name,
                    tessMat.GetFloat("_Tess"), tessMat.GetFloat("_TessPhong"), tessMat.GetTexture("_TessTex") != null ? tessMat.GetTexture("_TessTex").name : "none", plain != null ? plain.name : "NOT FOUND"));

                int layer = 31;
                for (int l = 31; l >= 8; l--) if (string.IsNullOrEmpty(LayerMask.LayerToName(l))) { layer = l; break; }
                var cs = person.GetComponentInChildren<DAZCharacterSelector>(true);
                Vector3 center = cs.rootBones.GetDAZBone("chest").transform.position + Vector3.up * 1.5f;
                Vector3 fwd = Vector3.forward;
                rt = new RenderTexture(Size, Size, 24, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
                read = new Texture2D(Size, Size, TextureFormat.RGBAFloat, false, true);
                camGo = new GameObject("VamPerfTessCam");
                var cam = camGo.AddComponent<Camera>();
                cam.enabled = false; cam.stereoTargetEye = StereoTargetEyeMask.None; cam.renderingPath = RenderingPath.Forward;
                cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.clear; cam.cullingMask = 1 << layer;
                cam.allowHDR = false; cam.allowMSAA = false; cam.nearClipPlane = 0.05f; cam.farClipPlane = 5f;
                cam.fieldOfView = 2f * Mathf.Asin(SphereR / CamDist) * Mathf.Rad2Deg / 0.85f;
                cam.targetTexture = rt;
                camGo.transform.SetPositionAndRotation(center + fwd * CamDist, Quaternion.LookRotation(-fwd, Vector3.up));
                lightGo = new GameObject("VamPerfTessLight");
                var L = lightGo.AddComponent<Light>();
                L.type = LightType.Point; L.shadows = LightShadows.None; L.renderMode = LightRenderMode.ForcePixel; L.color = Color.white; L.intensity = 1f; L.range = 100f;
                sphereGo = new GameObject("VamPerfTessSphere");
                sphereGo.layer = layer;
                var mf = sphereGo.AddComponent<MeshFilter>();
                var mr = sphereGo.AddComponent<MeshRenderer>();
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; mr.receiveShadows = false;
                mr.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off; mr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;

                Vector2 uv0 = MaskUv(tessMat.GetTexture("_TessTex"), log); // the first run sat where the torso mask is off: no tessellation at all
                foreach (var lv in Levels)
                {
                    foreach (var cb in buffers) cb.Release();
                    buffers.Clear();
                    if (mesh != null) UnityEngine.Object.Destroy(mesh);
                    mesh = SkinCalibrateAngle.BuildSphere(center, SphereR, camGo.transform.right, camGo.transform.up, fwd, uv0, 0.005f, buffers, lv[0], lv[1]);
                    mf.sharedMesh = mesh;
                    foreach (var m in mats) { m.SetBuffer("verts", buffers[0]); m.SetBuffer("normals", buffers[1]); m.SetBuffer("tangents", buffers[2]); }
                    foreach (float alpha in Alphas)
                    {
                        L.transform.position = center + Quaternion.AngleAxis(alpha, Vector3.up) * fwd * LightDist;
                        mr.sharedMaterial = mStock; var s = SkinCalibrateAngle.RenderRead(cam, rt, read);
                        mr.sharedMaterial = mOurs; var o = SkinCalibrateAngle.RenderRead(cam, rt, read);
                        Color[] p = null;
                        if (mPlain != null) { mr.sharedMaterial = mPlain; p = SkinCalibrateAngle.RenderRead(cam, rt, read); }
                        log.LogInfo(string.Format(inv, "tess check: sphere {0}x{1} alpha {2}: {3}", lv[0], lv[1], alpha, Compare(s, o, p)));
                        string tag = Path.Combine(outDir, "skintess_" + stamp + "_" + lv[0] + "x" + lv[1] + "_a" + alpha + "_");
                        SkinCalibrateAngle.SavePng(s, tag + "stock.png", 1f, false);
                        SkinCalibrateAngle.SavePng(o, tag + "ours.png", 1f, false);
                        if (p != null) SkinCalibrateAngle.SavePng(p, tag + "plain.png", 1f, false);
                    }
                }
            }
            catch (Exception e) { log.LogError("tess check failed: " + e); }

            try
            {
                foreach (var go in new[] { camGo, lightGo, sphereGo }) if (go != null) UnityEngine.Object.Destroy(go);
                foreach (var cb in buffers) cb.Release();
                if (mesh != null) UnityEngine.Object.Destroy(mesh);
                foreach (var m in mats) UnityEngine.Object.Destroy(m);
                if (rt != null) { rt.Release(); UnityEngine.Object.Destroy(rt); }
                if (read != null) UnityEngine.Object.Destroy(read);
            }
            catch (Exception e) { log.LogError("tess check cleanup: " + e.Message); }
            int ok = 0;
            for (int i = 0; i < lightJs.Count; i++) { lightJs[i].GetBoolJSONParam("on").val = lightOn[i]; if (lightJs[i].GetBoolJSONParam("on").val == lightOn[i]) ok++; }
            log.LogInfo("tess check: done; restored " + ok + " of " + lightJs.Count + " lights");
        }

        // where the tessellation mask is solidly on: the mask is a GPU-only texture, so blit it into a small readable copy;
        // pick the texel whose 5x5 neighbourhood has the highest minimum (red), log all channels there and the coverage
        private static Vector2 MaskUv(Texture mask, ManualLogSource log)
        {
            if (mask == null) { log.LogInfo("tess check: no mask (white default), sphere uv 0.5/0.5"); return new Vector2(0.5f, 0.5f); }
            const int N = 128;
            var r = RenderTexture.GetTemporary(N, N, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            Graphics.Blit(mask, r);
            var prev = RenderTexture.active; RenderTexture.active = r;
            var t = new Texture2D(N, N, TextureFormat.RGBA32, false, true);
            t.ReadPixels(new Rect(0, 0, N, N), 0, 0); t.Apply();
            RenderTexture.active = prev; RenderTexture.ReleaseTemporary(r);
            var px = t.GetPixels(); UnityEngine.Object.Destroy(t);
            int bx = N / 2, by = N / 2, onR = 0, onA = 0; float best = -1f;
            for (int y = 2; y < N - 2; y++)
                for (int x = 2; x < N - 2; x++)
                {
                    float m = 1f;
                    for (int dy = -2; dy <= 2; dy++) for (int dx = -2; dx <= 2; dx++) m = Mathf.Min(m, px[(y + dy) * N + x + dx].r);
                    if (m > best) { best = m; bx = x; by = y; }
                }
            foreach (var c in px) { if (c.r > 0.5f) onR++; if (c.a > 0.5f) onA++; }
            var cc = px[by * N + bx];
            log.LogInfo(string.Format(CultureInfo.InvariantCulture, "tess check: mask {0}: red > 0.5 on {1:P1} of it, alpha > 0.5 on {2:P1}; solid-on texel uv ({3:F3},{4:F3}) rgba ({5:F2},{6:F2},{7:F2},{8:F2}), 5x5 min red {9:F2}",
                mask.name, (double)onR / px.Length, (double)onA / px.Length, (bx + 0.5f) / N, (by + 0.5f) / N, cc.r, cc.g, cc.b, cc.a, best));
            return new Vector2((bx + 0.5f) / N, (by + 0.5f) / N);
        }

        // coverage = any colour channel above 1e-5 (black background); XOR counts; colour ratio ours/stock over shared pixels
        private static string Compare(Color[] s, Color[] o, Color[] p)
        {
            Func<Color, bool> on = c => c.r > 1e-5f || c.g > 1e-5f || c.b > 1e-5f;
            int nS = 0, nO = 0, xo = 0, xp = 0, both = 0;
            double sr = 0, sg = 0, sb = 0, orr = 0, og = 0, ob = 0;
            for (int i = 0; i < s.Length; i++)
            {
                bool a = on(s[i]), b = on(o[i]);
                if (a) nS++; if (b) nO++;
                if (a != b) xo++;
                if (p != null && a != on(p[i])) xp++;
                if (a && b) { both++; sr += s[i].r; sg += s[i].g; sb += s[i].b; orr += o[i].r; og += o[i].g; ob += o[i].b; }
            }
            return string.Format(CultureInfo.InvariantCulture, "covered stock {0} ours {1} px; silhouette XOR stock/ours {2} px ({3:P2}), stock-tess/plain {4} px (tessellation effect); ours/stock colour R {5:F3} G {6:F3} B {7:F3}",
                nS, nO, xo, (double)xo / Math.Max(nS, 1), p != null ? xp.ToString() : "-", orr / Math.Max(sr, 1e-9), og / Math.Max(sg, 1e-9), ob / Math.Max(sb, 1e-9));
        }
    }
}
