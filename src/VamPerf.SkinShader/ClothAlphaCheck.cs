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
    /// Test only ([Test] ClothAlphaCheckAfterSeconds, v0.6 cloth): VaM's transparency rule for clothing, measured. A flat
    /// square fills an orthographic view; copies of a worn item's material get a known alpha ramp (u = 0..1 left to right,
    /// colour 0.5) and one change per case (_AlphaAdjust, _Color.a, _AlphaTex, _Cutoff); each copy is drawn over black
    /// and over white, so the coverage per pixel is a = 1 - (white - black) whatever the lighting (the scene's own lights).
    /// VaM's clothing shader and ours (when given) in the same frames -> clothalpha_*.csv + one log line per case.
    /// </summary>
    internal static class ClothAlphaCheck
    {
        private const int Size = 128;

        public static IEnumerator Run(Material src, Shader stock, Shader ours, Vector3 at, string outDir, ManualLogSource log)
        {
            var inv = CultureInfo.InvariantCulture;
            GameObject camGo = null, quadGo = null, lightGo = null;
            int layer = 30;
            RenderTexture rt = null; Texture2D read = null, ramp = null, rampRev = null, solid = null; Mesh mesh = null;
            var buffers = new List<ComputeBuffer>(); var mats = new List<Material>();
            StreamWriter w = null;
            try
            {
                Directory.CreateDirectory(outDir);
                for (int l = 30; l >= 8; l--) if (string.IsNullOrEmpty(LayerMask.LayerToName(l))) { layer = l; break; }
                rt = new RenderTexture(Size, Size, 24, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
                read = new Texture2D(Size, Size, TextureFormat.RGBAFloat, false, true);
                ramp = Ramp(false); rampRev = Ramp(true); solid = Ramp(false, true);

                camGo = new GameObject("VamPerfClothAlphaCam");
                var cam = camGo.AddComponent<Camera>();
                cam.enabled = false; cam.orthographic = true; cam.orthographicSize = 0.05f; cam.nearClipPlane = 0.01f; cam.farClipPlane = 1f;
                cam.cullingMask = 1 << layer; cam.clearFlags = CameraClearFlags.SolidColor; cam.allowHDR = false; cam.allowMSAA = false;
                cam.renderingPath = RenderingPath.Forward; cam.stereoTargetEye = StereoTargetEyeMask.None; cam.targetTexture = rt;
                camGo.transform.SetPositionAndRotation(at + Vector3.forward * 0.3f, Quaternion.LookRotation(-Vector3.forward, Vector3.up));
                Vector3 right = camGo.transform.right, up = camGo.transform.up, toCam = -camGo.transform.forward;
                mesh = Square(at, 0.12f, right, up, toCam, buffers); // 0.12 m wide, a little larger than the 0.10 m view (U / X below)
                quadGo = new GameObject("VamPerfClothAlphaSquare") { layer = layer };
                quadGo.AddComponent<MeshFilter>().sharedMesh = mesh;
                var mr = quadGo.AddComponent<MeshRenderer>();
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; mr.receiveShadows = false;
                mr.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off; mr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
                w = new StreamWriter(Path.Combine(outDir, "clothalpha_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", inv) + ".csv"), false);
                w.WriteLine("case,shader,u,texA,bR,bG,bB,bA,wR,wG,wB,wA");
                log.LogInfo("cloth alpha check: material '" + src.name + "' (VaM's " + (stock != null ? stock.name : "?") + "), ours " + (ours != null ? ours.name : "none") + ", layer " + layer);
            }
            catch (Exception e) { log.LogError("cloth alpha check setup failed: " + e); w = null; }

            if (w != null)
            {
                var cam = camGo.GetComponent<Camera>(); var mr = quadGo.GetComponent<MeshRenderer>();
                // case -> material change; "texA" is what the ramp gives at u (MainTex alpha), the cases change the rest
                var cases = new List<KeyValuePair<string, Action<Material>>> {
                    new KeyValuePair<string, Action<Material>>("base", m => { }),
                    new KeyValuePair<string, Action<Material>>("adjust-0.5", m => m.SetFloat("_AlphaAdjust", -0.5f)),
                    new KeyValuePair<string, Action<Material>>("adjust+0.5", m => m.SetFloat("_AlphaAdjust", 0.5f)),
                    new KeyValuePair<string, Action<Material>>("colorA0.5", m => { var c = m.GetColor("_Color"); c.a = 0.5f; m.SetColor("_Color", c); }),
                    new KeyValuePair<string, Action<Material>>("alphaTexReversed", m => m.SetTexture("_AlphaTex", rampRev)),
                    new KeyValuePair<string, Action<Material>>("alphaTexOnly", m => { m.SetTexture("_MainTex", solid); m.SetTexture("_AlphaTex", ramp); }),
                    new KeyValuePair<string, Action<Material>>("cutoff0.5", m => m.SetFloat("_Cutoff", 0.5f)) };
                var shaders = new List<KeyValuePair<string, Shader>> { new KeyValuePair<string, Shader>("stock", stock != null ? stock : src.shader) };
                if (ours != null) shaders.Add(new KeyValuePair<string, Shader>("ours", ours));
                foreach (var cs in cases)
                {
                    var summary = new System.Text.StringBuilder("cloth alpha check " + cs.Key + ":");
                    foreach (var sh in shaders)
                    {
                        Color[] black = null, white = null;
                        try
                        {
                            var m = new Material(src) { shader = sh.Value, renderQueue = src.renderQueue };
                            mats.Add(m);
                            m.SetTexture("_MainTex", ramp); m.SetTextureScale("_MainTex", Vector2.one); m.SetTextureOffset("_MainTex", Vector2.zero);
                            if (m.HasProperty("_AlphaTex")) { m.SetTexture("_AlphaTex", null); m.SetTextureScale("_AlphaTex", Vector2.one); m.SetTextureOffset("_AlphaTex", Vector2.zero); }
                            if (m.HasProperty("_BumpMap")) m.SetTexture("_BumpMap", null);
                            if (m.HasProperty("_DecalTex")) m.SetTexture("_DecalTex", null);
                            cs.Value(m);
                            m.SetBuffer("verts", buffers[0]); m.SetBuffer("normals", buffers[1]); m.SetBuffer("tangents", buffers[2]);
                            mr.sharedMaterial = m;
                            cam.backgroundColor = new Color(0, 0, 0, 0); black = RenderRead(cam, rt, read);
                            cam.backgroundColor = new Color(1, 1, 1, 1); white = RenderRead(cam, rt, read);
                        }
                        catch (Exception e) { log.LogError("cloth alpha check " + cs.Key + " " + sh.Key + ": " + e.Message); }
                        if (black == null) continue;
                        int y = Size / 2;
                        for (int x = 0; x < Size; x += 2)
                        {
                            float u = U(x);
                            Color b = black[y * Size + x], wh = white[y * Size + x];
                            w.WriteLine(string.Format(inv, "{0},{1},{2:F4},{3:F4},{4:F5},{5:F5},{6:F5},{7:F5},{8:F5},{9:F5},{10:F5},{11:F5}",
                                cs.Key, sh.Key, u, u, b.r, b.g, b.b, b.a, wh.r, wh.g, wh.b, wh.a));
                        }
                        summary.Append(" | " + sh.Key + " a(u=.1/.25/.5/.75/.9) =");
                        foreach (float uu in new[] { 0.1f, 0.25f, 0.5f, 0.75f, 0.9f })
                        {
                            int x = Mathf.Clamp(X(uu), 0, Size - 1);
                            Color b = black[y * Size + x], wh = white[y * Size + x];
                            summary.Append(string.Format(inv, " {0:F3}", 1f - (wh.g - b.g)));
                        }
                        summary.Append(string.Format(inv, " (out alpha over black at .5: {0:F3})", black[y * Size + X(0.5f)].a));
                    }
                    w.Flush();
                    log.LogInfo(summary.ToString());
                    yield return null;
                }

                // back faces (the inside of a skirt): our own light on the FRONT side (seen only by the test layer), the camera in
                // front and then behind; a shader that lights the back with its own (flipped) normal shows it dark from behind
                Vector3 toCam = Vector3.forward; Light L = null;
                try
                {
                    toCam = camGo.transform.position - at; toCam.Normalize();
                    lightGo = new GameObject("VamPerfClothAlphaLight");
                    L = lightGo.AddComponent<Light>();
                    L.type = LightType.Point; L.range = 2f; L.intensity = 2f; L.renderMode = LightRenderMode.ForcePixel; L.shadows = LightShadows.None; L.cullingMask = 1 << layer;
                    lightGo.transform.position = at + toCam * 0.3f + Vector3.up * 0.1f;
                }
                catch (Exception e) { log.LogError("cloth alpha check back faces setup: " + e.Message); }
                if (L != null)
                foreach (bool behind in new[] { false, true })
                {
                    var line = new System.Text.StringBuilder("cloth alpha check " + (behind ? "seen from behind" : "seen from the front") + " (light in front):");
                    camGo.transform.SetPositionAndRotation(at + (behind ? -toCam : toCam) * 0.3f, Quaternion.LookRotation(behind ? toCam : -toCam, Vector3.up));
                    foreach (var sh in shaders)
                    {
                        try
                        {
                            var m = new Material(src) { shader = sh.Value, renderQueue = src.renderQueue };
                            mats.Add(m);
                            m.SetTexture("_MainTex", solid); m.SetTextureScale("_MainTex", Vector2.one); m.SetTextureOffset("_MainTex", Vector2.zero);
                            if (m.HasProperty("_AlphaTex")) m.SetTexture("_AlphaTex", null);
                            if (m.HasProperty("_BumpMap")) m.SetTexture("_BumpMap", null);
                            if (m.HasProperty("_DecalTex")) m.SetTexture("_DecalTex", null);
                            m.SetBuffer("verts", buffers[0]); m.SetBuffer("normals", buffers[1]); m.SetBuffer("tangents", buffers[2]);
                            mr.sharedMaterial = m;
                            cam.backgroundColor = new Color(0, 0, 0, 0);
                            var px = RenderRead(cam, rt, read);
                            float sum = 0f; int cnt = 0;
                            for (int yy = Size / 4; yy < 3 * Size / 4; yy += 2) for (int xx = Size / 4; xx < 3 * Size / 4; xx += 2) { sum += px[yy * Size + xx].g; cnt++; }
                            line.Append(string.Format(inv, " {0} {1:F4}", sh.Key, sum / cnt));
                        }
                        catch (Exception e) { log.LogError("cloth alpha check back faces " + sh.Key + ": " + e.Message); }
                    }
                    log.LogInfo(line.ToString());
                    yield return null;
                }
            }

            try { if (w != null) w.Close(); } catch { }
            foreach (var m in mats) if (m != null) UnityEngine.Object.Destroy(m);
            foreach (var b in buffers) b.Release();
            if (quadGo != null) UnityEngine.Object.Destroy(quadGo);
            if (lightGo != null) UnityEngine.Object.Destroy(lightGo);
            if (camGo != null) UnityEngine.Object.Destroy(camGo);
            if (mesh != null) UnityEngine.Object.Destroy(mesh);
            foreach (var t in new[] { read, ramp, rampRev, solid }) if (t != null) UnityEngine.Object.Destroy(t);
            if (rt != null) rt.Release();
            log.LogInfo("cloth alpha check done");
        }

        // the square is 0.12 m wide, the view 0.10 m: pixel x sees u = 0.5 + (x + 0.5 - Size/2) / Size x (0.10 / 0.12)
        private static float U(int x) { return 0.5f + ((x + 0.5f) / Size - 0.5f) * (0.10f / 0.12f); }
        private static int X(float u) { return Mathf.RoundToInt(((u - 0.5f) * (0.12f / 0.10f) + 0.5f) * Size - 0.5f); }

        // alpha ramp along u (rgb 0.5); reversed = 1 - u in every channel (an alpha texture read from r or a); solid = alpha 1
        private static Texture2D Ramp(bool reversed, bool solidAlpha = false)
        {
            const int W = 256;
            var t = new Texture2D(W, 4, TextureFormat.RGBA32, false, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            var px = new Color[W * 4];
            for (int x = 0; x < W; x++)
            {
                float u = (x + 0.5f) / W, a = reversed ? 1f - u : u;
                for (int y = 0; y < 4; y++) px[y * W + x] = reversed ? new Color(a, a, a, a) : new Color(0.5f, 0.5f, 0.5f, solidAlpha ? 1f : a);
            }
            t.SetPixels(px); t.Apply(false);
            return t;
        }

        private static Mesh Square(Vector3 c, float size, Vector3 right, Vector3 up, Vector3 toCam, List<ComputeBuffer> buffers)
        {
            const int N = 16;
            int n = (N + 1) * (N + 1);
            var pos = new Vector3[n]; var nrm = new Vector3[n]; var tan = new Vector4[n]; var uv = new Vector2[n];
            for (int j = 0; j <= N; j++)
                for (int i = 0; i <= N; i++)
                {
                    int k = j * (N + 1) + i;
                    float u = (float)i / N, v = (float)j / N;
                    pos[k] = c + right * ((u - 0.5f) * size) + up * ((v - 0.5f) * size);
                    nrm[k] = toCam; tan[k] = new Vector4(right.x, right.y, right.z, 1f); uv[k] = new Vector2(u, v);
                }
            var tris = new List<int>();
            for (int j = 0; j < N; j++)
                for (int i = 0; i < N; i++)
                {
                    int a = j * (N + 1) + i, b = a + 1, e = a + N + 1, f = e + 1;
                    tris.AddRange(new[] { a, e, b, b, e, f }); // clockwise seen from the camera (Unity's front)
                }
            var mesh = new Mesh { vertices = pos, normals = nrm, tangents = tan, uv = uv };
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            var vb = new ComputeBuffer(n, 12); vb.SetData(pos);
            var nb = new ComputeBuffer(n, 12); nb.SetData(nrm);
            var tb = new ComputeBuffer(n, 16); tb.SetData(tan);
            buffers.Add(vb); buffers.Add(nb); buffers.Add(tb);
            return mesh;
        }

        private static Color[] RenderRead(Camera cam, RenderTexture rt, Texture2D read)
        {
            cam.Render();
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            read.ReadPixels(new Rect(0, 0, Size, Size), 0, 0, false);
            read.Apply(false);
            RenderTexture.active = prev;
            return read.GetPixels();
        }
    }
}
