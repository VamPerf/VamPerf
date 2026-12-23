using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx.Logging;
using UnityEngine;

namespace VamPerf.SkinShader
{
    /// <summary>
    /// Test only (Test.Calibrate, CalibrateMode Angle): fits VaM's skin response vs LIGHT and VIEW angle (made
    /// after the distance sweep showed Unity's own falloff). A test sphere (6 cm) carries copies of the man's
    /// Face material: VaM's shader and ours, fed with our own skinning buffers. Its UVs cover a 1 cm patch of the face
    /// texture around a picked point (forehead, nose, cheek: different gloss), picked from the real face with our
    /// shader's UV probe. Every sphere pixel has a known normal, so one render covers all N.L / N.V; the light is swept
    /// around the sphere (alpha = angle light-sphere-camera, 0..160 deg) at 2 m with range 100 (falloff ~1 everywhere).
    /// Per pixel (stride 4; slider jobs 5): geometry, stock, ours, ours without translucency, ours diffuse only, plus our probes
    /// (albedo, spec map x sliders, gloss) -> skinang_*.csv, flushed per step. VaM's slider values -> skinang_*_meta.txt.
    /// </summary>
    internal static class SkinCalibrateAngle
    {
        private static readonly float[] Alphas = { 0f, 20f, 40f, 60f, 80f, 100f, 120f, 140f, 160f };
        private const float SphereR = 0.06f, CamDist = 0.5f, LightDist = 2f, LightRange = 100f, PatchRadiusMm = 5f;
        private const int Size = 256, Stride = 4;
        private static readonly string[] FloatProps = { "_SpecOffset", "_SpecInt", "_Shininess", "_Fresnel", "_GlossOffset", "_DiffOffset",
            "_DiffuseBumpiness", "_SpecularBumpiness", "_IBLFilter", "_AlphaAdjust" };
        private static readonly string[] ColorProps = { "_Color", "_SpecColor", "_SubdermisColor" };
        private static readonly string[] TexProps = { "_MainTex", "_SpecTex", "_GlossTex", "_BumpMap", "_DetailMap", "_DecalTex" };

        private sealed class Patch { public string Name; public Vector2 Uv; public float UvPerMm; public bool Ok; }
        private sealed class Job { public Patch P; public string Label, Set; public float[] Alphas; public int Stride; }

        // single VaM sliders changed on the sphere's material copies (first patch); '+' joins two, colours as r;g;b
        private static readonly string[] SliderSets = {
            "Shininess=2", "Shininess=4", "Shininess=9",
            "GlossOffset=0.5", "GlossOffset=2", "GlossOffset=4", "GlossOffset=4+Shininess=3",
            "Fresnel=0.5", "Fresnel=1",
            "DiffOffset=-0.5", "DiffOffset=0.5",
            "SpecInt=0.5", "SpecOffset=0",
            "Color=1;1;1", "SubdermisColor=1;1;1", "SubdermisColor=1;0.5;0.5",
            "DiffuseBumpiness=0+SpecularBumpiness=0",
            "Kw=VAMPERF_SPEC2+G.Spec2=1" }; // skin upgrade "Skin specular" at 1: energy match vs VaM's sheen (plan Task 5)
        private static readonly float[] SliderAlphas = { 0f, 40f, 100f, 140f };
        private const int SliderStride = 5;

        // shadow jobs (spot light 30 deg, hard shadows like VaM's autoShadowType; sphere casts and receives): self = the
        // sphere's own shadow on its far side, full = a blocker sphere near the light shadows all of it, half = blocker edge
        // across the middle (penumbra profile, column e = mm from the edge). G.X sets our global _VamPerfX for that job.
        // is VaM's skin shadow filter a fixed number of shadow-map TEXELS? half blocker at known resolutions
        // (spot 30 deg: texel = 1.072 m / res at 2 m; point cube face: 4 m / res), plus no-blocker references
        // verification of the VaM-like filter (fixed radius in shadow-map UV): each half-blocker job has a
        // no-blocker reference with the same light (Shadow=half... -> Shadow=self... minus Res/BlockFrom/Noise). If the kernel
        // is in shadow-map UV, the penumbra doubles at a 60 deg cone and halves at 1 m; Bias = small shadow bias (close blocker).
        // which light setting sets VaM's kernel? shadow strength 1/0.5/0.1, range 3 vs 6, intensity 3 vs 1,
        // and exact clones of Scene A's spots (all settings copied from the live light, our position). Strength needs no
        // own reference (no shadow without the blocker); Range/Intensity/Clone have one.
        // (v2, hair-shadow streak on a shoulder) POINT lights. Spots: kernel = 0.0227 x strength;
        // points were only measured at strength 1. Strength 1/0.5/0.1 and exact clones of Scene A's two shadowing points
        // (ClonePoint=0 range 10 strength 0.10, ClonePoint=1 range 5 strength 0.08), each clone with its own reference.
        // (Scene A point #3 shadow on her cheek missing in ours, #4 hair streak crisp): near occluder
        // (blocker 3 cm from the skin) and penumbra width vs light distance (3 m, 0.5 m) for clones of #3 / #4; far-side
        // brightness split by Range / Intensity / Bias / Strength (clones were 18-26% brighter there in ours).
        // Cube compare with z only: penumbras/near occluders match, far side / terminator too dark -> sweep of
        // ours' point receiver bias (G.PointBias*: VamCubeCompare); stock is the same in every variant of a base job.
        private static readonly string[] ShadowBase = {
            "Shadow=selfpoint", "Shadow=selfpoint+Bias=0.014",
            "Shadow=selfpoint+ClonePoint=0+LightDist=3", "Shadow=halfpoint+ClonePoint=0+LightDist=3+BlockFrom=2.87",
            "Shadow=selfpoint+ClonePoint=1+LightDist=0.5", "Shadow=halfpoint+ClonePoint=1+LightDist=0.5+BlockFrom=0.37" };
        // constant extra ~1.2 cm fits #3/#4 clones near the terminator but lights the deep far side ->
        // constant (z x2, +1.2 cm) vs slope-scaled (metres x tan of the light angle)
        // (variants: "", +G.PointBiasZ=1, +G.PointBiasM=0.012, +G.PointBiasSlope=0.002/0.004/0.008.) Result: fixed +1.2 cm
        // in VamCubeCompare; the sweep globals are gone, so only the plain jobs remain (re-check of the final shader).
        /// <summary>Config Test.CalibrateShadowSets: when set, the run does only these shadow jobs ('/' between jobs).</summary>
        public static string ShadowSetsOverride = "";
        /// <summary>v0.7 Test.CalibrateSliderSets: when set, the run does the patches + only these slider jobs ('/' between jobs),
        /// no shadow jobs (e.g. the black-subdermis terminator, backlog).</summary>
        public static string SliderSetsOverride = "";
        /// <summary>v0.6 cloth match (CalibrateMode Cloth): texture points of the item's own texture instead of the face pick
        /// (set by the plugin from where the texture is opaque), and no shadow jobs. Null = the skin run as before.</summary>
        public static Vector2[] FixedUvs;
        public static float FixedUvPerMm = 0.002f;
        /// <summary>v0.7 (backlog B4, [Test] CalibrateEnv): the environment light alone (VaM's Skyshop sky; the test light off), VaM's
        /// shader and ours per pixel with normal and view -> skinang_*_env.csv; only the jobs below (no light angles, no shadows).</summary>
        public static bool EnvDump;
        private static readonly string[] EnvSets = { "SpecInt=0", "IBLFilter=0.5", "IBLFilter=1", "Fresnel=0", "Fresnel=1", "Shininess=3", "GlossOffset=0", "SubdermisColor=1;1;1",
            // the sky reflection's mip choice (probe builds: _VamPerfEnvMipScale x roughness; the shipped shader uses 14)
            "G.EnvMipScale=4", "G.EnvMipScale=10", "Shininess=3+G.EnvMipScale=4", "Shininess=3+G.EnvMipScale=10", "Shininess=3+G.EnvMipScale=14" };
        private static readonly string[] ShadowVariants = { "" };
        private static readonly string[] ShadowSets = Cross(ShadowBase, ShadowVariants);
        private static string[] Cross(string[] a, string[] b)
        {
            var r = new string[a.Length * b.Length];
            for (int i = 0; i < r.Length; i++) r[i] = a[i / b.Length] + b[i % b.Length];
            return r;
        }

        private sealed class LightSnap
        {
            public string Name; public LightType Type; public float SpotAngle, Range, Intensity, Strength, Bias, NormalBias, Near, CookieSize; public Color Color;
            public LightShadows Shadows; public UnityEngine.Rendering.LightShadowResolution Res; public int CustomRes; public LightRenderMode Mode; public Texture Cookie;
            public override string ToString()
            {
                return string.Format(CultureInfo.InvariantCulture, "{0} {1}{2} range {3:F2} intensity {4:F3} color ({5:F2},{6:F2},{7:F2}) shadows {8} strength {9:F2} bias {10:F3} normalBias {11:F3} near {12:F2} res {13}/{14} mode {15} cookie {16}",
                    Name, Type, Type == LightType.Spot ? " " + SpotAngle.ToString("F1", CultureInfo.InvariantCulture) + " deg" : "", Range, Intensity, Color.r, Color.g, Color.b,
                    Shadows, Strength, Bias, NormalBias, Near, Res, CustomRes, Mode, Cookie != null ? Cookie.name : "none");
            }
        }
        private static float JobLightDist(Job j) { var v = Opt(j.Set, "LightDist"); return v != null ? float.Parse(v, CultureInfo.InvariantCulture) : LightDist; }
        private const float BlockerR = 0.04f, BlockerFromLight = 0.5f;

        private static string Opt(string set, string key)
        {
            foreach (var kv in set.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var p = kv.Split('=');
                if (p.Length == 2 && p[0].Trim() == key) return p[1].Trim();
            }
            return null;
        }

        private static void ResetSliders(Material face, Material m)
        {
            foreach (var n in FloatProps) if (face.HasProperty(n) && m.HasProperty(n)) m.SetFloat(n, face.GetFloat(n));
            foreach (var n in ColorProps) if (face.HasProperty(n) && m.HasProperty(n)) m.SetColor(n, face.GetColor(n));
        }

        private static void ApplySliders(string set, Material m)
        {
            var inv = CultureInfo.InvariantCulture;
            foreach (var kv in set.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var p = kv.Split('=');
                if (p.Length != 2 || p[0] == "Shadow" || p[0] == "Strength" || p[0] == "Kw" || p[0] == "Detail" || p[0].StartsWith("G.")) continue; // job setup, not sliders
                string name = "_" + p[0].Trim();
                var v = p[1].Split(';');
                if (v.Length == 3) m.SetColor(name, new Color(float.Parse(v[0], inv), float.Parse(v[1], inv), float.Parse(v[2], inv), 1f));
                else m.SetFloat(name, float.Parse(v[0], inv));
            }
        }

        public static IEnumerator Run(Atom man, Material face, Shader stockShader, string stockKeywords, Shader ours, string outDir, ManualLogSource log)
        {
            var inv = CultureInfo.InvariantCulture;
            var sc = SuperController.singleton;
            if (man == null || face == null || sc == null) { log.LogError("angle calibrate: no swapped Face material"); yield break; }

            // the scene's shadowing lights as they are (for clone jobs: CloneSpot=i / ClonePoint=i, widest cone / farthest range first)
            var spots = new List<LightSnap>(); var points = new List<LightSnap>();
            foreach (var l in UnityEngine.Object.FindObjectsOfType<Light>())
            {
                if (!l.isActiveAndEnabled || l.shadows == LightShadows.None || l.type == LightType.Directional) continue;
                var s = new LightSnap { Name = l.name, Type = l.type, SpotAngle = l.spotAngle, Range = l.range, Intensity = l.intensity, Color = l.color,
                    Shadows = l.shadows, Strength = l.shadowStrength, Bias = l.shadowBias, NormalBias = l.shadowNormalBias, Near = l.shadowNearPlane,
                    Res = l.shadowResolution, CustomRes = l.shadowCustomResolution, Mode = l.renderMode, Cookie = l.cookie, CookieSize = l.cookieSize };
                (l.type == LightType.Spot ? spots : points).Add(s);
            }
            spots.Sort((p, q) => q.SpotAngle.CompareTo(p.SpotAngle)); points.Sort((p, q) => q.Range.CompareTo(p.Range));
            for (int i = 0; i < spots.Count; i++) log.LogInfo("angle calibrate: CloneSpot=" + i + ": " + spots[i]);
            for (int i = 0; i < points.Count; i++) log.LogInfo("angle calibrate: ClonePoint=" + i + ": " + points[i]);

            // scene lights off, other Persons hidden (restored at the end)
            var lightJs = new List<JSONStorable>(); var lightOn = new List<bool>(); var hidden = new List<Atom>();
            foreach (var a in sc.GetAtoms())
            {
                var js = a.GetStorableByID("Light");
                if (js is AdjustLightV2) { lightJs.Add(js); lightOn.Add(js.GetBoolJSONParam("on").val); js.GetBoolJSONParam("on").val = false; }
                else if (a.type == "Person" && a != man && a.on) { hidden.Add(a); a.SetOn(false); }
            }
            // calibration probes + the sheen scale (diffuse-only renders) exist only in the VAMPERF_PROBE variant (one path, C1 a)
            Shader.EnableKeyword("VAMPERF_PROBE");
            float specScale = 1f, trans = 0f;
            Shader.SetGlobalFloat("_VamPerfSpecScale", specScale);

            GameObject pickGo = null, camGo = null, lightGo = null, sphereGo = null, blockGo = null;
            RenderTexture rt = null; Texture2D read = null; Mesh mesh = null, blockMesh = null; Material mStock = null, mOurs = null, mBlock = null;
            var buffers = new List<ComputeBuffer>(); var blockBuffers = new List<ComputeBuffer>(); var savedG = new Dictionary<string, float>(); var jobKw = new List<string>(); // keywords a job turned on ("Kw=VAMPERF_SPEC2")
            StreamWriter w = null, we = null;
            int steps = 0;
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var patches = new List<Patch>();
            Vector3 fwd = Vector3.forward, up = Vector3.up, right = Vector3.right, eyes = Vector3.zero, chestPos = Vector3.zero;
            try
            {
                Directory.CreateDirectory(outDir);
                var bones = man.GetComponentInChildren<DAZCharacterSelector>(true).rootBones;
                Transform head = bones.GetDAZBone("head").transform;
                chestPos = bones.GetDAZBone("chest").transform.position;
                eyes = (bones.GetDAZBone("lEye").transform.position + bones.GetDAZBone("rEye").transform.position) * 0.5f;
                fwd = eyes - head.position; fwd.y = 0f; fwd.Normalize();
                right = Vector3.Cross(Vector3.up, fwd).normalized;
                rt = new RenderTexture(Size, Size, 24, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
                read = new Texture2D(Size, Size, TextureFormat.RGBAFloat, false, true);

                // UV pick camera: like the VR eye (sees the Persons), narrow view
                pickGo = new GameObject("VamPerfAnglePickCam");
                var pc = pickGo.AddComponent<Camera>();
                Camera eye = null;
                foreach (var c in Camera.allCameras) if (c.enabled && c.stereoTargetEye != StereoTargetEyeMask.None) { eye = c; break; }
                if (eye == null) eye = Camera.main;
                if (eye != null) pc.CopyFrom(eye);
                pc.stereoTargetEye = StereoTargetEyeMask.None; pc.fieldOfView = 20f; pc.nearClipPlane = 0.02f; pc.enabled = false;
                pc.clearFlags = CameraClearFlags.SolidColor; pc.backgroundColor = Color.clear; pc.allowHDR = false; pc.allowMSAA = false;
                pc.targetTexture = rt;
            }
            catch (Exception e) { log.LogError("angle calibrate setup failed: " + e); }

            // 1) pick the patches on the real face: our shader's UV probe (debug 7) at the centre pixel
            if (FixedUvs != null)
            {
                for (int i = 0; i < FixedUvs.Length; i++)
                {
                    patches.Add(new Patch { Name = "uv" + i, Uv = FixedUvs[i], UvPerMm = FixedUvPerMm, Ok = true });
                    log.LogInfo(string.Format(inv, "angle calibrate: uv{0} = item texture point ({1:F4},{2:F4}), {3:F5} uv/mm", i, FixedUvs[i].x, FixedUvs[i].y, FixedUvPerMm));
                }
            }
            else if (pickGo != null)
            {
                var pc = pickGo.GetComponent<Camera>();
                Vector3 side = (fwd * Mathf.Cos(25f * Mathf.Deg2Rad) + right * Mathf.Sin(25f * Mathf.Deg2Rad)).normalized;
                var picks = new[] {
                    new KeyValuePair<string, Vector3[]>("forehead", new[] { eyes + up * 0.045f, fwd }),
                    new KeyValuePair<string, Vector3[]>("nose", new[] { eyes - up * 0.005f, fwd }),
                    new KeyValuePair<string, Vector3[]>("cheek", new[] { eyes - up * 0.035f + right * 0.035f, side }) };
                foreach (var pk in picks)
                {
                    Vector3 aim = pk.Value[0], dir = pk.Value[1];
                    Vector3 camPos = aim + dir * 0.35f;
                    pickGo.transform.SetPositionAndRotation(camPos, Quaternion.LookRotation(-dir, Vector3.up));
                    Shader.SetGlobalFloat("_VamPerfSkinDebug", 7f);
                    yield return new WaitForEndOfFrame(); // after VaM queued this frame's skin DrawMesh calls
                    Color[] px = null;
                    try { px = RenderRead(pc, rt, read); }
                    finally { Shader.SetGlobalFloat("_VamPerfSkinDebug", 0f); }
                    var p = new Patch { Name = pk.Key };
                    int cx = Size / 2, cy = Size / 2;
                    if (!IsSkin(px, cx, cy)) // nearest skin pixel within 12 px
                        for (int r = 1; r <= 12 && !IsSkin(px, cx, cy); r++)
                            for (int dy = -r; dy <= r; dy++) for (int dx = -r; dx <= r; dx++)
                                if (IsSkin(px, Size / 2 + dx, Size / 2 + dy) && !IsSkin(px, cx, cy)) { cx = Size / 2 + dx; cy = Size / 2 + dy; }
                    if (IsSkin(px, cx, cy) && IsSkin(px, cx - 8, cy) && IsSkin(px, cx + 8, cy))
                    {
                        var c0 = px[cy * Size + cx]; var a = px[cy * Size + cx - 8]; var b = px[cy * Size + cx + 8];
                        float uvPerPx = new Vector2(b.r - a.r, b.g - a.g).magnitude / 16f;
                        float dist = 0.35f; RaycastHit hit;
                        if (Physics.Raycast(camPos, -dir, out hit, 0.6f, ~0, QueryTriggerInteraction.Ignore)) dist = hit.distance;
                        float mmPerPx = dist * 2f * Mathf.Tan(10f * Mathf.Deg2Rad) / Size * 1000f;
                        p.Uv = new Vector2(c0.r, c0.g); p.UvPerMm = uvPerPx / mmPerPx; p.Ok = p.UvPerMm > 0f;
                        log.LogInfo(string.Format(inv, "angle calibrate: {0} uv ({1:F4},{2:F4}) at pixel ({3},{4}), {5:F5} uv/mm (hit {6:F3} m)",
                            p.Name, p.Uv.x, p.Uv.y, cx, cy, p.UvPerMm, dist));
                    }
                    else log.LogWarning("angle calibrate: " + p.Name + ": no skin of ours at the centre of the pick view");
                    try { SavePng(px, Path.Combine(outDir, "skinang_" + stamp + "_pick_" + p.Name + ".png"), 0, true); } catch { }
                    if (p.Ok) patches.Add(p);
                }
            }

            // 2) the test sphere: own layer, own camera, own light; materials = copies of the man's Face material
            try
            {
                if (patches.Count > 0)
                {
                    int layer = 31;
                    for (int l = 31; l >= 8; l--) if (string.IsNullOrEmpty(LayerMask.LayerToName(l))) { layer = l; break; }
                    Vector3 center = chestPos + Vector3.up * 1.5f;
                    camGo = new GameObject("VamPerfAngleCam");
                    var cam = camGo.AddComponent<Camera>();
                    cam.enabled = false; cam.stereoTargetEye = StereoTargetEyeMask.None; cam.renderingPath = RenderingPath.Forward;
                    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.clear; cam.cullingMask = 1 << layer;
                    cam.allowHDR = false; cam.allowMSAA = false; cam.nearClipPlane = 0.05f; cam.farClipPlane = 5f;
                    cam.fieldOfView = 2f * Mathf.Asin(SphereR / CamDist) * Mathf.Rad2Deg / 0.85f; // sphere ~85% of the view
                    cam.targetTexture = rt;
                    camGo.transform.SetPositionAndRotation(center + fwd * CamDist, Quaternion.LookRotation(-fwd, Vector3.up));

                    lightGo = new GameObject("VamPerfAngleLight");
                    var L = lightGo.AddComponent<Light>();
                    L.type = LightType.Point; L.shadows = LightShadows.None; L.renderMode = LightRenderMode.ForcePixel;
                    L.color = Color.white; L.intensity = 1f; L.range = LightRange; L.enabled = false;

                    mStock = new Material(face); mStock.shader = stockShader; mStock.shaderKeywords = (stockKeywords ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    mOurs = new Material(face); mOurs.shader = ours;

                    sphereGo = new GameObject("VamPerfAngleSphere");
                    sphereGo.layer = layer;
                    sphereGo.AddComponent<MeshFilter>();
                    var mr = sphereGo.AddComponent<MeshRenderer>();
                    mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; mr.receiveShadows = false;
                    mr.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off; mr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;

                    w = new StreamWriter(Path.Combine(outDir, "skinang_" + stamp + ".csv"), false);
                    if (EnvDump)
                    {
                        we = new StreamWriter(Path.Combine(outDir, "skinang_" + stamp + "_env.csv"), false);
                        we.WriteLine("patch,px,py,Nx,Ny,Nz,Vx,Vy,Vz,sR,sG,sB,oR,oG,oB,aR,aG,aB,spR,spG,spB,gloss");
                        var gl = new StringBuilder("angle calibrate env globals:");
                        for (int k = 0; k < 9; k++) { var v = Shader.GetGlobalVector("_SH" + k); gl.AppendFormat(inv, " _SH{0}=({1:G5},{2:G5},{3:G5})", k, v.x, v.y, v.z); }
                        var ex = Shader.GetGlobalVector("_ExposureIBL"); var uo = Shader.GetGlobalVector("_UniformOcclusion"); var sm = Shader.GetGlobalMatrix("_SkyMatrix");
                        gl.AppendFormat(inv, " _ExposureIBL=({0:G4},{1:G4},{2:G4},{3:G4}) _UniformOcclusion=({4:G4},{5:G4}) _SkyMatrix rows ({6:F3},{7:F3},{8:F3}) ({9:F3},{10:F3},{11:F3}) ({12:F3},{13:F3},{14:F3})", ex.x, ex.y, ex.z, ex.w, uo.x, uo.y, sm.m00, sm.m01, sm.m02, sm.m10, sm.m11, sm.m12, sm.m20, sm.m21, sm.m22);
                        log.LogInfo(gl.ToString());
                    }
                    w.WriteLine("patch,alpha,px,py,NL,NV,NH,VH,att,sR,sG,sB,oR,oG,oB,tR,tG,tB,dR,dG,dB,aR,aG,aB,spR,spG,spB,gloss,rough,curv,e");
                    w.Flush();
                    WriteMeta(Path.Combine(outDir, "skinang_" + stamp + "_meta.txt"), face, stockShader, stockKeywords, patches, center, camGo.transform.position, cam.fieldOfView, layer, log);
                    log.LogInfo("angle calibrate: sphere at " + center.ToString("F3") + " layer " + layer + ", " + patches.Count + " patches -> skinang_" + stamp + ".csv");
                }
            }
            catch (Exception e) { log.LogError("angle calibrate sphere setup failed: " + e); w = null; }

            if (w != null)
            {
                var cam = camGo.GetComponent<Camera>();
                var L = lightGo.GetComponent<Light>();
                var mr = sphereGo.GetComponent<MeshRenderer>();
                var mf = sphereGo.GetComponent<MeshFilter>();
                Vector3 center = cam.transform.position - fwd * CamDist, camPos = cam.transform.position;
                Vector3 cRight = cam.transform.right, cUp = cam.transform.up;
                // per pixel geometry of the analytic sphere (pixel centre rays)
                var hitN = new Vector3[Size * Size]; var hitP = new Vector3[Size * Size]; var isHit = new bool[Size * Size];
                for (int y = 0; y < Size; y++)
                    for (int x = 0; x < Size; x++)
                    {
                        var ray = cam.ViewportPointToRay(new Vector3((x + 0.5f) / Size, (y + 0.5f) / Size, 0f));
                        Vector3 oc = ray.origin - center; float b = Vector3.Dot(oc, ray.direction), cc = oc.sqrMagnitude - SphereR * SphereR, disc = b * b - cc;
                        if (disc <= 0f) continue;
                        Vector3 P = ray.origin + ray.direction * (-b - Mathf.Sqrt(disc));
                        int i = y * Size + x; hitP[i] = P; hitN[i] = (P - center) / SphereR; isHit[i] = true;
                    }

                // jobs: each patch with VaM's own slider values, then the first patch with single sliders changed (on our
                // material COPIES only) to fit VaM's slider laws (Scene A: _Fresnel 0, gloss map ~uniform 0.18)
                var jobs = new List<Job>();
                // Test.CalibrateShadowSets (v0.3, point-light bias in a second scene): only these shadow jobs, '/' between them
                bool own = !string.IsNullOrEmpty(ShadowSetsOverride);
                var shadowSets = own ? ShadowSetsOverride.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries) : FixedUvs != null ? new string[0] : ShadowSets;
                bool ownSliders = !own && !string.IsNullOrEmpty(SliderSetsOverride);
                if (ownSliders) shadowSets = new string[0];
                if (EnvDump)
                {
                    foreach (var pt in patches) jobs.Add(new Job { P = pt, Label = pt.Name, Set = "", Alphas = new float[0], Stride = Stride });
                    foreach (var set in EnvSets) jobs.Add(new Job { P = patches[0], Label = patches[0].Name + ":" + set, Set = set, Alphas = new float[0], Stride = Stride });
                    shadowSets = new string[0];
                }
                else if (!own)
                {
                    foreach (var pt in patches) jobs.Add(new Job { P = pt, Label = pt.Name, Set = "", Alphas = Alphas, Stride = Stride });
                    foreach (var set in ownSliders ? SliderSetsOverride.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries) : SliderSets)
                        jobs.Add(new Job { P = patches[0], Label = patches[0].Name + ":" + set, Set = set, Alphas = SliderAlphas, Stride = SliderStride });
                }
                foreach (var set in shadowSets)
                    jobs.Add(new Job { P = patches[0], Label = patches[0].Name + ":" + set, Set = set, Stride = Stride,
                        Alphas = Opt(set, "Shadow") == "self" ? new[] { 40f, 100f, 140f } : new[] { 40f } });
                Patch built = null;
                foreach (var job in jobs)
                {
                    var p = job.P;
                    Color[] albedo = null, spec = null, gloss = null, offS = null, offO = null, offT = null, offD = null;
                    bool ok = true;
                    string shadowMode = Opt(job.Set, "Shadow");
                    Vector3 blockC = Vector3.zero; bool blocker = shadowMode != null && (shadowMode.StartsWith("full") || shadowMode.StartsWith("half"));
                    try
                    {
                        // job setup: our globals (G.X), light type/shadows, sphere shadows, blocker
                        foreach (var kv in savedG) Shader.SetGlobalFloat(kv.Key, kv.Value);
                        foreach (string k in jobKw) Shader.DisableKeyword(k);
                        jobKw.Clear();
                        foreach (var kv in job.Set.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var gp = kv.Split('=');
                            if (gp.Length == 2 && gp[0] == "Kw") { Shader.EnableKeyword(gp[1]); jobKw.Add(gp[1]); continue; }
                            if (gp.Length != 2 || !gp[0].StartsWith("G.")) continue;
                            string gn = "_VamPerf" + gp[0].Substring(2);
                            if (!savedG.ContainsKey(gn)) savedG[gn] = Shader.GetGlobalFloat(gn);
                            Shader.SetGlobalFloat(gn, float.Parse(gp[1], inv));
                        }
                        L.type = shadowMode != null && !shadowMode.EndsWith("point") ? LightType.Spot : LightType.Point; L.spotAngle = Opt(job.Set, "SpotAngle") != null ? float.Parse(Opt(job.Set, "SpotAngle"), inv) : 30f;
                        L.shadowBias = Opt(job.Set, "Bias") != null ? float.Parse(Opt(job.Set, "Bias"), inv) : 0.05f; L.shadowNormalBias = Opt(job.Set, "Bias") != null ? 0.1f : 0.4f;
                        L.shadowCustomResolution = Opt(job.Set, "Res") != null ? int.Parse(Opt(job.Set, "Res")) : -1;
                        L.shadows = shadowMode != null ? LightShadows.Hard : LightShadows.None;
                        L.shadowStrength = Opt(job.Set, "Strength") != null ? float.Parse(Opt(job.Set, "Strength"), inv) : 1f;
                        L.shadowResolution = UnityEngine.Rendering.LightShadowResolution.VeryHigh;
                        L.range = shadowMode != null ? 6f : LightRange; // Unity scales the shadow depth bias with range: 100 m hid the sphere's own shadow
                        L.intensity = 1f; L.color = Color.white; L.shadowNearPlane = 0.2f; L.renderMode = LightRenderMode.ForcePixel; L.cookie = null;
                        if (Opt(job.Set, "Range") != null) L.range = float.Parse(Opt(job.Set, "Range"), inv);
                        if (Opt(job.Set, "Intensity") != null) L.intensity = float.Parse(Opt(job.Set, "Intensity"), inv);
                        string cs = Opt(job.Set, "CloneSpot"), cp = Opt(job.Set, "ClonePoint");
                        var clone = cs != null && int.Parse(cs) < spots.Count ? spots[int.Parse(cs)] : cp != null && int.Parse(cp) < points.Count ? points[int.Parse(cp)] : null;
                        if (clone != null)
                        {
                            L.type = clone.Type; L.spotAngle = clone.SpotAngle; L.range = clone.Range; L.intensity = clone.Intensity; L.color = clone.Color;
                            L.shadows = clone.Shadows; L.shadowStrength = clone.Strength; L.shadowBias = clone.Bias; L.shadowNormalBias = clone.NormalBias;
                            L.shadowNearPlane = clone.Near; L.shadowResolution = clone.Res; L.shadowCustomResolution = clone.CustomRes; L.renderMode = clone.Mode;
                            L.cookie = clone.Cookie; L.cookieSize = clone.CookieSize;
                            // a clone with one setting changed (bias series on another scene's light)
                            if (Opt(job.Set, "CloneBias") != null) L.shadowBias = float.Parse(Opt(job.Set, "CloneBias"), inv);
                            if (Opt(job.Set, "CloneNormalBias") != null) L.shadowNormalBias = float.Parse(Opt(job.Set, "CloneNormalBias"), inv);
                            if (Opt(job.Set, "CloneRange") != null) L.range = float.Parse(Opt(job.Set, "CloneRange"), inv);
                            log.LogInfo("angle calibrate: " + job.Label + " uses a clone of " + clone + string.Format(inv, " -> bias {0:F3} normalBias {1:F3} range {2:F1}", L.shadowBias, L.shadowNormalBias, L.range));
                        }
                        else if ((cs ?? cp) != null) log.LogWarning("angle calibrate: " + job.Label + ": no such scene light");
                        mr.receiveShadows = shadowMode != null;
                        mr.shadowCastingMode = shadowMode != null ? UnityEngine.Rendering.ShadowCastingMode.On : UnityEngine.Rendering.ShadowCastingMode.Off;
                        if (blockGo != null) blockGo.SetActive(false);
                        if (blocker)
                        {
                            // a sphere of our own shader, shadow only, between the light (job's first alpha) and the test sphere
                            Vector3 lp = center + Quaternion.AngleAxis(job.Alphas[0], Vector3.up) * fwd * JobLightDist(job), toS = (center - lp).normalized;
                            Vector3 side = Vector3.ProjectOnPlane(Vector3.up, toS).normalized;
                            float blockFrom = Opt(job.Set, "BlockFrom") != null ? float.Parse(Opt(job.Set, "BlockFrom"), inv) : BlockerFromLight * JobLightDist(job) / LightDist;
                            blockC = lp + toS * blockFrom + (shadowMode.StartsWith("half") ? side * BlockerR : Vector3.zero);
                            foreach (var cb in blockBuffers) cb.Release();
                            blockBuffers.Clear();
                            if (blockMesh != null) UnityEngine.Object.Destroy(blockMesh);
                            blockMesh = BuildSphere(blockC, BlockerR, cRight, cUp, fwd, Vector2.zero, 0f, blockBuffers);
                            if (blockGo == null)
                            {
                                blockGo = new GameObject("VamPerfAngleBlocker");
                                blockGo.layer = sphereGo.layer;
                                blockGo.AddComponent<MeshFilter>();
                                var br = blockGo.AddComponent<MeshRenderer>();
                                br.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly; br.receiveShadows = false;
                                br.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off; br.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
                                mBlock = new Material(mOurs);
                                br.sharedMaterial = mBlock;
                            }
                            blockGo.GetComponent<MeshFilter>().sharedMesh = blockMesh;
                            mBlock.SetBuffer("verts", blockBuffers[0]); mBlock.SetBuffer("normals", blockBuffers[1]); mBlock.SetBuffer("tangents", blockBuffers[2]);
                            blockGo.SetActive(true);
                        }
                        if (built != p)
                        {
                            if (mesh != null) UnityEngine.Object.Destroy(mesh);
                            foreach (var cb in buffers) cb.Release();
                            buffers.Clear();
                            mesh = BuildSphere(center, SphereR, cRight, cUp, fwd, p.Uv, PatchRadiusMm * p.UvPerMm, buffers);
                            mf.sharedMesh = mesh;
                            built = p;
                        }
                        // v0.8 job option Detail=weight;tiling: VaM's GlossNMDetailCull on the stock copy, the face's own normal map as
                        // the detail map on both copies (checks our detail-normal formula against VaM's shader)
                        string det = Opt(job.Set, "Detail");
                        Shader detailShader = det != null ? Shader.Find("Custom/Subsurface/GlossNMDetailCullComputeBuff") : null;
                        if (det != null && detailShader == null) log.LogWarning("angle calibrate: VaM's GlossNMDetailCullComputeBuff not found, job " + job.Label + " runs on the plain shader");
                        mStock.shader = detailShader ?? stockShader;
                        foreach (var m in new[] { mStock, mOurs })
                        {
                            m.SetBuffer("verts", buffers[0]); m.SetBuffer("normals", buffers[1]); m.SetBuffer("tangents", buffers[2]);
                            ResetSliders(face, m); ApplySliders(job.Set, m);
                            if (m.HasProperty("_DetailWeight")) m.SetFloat("_DetailWeight", 0f);
                            if (det != null && m.HasProperty("_DetailMap"))
                            {
                                var dv = det.Split(';');
                                float tile = dv.Length > 1 ? float.Parse(dv[1], inv) : 1f;
                                m.SetTexture("_DetailMap", face.GetTexture("_BumpMap"));
                                m.SetTextureScale("_DetailMap", new Vector2(tile, tile)); m.SetTextureOffset("_DetailMap", Vector2.zero);
                                m.SetFloat("_DetailWeight", float.Parse(dv[0], inv));
                            }
                        }
                        L.enabled = false;
                        mr.sharedMaterial = mOurs;
                        albedo = Probe(cam, rt, read, 8f); spec = Probe(cam, rt, read, 9f); gloss = Probe(cam, rt, read, 10f);
                        mr.sharedMaterial = mStock; offS = RenderRead(cam, rt, read);
                        mr.sharedMaterial = mOurs; offO = RenderRead(cam, rt, read);
                        Shader.SetGlobalFloat("_VamPerfTranslucency", 0f); offT = RenderRead(cam, rt, read);
                        Shader.SetGlobalFloat("_VamPerfSpecScale", 0f); offD = RenderRead(cam, rt, read);
                    }
                    catch (Exception e) { log.LogError("angle calibrate " + job.Label + ": " + e); ok = false; }
                    finally { Shader.SetGlobalFloat("_VamPerfSpecScale", specScale); Shader.SetGlobalFloat("_VamPerfTranslucency", trans); }
                    if (!ok) continue;
                    try { LogProbe(job.Label, albedo, spec, gloss, isHit, log); } catch (Exception e) { log.LogError("angle calibrate probe log " + job.Label + ": " + e.Message); }
                    if (EnvDump && we != null)
                    {
                        var sbe = new StringBuilder();
                        for (int y = job.Stride / 2; y < Size; y += job.Stride)
                            for (int x = job.Stride / 2; x < Size; x += job.Stride)
                            {
                                int i = y * Size + x;
                                if (!isHit[i]) continue;
                                Vector3 N = hitN[i], V = (camPos - hitP[i]).normalized;
                                if (Vector3.Dot(N, V) < 0.1f) continue;
                                sbe.AppendFormat(inv, "{0},{1},{2},{3:F4},{4:F4},{5:F4},{6:F4},{7:F4},{8:F4},{9:G5},{10:G5},{11:G5},{12:G5},{13:G5},{14:G5},{15:G5},{16:G5},{17:G5},{18:G5},{19:G5},{20:G5},{21:F4}\n",
                                    job.Label, x, y, N.x, N.y, N.z, V.x, V.y, V.z, offS[i].r, offS[i].g, offS[i].b, offO[i].r, offO[i].g, offO[i].b,
                                    albedo[i].r, albedo[i].g, albedo[i].b, spec[i].r, spec[i].g, spec[i].b, gloss[i].r);
                            }
                        try { we.Write(sbe.ToString()); we.Flush(); } catch (Exception e) { log.LogError("angle calibrate env csv " + job.Label + ": " + e.Message); } // never skip the restore
                    }
                    yield return null;

                    foreach (float alpha in job.Alphas)
                    {
                        Color[] s = null, o = null, t = null, d = null;
                        Vector3 lightPos = center + Quaternion.AngleAxis(alpha, Vector3.up) * fwd * JobLightDist(job);
                        try
                        {
                            L.transform.position = lightPos; L.transform.rotation = Quaternion.LookRotation(center - lightPos, Vector3.up); L.enabled = true;
                            mr.sharedMaterial = mStock; s = RenderRead(cam, rt, read);
                            mr.sharedMaterial = mOurs; o = RenderRead(cam, rt, read);
                            Shader.SetGlobalFloat("_VamPerfTranslucency", 0f); t = RenderRead(cam, rt, read);
                            Shader.SetGlobalFloat("_VamPerfSpecScale", 0f); d = RenderRead(cam, rt, read);
                            Shader.SetGlobalFloat("_VamPerfSpecScale", specScale); Shader.SetGlobalFloat("_VamPerfTranslucency", trans);
                            if (alpha == 60f && job == jobs[0]) CheckGeometry(cam, rt, read, hitN, hitP, isHit, lightPos, log);
                            if ((alpha == 40f || alpha == 120f) && job.Set.Length == 0 || shadowMode != null && (alpha == 40f || alpha == 140f))
                            {
                                string tag = job.Label.Replace(":", "_").Replace("=", "").Replace("+", "_").Replace(";", "-");
                                SavePng(Sub(s, offS), Path.Combine(outDir, "skinang_" + stamp + "_" + tag + "_a" + alpha + "_stock.png"), 1f, false);
                                SavePng(Sub(t, offT), Path.Combine(outDir, "skinang_" + stamp + "_" + tag + "_a" + alpha + "_ours.png"), 1f, false);
                            }
                            var sb = new StringBuilder();
                            for (int y = job.Stride / 2; y < Size; y += job.Stride)
                                for (int x = job.Stride / 2; x < Size; x += job.Stride)
                                {
                                    int i = y * Size + x;
                                    if (!isHit[i]) continue;
                                    Vector3 N = hitN[i], P = hitP[i], V = (camPos - P).normalized, Lv = lightPos - P;
                                    float dl = Lv.magnitude; Lv /= dl;
                                    float nv = Vector3.Dot(N, V);
                                    if (nv < 0.1f) continue; // keep off the silhouette
                                    Vector3 H = (Lv + V).normalized;
                                    float xr = dl / L.range, att = 1f / (1f + 25f * xr * xr);
                                    sb.AppendFormat(inv, "{0},{1},{2},{3},{4:F4},{5:F4},{6:F4},{7:F4},{8:F4}", job.Label, alpha, x, y, Vector3.Dot(N, Lv), nv, Vector3.Dot(N, H), Vector3.Dot(V, H), att);
                                    Add(sb, s[i], offS[i]); Add(sb, o[i], offO[i]); Add(sb, t[i], offT[i]); Add(sb, d[i], offD[i]);
                                    // e = signed distance (mm, on the receiver) of the pixel's light ray from the blocker's shadow edge: < 0 blocked
                                    float e = 999f;
                                    if (blocker)
                                    {
                                        float tq = Mathf.Clamp(Vector3.Dot(blockC - P, Lv), 0f, dl);
                                        Vector3 Q = P + Lv * tq;
                                        e = ((blockC - Q).magnitude - BlockerR) * dl / Mathf.Max(dl - tq, 1e-3f) * 1000f;
                                    }
                                    sb.AppendFormat(inv, ",{0:G5},{1:G5},{2:G5},{3:G5},{4:G5},{5:G5},{6:F4},{7:F4},{8:F4},{9:F2}\n",
                                        albedo[i].r, albedo[i].g, albedo[i].b, spec[i].r, spec[i].g, spec[i].b, gloss[i].r, gloss[i].g, gloss[i].b, e);
                                }
                            w.Write(sb.ToString());
                            w.Flush(); // saved after every step
                            steps++;
                        }
                        catch (Exception e) { log.LogError("angle calibrate " + job.Label + " alpha " + alpha + ": " + e); }
                        finally { Shader.SetGlobalFloat("_VamPerfSpecScale", specScale); Shader.SetGlobalFloat("_VamPerfTranslucency", trans); }
                        yield return null;

                        // grain test (stock): shadow factor = with blocker / without, frame 1, frame 2 one second later, frame 3
                        // with the camera moved one pixel right -> temporal / screen-fixed / surface-fixed grain
                        if (Opt(job.Set, "Noise") != null && alpha == 40f && blockGo != null)
                        {
                            var mats = new[] { mStock, mOurs };
                            var g1 = new Color[2][]; var gr1 = new Color[2][]; var g2 = new Color[2][]; var g3 = new Color[2][]; var gr3 = new Color[2][];
                            Vector3 camHome = cam.transform.position;
                            try
                            {
                                for (int m = 0; m < 2; m++)
                                {
                                    mr.sharedMaterial = mats[m];
                                    g1[m] = RenderRead(cam, rt, read); blockGo.SetActive(false); gr1[m] = RenderRead(cam, rt, read); blockGo.SetActive(true);
                                }
                            }
                            catch (Exception e) { log.LogError("grain test: " + e); }
                            yield return new WaitForSecondsRealtime(1f);
                            try
                            {
                                for (int m = 0; m < 2; m++) { mr.sharedMaterial = mats[m]; g2[m] = RenderRead(cam, rt, read); }
                                cam.transform.position = camHome + cam.transform.right * (2f * CamDist * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) / Size);
                                for (int m = 0; m < 2; m++)
                                {
                                    mr.sharedMaterial = mats[m];
                                    g3[m] = RenderRead(cam, rt, read); blockGo.SetActive(false); gr3[m] = RenderRead(cam, rt, read); blockGo.SetActive(true);
                                }
                                for (int m = 0; m < 2; m++)
                                    if (g1[m] != null) log.LogInfo("angle calibrate: grain test (" + (m == 0 ? "stock" : "ours") + ", spot 1024, penumbra): " + GrainStats(g1[m], gr1[m], g2[m], g3[m], gr3[m]));
                                SavePng(g1[0], Path.Combine(outDir, "skinang_" + stamp + "_grain_stock.png"), 1f, false);
                                SavePng(g1[1], Path.Combine(outDir, "skinang_" + stamp + "_grain_ours.png"), 1f, false);
                            }
                            catch (Exception e) { log.LogError("grain test: " + e); }
                            finally { cam.transform.position = camHome; mr.sharedMaterial = mOurs; }
                        }
                    }
                }
            }

            // restore everything
            try
            {
                Shader.SetGlobalFloat("_VamPerfSkinDebug", 0f); Shader.SetGlobalFloat("_VamPerfSpecScale", specScale); Shader.SetGlobalFloat("_VamPerfTranslucency", trans);
                Shader.DisableKeyword("VAMPERF_PROBE");
                if (w != null) w.Close();
                if (we != null) we.Close();
                foreach (var go in new[] { pickGo, camGo, lightGo, sphereGo, blockGo }) if (go != null) UnityEngine.Object.Destroy(go);
                foreach (var kv in savedG) Shader.SetGlobalFloat(kv.Key, kv.Value);
                foreach (string k in jobKw) Shader.DisableKeyword(k);
                foreach (var cb in blockBuffers) cb.Release();
                if (blockMesh != null) UnityEngine.Object.Destroy(blockMesh);
                if (mBlock != null) UnityEngine.Object.Destroy(mBlock);
                foreach (var cb in buffers) cb.Release();
                if (mesh != null) UnityEngine.Object.Destroy(mesh);
                if (mStock != null) UnityEngine.Object.Destroy(mStock);
                if (mOurs != null) UnityEngine.Object.Destroy(mOurs);
                if (rt != null) { rt.Release(); UnityEngine.Object.Destroy(rt); }
                if (read != null) UnityEngine.Object.Destroy(read);
            }
            catch (Exception e) { log.LogError("angle calibrate cleanup: " + e.Message); }
            int okLights = 0;
            for (int i = 0; i < lightJs.Count; i++)
            {
                lightJs[i].GetBoolJSONParam("on").val = lightOn[i];
                if (lightJs[i].GetBoolJSONParam("on").val == lightOn[i]) okLights++;
            }
            foreach (var a in hidden) a.SetOn(true);
            log.LogInfo("angle calibrate: " + steps + " steps written; restored " + okLights + " of " + lightJs.Count + " lights, " + hidden.Count +
                " Persons shown again; globals SpecScale " + Shader.GetGlobalFloat("_VamPerfSpecScale") + " Translucency " + Shader.GetGlobalFloat("_VamPerfTranslucency") +
                " Debug " + Shader.GetGlobalFloat("_VamPerfSkinDebug"));
        }

        // shadow factor f = with / without blocker (G) in the penumbra (0.1 < f1 < 0.9), high-passed (minus its 5x5 mean);
        // correlations of the grain: frame1 vs frame2 (same pixel: 1 = not temporal), frame1 vs frame3 at the same pixel
        // (screen-fixed) and shifted by the 1-pixel camera move (fixed on the surface)
        private static string GrainStats(Color[] n1, Color[] r1, Color[] n2, Color[] n3, Color[] r3)
        {
            Func<Color[], Color[], float[]> factor = (n, r) => { var f = new float[n.Length]; for (int i = 0; i < n.Length; i++) f[i] = r[i].g > 0.02f ? n[i].g / r[i].g : float.NaN; return f; };
            float[] f1 = factor(n1, r1), f2 = factor(n2, r1), f3 = factor(n3, r3);
            Func<float[], int, int, float> hp = (f, x, y) =>
            {
                double s = 0; int m = 0;
                for (int dy = -2; dy <= 2; dy++) for (int dx = -2; dx <= 2; dx++)
                {
                    int xx = x + dx, yy = y + dy; if (xx < 0 || yy < 0 || xx >= Size || yy >= Size) continue;
                    float v = f[yy * Size + xx]; if (float.IsNaN(v)) continue; s += v; m++;
                }
                float c = f[y * Size + x];
                return m > 10 && !float.IsNaN(c) ? c - (float)(s / m) : float.NaN;
            };
            var acc = new double[4, 5]; // pairs: (1,2), (1,3 same), (1,3 shift -1), (1,3 shift +1); sums a, b, aa, bb, ab
            int n = 0; double rms = 0;
            for (int y = 3; y < Size - 3; y++)
                for (int x = 3; x < Size - 3; x++)
                {
                    float v1 = f1[y * Size + x];
                    if (float.IsNaN(v1) || v1 < 0.1f || v1 > 0.9f) continue;
                    float a = hp(f1, x, y);
                    float[] bs = { hp(f2, x, y), hp(f3, x, y), hp(f3, x - 1, y), hp(f3, x + 1, y) };
                    if (float.IsNaN(a)) continue;
                    bool ok = true; foreach (var b in bs) if (float.IsNaN(b)) ok = false;
                    if (!ok) continue;
                    for (int k = 0; k < 4; k++) { acc[k, 0] += a; acc[k, 1] += bs[k]; acc[k, 2] += a * a; acc[k, 3] += bs[k] * bs[k]; acc[k, 4] += a * bs[k]; }
                    rms += a * a; n++;
                }
            if (n < 20) return "too few penumbra pixels (" + n + ")";
            Func<int, double> corr = k =>
            {
                double ma = acc[k, 0] / n, mb = acc[k, 1] / n;
                return (acc[k, 4] / n - ma * mb) / Math.Sqrt(Math.Max(acc[k, 2] / n - ma * ma, 1e-12) * Math.Max(acc[k, 3] / n - mb * mb, 1e-12));
            };
            return string.Format(CultureInfo.InvariantCulture, "{0} px, grain RMS {1:F4}; corr frame1/frame2 (1 s later, same view) {2:F3}; frame1/frame3 (camera 1 px right) same pixel {3:F3}, shifted -1 px {4:F3}, +1 px {5:F3}",
                n, Math.Sqrt(rms / n), corr(0), corr(1), corr(2), corr(3));
        }

        private static bool IsSkin(Color[] px, int x, int y)
        {
            if (x < 0 || y < 0 || x >= Size || y >= Size) return false;
            var c = px[y * Size + x];
            return Mathf.Abs(c.b + 1f) < 0.01f && c.r >= 0f && c.r <= 1f && c.g >= 0f && c.g <= 1f;
        }

        private static void Add(StringBuilder sb, Color on, Color off)
        {
            sb.AppendFormat(CultureInfo.InvariantCulture, ",{0:G5},{1:G5},{2:G5}", on.r - off.r, on.g - off.g, on.b - off.b);
        }

        private static Color[] Sub(Color[] a, Color[] b)
        {
            var r = new Color[a.Length];
            for (int i = 0; i < a.Length; i++) r[i] = new Color(a[i].r - b[i].r, a[i].g - b[i].g, a[i].b - b[i].b, 1f);
            return r;
        }

        internal static Color[] RenderRead(Camera cam, RenderTexture rt, Texture2D read)
        {
            cam.Render();
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            read.ReadPixels(new Rect(0, 0, Size, Size), 0, 0, false);
            read.Apply(false);
            RenderTexture.active = prev;
            return read.GetPixels();
        }

        private static Color[] Probe(Camera cam, RenderTexture rt, Texture2D read, float view)
        {
            Shader.SetGlobalFloat("_VamPerfSkinDebug", view);
            try { return RenderRead(cam, rt, read); }
            finally { Shader.SetGlobalFloat("_VamPerfSkinDebug", 0f); }
        }

        // our shader's N.L x falloff view (debug 6, x0.3) vs the analytic sphere: catches wrong winding/normals
        private static void CheckGeometry(Camera cam, RenderTexture rt, Texture2D read, Vector3[] hitN, Vector3[] hitP, bool[] isHit, Vector3 lightPos, ManualLogSource log)
        {
            var px = Probe(cam, rt, read, 6f);
            double err = 0, ratio = 0; int n = 0;
            for (int i = 0; i < px.Length; i++)
            {
                if (!isHit[i]) continue;
                float nl = Vector3.Dot(hitN[i], (lightPos - hitP[i]).normalized);
                if (nl < 0.3f) continue;
                float meas = px[i].r / 0.3f;
                err += Mathf.Abs(meas - nl); ratio += meas / nl; n++;
            }
            log.LogInfo(string.Format(CultureInfo.InvariantCulture, "angle calibrate: geometry check (ours N.L x falloff vs analytic sphere, {0} px): mean |diff| {1:F4}, falloff {2:F4}",
                n, n > 0 ? err / n : -1, n > 0 ? ratio / n : -1));
        }

        private static void LogProbe(string name, Color[] albedo, Color[] spec, Color[] gloss, bool[] isHit, ManualLogSource log)
        {
            double[] s = new double[9]; int n = 0;
            for (int i = 0; i < isHit.Length; i++)
            {
                if (!isHit[i]) continue;
                s[0] += albedo[i].r; s[1] += albedo[i].g; s[2] += albedo[i].b; s[3] += spec[i].r; s[4] += spec[i].g; s[5] += spec[i].b;
                s[6] += gloss[i].r; s[7] += gloss[i].g; s[8] += gloss[i].b; n++;
            }
            if (n == 0) return;
            for (int k = 0; k < 9; k++) s[k] /= n;
            log.LogInfo(string.Format(CultureInfo.InvariantCulture, "angle calibrate: {0} probes (sphere mean): albedo ({1:F3},{2:F3},{3:F3}) spec ({4:F3},{5:F3},{6:F3}) gloss {7:F3} m {8:F3} curvV {9:F3}",
                name, s[0], s[1], s[2], s[3], s[4], s[5], s[6], s[7], s[8]));
        }

        // UV sphere in world space (identity transform, like VaM's skin draws): positions/normals/tangents both as mesh data
        // and as the StructuredBuffers the ComputeBuff shaders read by vertex id. UV = the picked face point + a planar
        // projection (sphere radius = PatchRadiusMm of skin); tangent along +u (camera right), bitangent +v (camera up).
        private static Mesh BuildSphere(Vector3 c, float R, Vector3 right, Vector3 up, Vector3 toCam, Vector2 uv0, float uvPerR, List<ComputeBuffer> buffers)
        { return BuildSphere(c, R, right, up, toCam, uv0, uvPerR, buffers, 96, 192); }
        internal static Mesh BuildSphere(Vector3 c, float R, Vector3 right, Vector3 up, Vector3 toCam, Vector2 uv0, float uvPerR, List<ComputeBuffer> buffers, int lat, int lon)
        {
            // (lat x lon segments; the tessellation check uses a coarse one)
            int n = (lat + 1) * (lon + 1);
            var pos = new Vector3[n]; var nrm = new Vector3[n]; var tan = new Vector4[n]; var uv = new Vector2[n];
            for (int i = 0; i <= lat; i++)
            {
                float th = Mathf.PI * i / lat;
                for (int j = 0; j <= lon; j++)
                {
                    float ph = 2f * Mathf.PI * j / lon;
                    Vector3 d = up * Mathf.Cos(th) + (right * Mathf.Sin(ph) + toCam * Mathf.Cos(ph)) * Mathf.Sin(th);
                    int k = i * (lon + 1) + j;
                    pos[k] = c + d * R; nrm[k] = d;
                    Vector3 t = right - d * Vector3.Dot(d, right);
                    t = t.sqrMagnitude > 1e-8f ? t.normalized : Vector3.Cross(d, up).normalized;
                    tan[k] = new Vector4(t.x, t.y, t.z, Vector3.Dot(Vector3.Cross(d, t), up) >= 0f ? 1f : -1f);
                    uv[k] = uv0 + new Vector2(Vector3.Dot(d, right), Vector3.Dot(d, up)) * uvPerR;
                }
            }
            var tris = new List<int>(lat * lon * 6);
            for (int i = 0; i < lat; i++)
                for (int j = 0; j < lon; j++)
                {
                    int a = i * (lon + 1) + j, b = a + 1, e = a + lon + 1, f = e + 1;
                    foreach (var tri in new[] { new[] { a, e, b }, new[] { b, e, f } })
                    {
                        Vector3 cr = Vector3.Cross(pos[tri[1]] - pos[tri[0]], pos[tri[2]] - pos[tri[0]]);
                        if (cr.sqrMagnitude < 1e-16f) continue; // pole slivers
                        Vector3 outward = (pos[tri[0]] + pos[tri[1]] + pos[tri[2]]) / 3f - c;
                        if (Vector3.Dot(cr, outward) > 0f) tris.AddRange(tri); else { tris.Add(tri[0]); tris.Add(tri[2]); tris.Add(tri[1]); } // Unity: front = clockwise
                    }
                }
            var mesh = new Mesh();
            mesh.vertices = pos; mesh.normals = nrm; mesh.tangents = tan; mesh.uv = uv; mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            var vb = new ComputeBuffer(n, 12); vb.SetData(pos);
            var nb = new ComputeBuffer(n, 12); nb.SetData(nrm);
            var tb = new ComputeBuffer(n, 16); tb.SetData(tan);
            buffers.Add(vb); buffers.Add(nb); buffers.Add(tb);
            return mesh;
        }

        private static void WriteMeta(string file, Material face, Shader stockShader, string kw, List<Patch> patches, Vector3 center, Vector3 camPos, float fov, int layer, ManualLogSource log)
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine("material = " + face.name + "; stock shader = " + (stockShader != null ? stockShader.name : "?") + "; keywords = " + kw);
            foreach (var n in FloatProps) if (face.HasProperty(n)) sb.AppendLine(string.Format(inv, "{0} = {1:G6}", n, face.GetFloat(n)));
            foreach (var n in ColorProps) if (face.HasProperty(n)) { var c = face.GetColor(n); sb.AppendLine(string.Format(inv, "{0} = ({1:G5},{2:G5},{3:G5},{4:G5})", n, c.r, c.g, c.b, c.a)); }
            foreach (var n in TexProps) if (face.HasProperty(n)) { var t = face.GetTexture(n); sb.AppendLine(n + " = " + (t != null ? t.name + " " + t.width + "x" + t.height : "none")); }
            foreach (var g in new[] { "_VamPerfSpecScale", "_VamPerfTranslucency", "_VamPerfRoughScale", "_VamPerfColorMix", "_VamPerfCurvatureScale" })
                sb.AppendLine(string.Format(inv, "{0} = {1:G6}", g, Shader.GetGlobalFloat(g)));
            sb.AppendLine(string.Format(inv, "sphere center = {0}; R = {1}; camera = {2}; fov = {3:F3}; layer {4}; light: point, intensity 1, range {5}, {6} m from the centre, alpha around world up",
                center.ToString("F4"), SphereR, camPos.ToString("F4"), fov, layer, LightRange, LightDist));
            foreach (var g in new[] { "_VamPerfSkinLUT", "_VamPerfSkinTrans" }) { var t = Shader.GetGlobalTexture(g); sb.AppendLine(g + " bound = " + (t != null ? t.name : "NONE (Unity's grey default!)")); }
            sb.AppendLine("slider jobs on " + (patches.Count > 0 ? patches[0].Name : "-") + " (alpha " + string.Join("/", Array.ConvertAll(SliderAlphas, a => a.ToString(inv))) + "): " + string.Join(" | ", SliderSets));
            sb.AppendLine("shadow jobs (spot 30 deg, hard, sphere casts+receives; blocker R " + BlockerR + " at " + BlockerFromLight + " m from the light): " + string.Join(" | ", ShadowSets));
            foreach (var p in patches) sb.AppendLine(string.Format(inv, "patch {0}: uv ({1:F5},{2:F5}), {3:F6} uv/mm, sphere radius = {4} mm of skin", p.Name, p.Uv.x, p.Uv.y, p.UvPerMm, PatchRadiusMm));
            File.WriteAllText(file, sb.ToString());
            log.LogInfo("angle calibrate meta:\n" + sb);
        }

        // sRGB PNG for a quick look; probe = uv/marker view (pick), else linear colour x exposure
        internal static void SavePng(Color[] px, string file, float exposure, bool probe)
        {
            var o = new Texture2D(Size, Size, TextureFormat.RGB24, false);
            var c32 = new Color32[px.Length];
            for (int i = 0; i < px.Length; i++)
            {
                int x = i % Size, y = i / Size;
                bool mark = (x == Size / 2 || y == Size / 2) && Mathf.Abs(x - Size / 2) + Mathf.Abs(y - Size / 2) < 6;
                Color c = probe ? (Mathf.Abs(px[i].b + 1f) < 0.01f ? new Color(px[i].r, px[i].g, 0.5f) : Color.black)
                                : new Color(Mathf.LinearToGammaSpace(Mathf.Max(0f, px[i].r * exposure)), Mathf.LinearToGammaSpace(Mathf.Max(0f, px[i].g * exposure)), Mathf.LinearToGammaSpace(Mathf.Max(0f, px[i].b * exposure)));
                c32[i] = probe && mark ? new Color32(255, 0, 0, 255) : (Color32)c;
            }
            o.SetPixels32(c32); o.Apply(false);
            File.WriteAllBytes(file, o.EncodeToPNG());
            UnityEngine.Object.Destroy(o);
        }
    }
}
