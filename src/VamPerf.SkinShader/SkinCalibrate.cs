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
    /// Test only (Test.Calibrate): controlled light sweep to fit VaM's skin light falloff.
    /// All scene lights off and the other Persons hidden (runtime only, restored after). One test light, per pixel,
    /// no shadow, at known distances from a fixed patch of the swapped Person's chest skin, 45 degrees off the measuring
    /// camera's axis (keeps the specular highlight out of the patch). Points and spots, 3 intensity/range settings
    /// each; spots also at 0-0.97 of the half cone angle. Per step: VaM's shader, then ours; the mean LINEAR colour of a
    /// 64x64 patch (float render target) goes to skincal_*.csv, flushed after every line.
    /// </summary>
    internal static class SkinCalibrate
    {
        private static readonly float[] Distances = { 0.25f, 0.5f, 0.75f, 1f, 1.5f, 2f, 3f, 4f, 5f };
        private static readonly float[] ConeFractions = { 0.5f, 0.75f, 0.9f, 0.97f };
        private static readonly float[][] Settings = { new[] { 1f, 3f }, new[] { 2f, 6f }, new[] { 1.5f, 10f } }; // intensity, range
        private const float SpotAngle = 60f, ConeDistance = 1.5f;

        public static IEnumerator Run(SkinShaderPlugin plugin, Atom man, string outDir, ManualLogSource log)
        {
            var inv = CultureInfo.InvariantCulture;
            var sc = SuperController.singleton;
            if (man == null || sc == null) { log.LogError("calibrate: no swapped Person"); yield break; }

            // scene lights off, other Persons hidden (restored at the end)
            var lightJs = new List<JSONStorable>(); var lightOn = new List<bool>(); var hidden = new List<Atom>();
            foreach (var a in sc.GetAtoms())
            {
                var js = a.GetStorableByID("Light");
                if (js is AdjustLightV2) { lightJs.Add(js); lightOn.Add(js.GetBoolJSONParam("on").val); js.GetBoolJSONParam("on").val = false; }
                else if (a.type == "Person" && a != man && a.on) { hidden.Add(a); a.SetOn(false); }
            }

            GameObject camGo = null, lightGo = null; RenderTexture rt = null; Texture2D patch = null;
            StreamWriter w = null;
            int steps = 0;
            try
            {
                // geometry: measuring camera 45 cm in front of the chest, patch = where its centre ray hits the body
                var cs = man.GetComponentInChildren<DAZCharacterSelector>(true);
                var bones = cs.rootBones;
                Transform chest = bones.GetDAZBone("chest").transform, head = bones.GetDAZBone("head").transform;
                Vector3 eyes = (bones.GetDAZBone("lEye").transform.position + bones.GetDAZBone("rEye").transform.position) * 0.5f;
                Vector3 fwd = eyes - head.position; fwd.y = 0f; fwd.Normalize();
                Vector3 camPos = chest.position + fwd * 0.45f;
                Vector3 target = chest.position + fwd * 0.12f;
                RaycastHit hit;
                if (Physics.Raycast(camPos, (chest.position - camPos).normalized, out hit, 1f)) target = hit.point;
                Vector3 lightDir = (fwd + Vector3.up).normalized; // 45 degrees above the camera axis
                Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;

                camGo = new GameObject("VamPerfCalibrateCam");
                var cam = camGo.AddComponent<Camera>();
                Camera eye = null;
                foreach (var c in Camera.allCameras) if (c.enabled && c.stereoTargetEye != StereoTargetEyeMask.None) { eye = c; break; }
                if (eye == null) eye = Camera.main;
                if (eye != null) cam.CopyFrom(eye);
                cam.stereoTargetEye = StereoTargetEyeMask.None; cam.fieldOfView = 30f; cam.nearClipPlane = 0.02f; cam.enabled = false;
                camGo.transform.SetPositionAndRotation(camPos, Quaternion.LookRotation(target - camPos, Vector3.up));
                rt = new RenderTexture(256, 256, 24, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
                cam.targetTexture = rt;
                patch = new Texture2D(64, 64, TextureFormat.RGBAFloat, false, true);

                lightGo = new GameObject("VamPerfCalibrateLight");
                var L = lightGo.AddComponent<Light>();
                L.shadows = LightShadows.None; L.renderMode = LightRenderMode.ForcePixel; L.color = Color.white;

                Directory.CreateDirectory(outDir);
                string file = Path.Combine(outDir, "skincal_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
                w = new StreamWriter(file, false);
                w.WriteLine("step,type,intensity,range,spotAngle,dist,coneFrac,variant,r,g,b");
                w.Flush();
                log.LogInfo("calibrate: start, patch at " + target.ToString("F3") + ", camera " + camPos.ToString("F3") + " -> " + file);
            }
            catch (Exception e) { log.LogError("calibrate setup failed: " + e); }

            if (w != null)
            {
                // ambient-only reference (test light off), then the sweep
                var plan = new List<float[]>(); // type(0 point,1 spot,-1 off), intensity, range, dist, coneFrac
                plan.Add(new[] { -1f, 0f, 0f, 0f, 0f });
                for (int t = 0; t < 2; t++)
                    foreach (var s in Settings)
                    {
                        var ds = new List<float>();
                        foreach (float d in Distances) if (d < 0.98f * s[1]) ds.Add(d);
                        ds.Add(0.9f * s[1]); ds.Add(0.98f * s[1]);
                        foreach (float d in ds) plan.Add(new[] { t, s[0], s[1], d, 0f });
                        if (t == 1) foreach (float f in ConeFractions) plan.Add(new[] { t, s[0], s[1], ConeDistance, f });
                    }

                var lightComp = lightGo.GetComponent<Light>();
                var cam = camGo.GetComponent<Camera>();
                Vector3 camPos = camGo.transform.position;
                Vector3 target = camPos + camGo.transform.forward * 0.33f;
                RaycastHit h2;
                if (Physics.Raycast(camPos, camGo.transform.forward, out h2, 1f, ~0, QueryTriggerInteraction.Ignore)) target = h2.point;
                log.LogInfo("calibrate: patch " + target.ToString("F3") + " on " + (h2.collider != null ? h2.collider.name : "nothing (fallback 12 cm in front of the chest bone)") +
                    ", " + (target - camPos).magnitude.ToString("F3") + " m from the camera");
                string pngBase = Path.Combine(outDir, "skincal_view_");
                Vector3 fwdH = -camGo.transform.forward; fwdH.y = 0f; fwdH.Normalize();
                Vector3 lightDir = (fwdH + Vector3.up).normalized;
                Vector3 right = Vector3.Cross(Vector3.up, fwdH).normalized;

                foreach (var p in plan)
                {
                    int type = (int)p[0];
                    lightComp.enabled = type >= 0;
                    if (type >= 0)
                    {
                        lightComp.type = type == 0 ? LightType.Point : LightType.Spot;
                        lightComp.intensity = p[1]; lightComp.range = p[2]; lightComp.spotAngle = SpotAngle;
                        Vector3 pos = target + lightDir * p[3];
                        lightGo.transform.position = pos;
                        // spot axis turned away from the patch by coneFrac x half angle (patch sits at that cone angle)
                        Vector3 toPatch = (target - pos).normalized;
                        Vector3 axis = Quaternion.AngleAxis(p[4] * SpotAngle * 0.5f, right) * toPatch;
                        lightGo.transform.rotation = Quaternion.LookRotation(axis, Vector3.up);
                    }
                    foreach (bool ours in new[] { false, true })
                    {
                        plugin.UseOurs(ours);
                        for (int k = 0; k < 3; k++) yield return null; // VaM binds the skinning buffers again on its next draws
                        yield return new WaitForEndOfFrame();          // after VaM queued this frame's DrawMesh calls
                        Color m = Measure(cam, rt, patch);
                        if (Mathf.Abs(p[3] - 1f) < 0.001f && p[4] == 0f && Mathf.Abs(p[2] - 6f) < 0.001f)
                            SavePng(rt, pngBase + (type == 0 ? "point" : "spot") + "_d1_" + (ours ? "ours" : "stock") + ".png");
                        w.WriteLine(string.Format(inv, "{0},{1},{2:F2},{3:F2},{4:F1},{5:F3},{6:F2},{7},{8:F6},{9:F6},{10:F6}",
                            steps, type < 0 ? "off" : (type == 0 ? "point" : "spot"), p[1], p[2], type == 1 ? SpotAngle : 0f, p[3], p[4],
                            ours ? "ours" : "stock", m.r, m.g, m.b));
                        w.Flush(); // saved after every step
                    }
                    steps++;
                }
            }

            // restore everything
            try
            {
                plugin.UseOurs(true);
                if (w != null) w.Close();
                if (camGo != null) UnityEngine.Object.Destroy(camGo);
                if (lightGo != null) UnityEngine.Object.Destroy(lightGo);
                if (rt != null) { rt.Release(); UnityEngine.Object.Destroy(rt); }
                if (patch != null) UnityEngine.Object.Destroy(patch);
            }
            catch (Exception e) { log.LogError("calibrate cleanup: " + e.Message); }
            int ok = 0;
            for (int i = 0; i < lightJs.Count; i++)
            {
                lightJs[i].GetBoolJSONParam("on").val = lightOn[i];
                if (lightJs[i].GetBoolJSONParam("on").val == lightOn[i]) ok++;
            }
            foreach (var a in hidden) a.SetOn(true);
            log.LogInfo("calibrate: " + steps + " steps written; restored " + ok + " of " + lightJs.Count + " lights, " + hidden.Count + " Persons shown again");
        }

        // whole 256x256 view as an 8-bit sRGB PNG (to check where the patch sits); the patch is the centre 64x64
        private static void SavePng(RenderTexture rt, string file)
        {
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            var f = new Texture2D(rt.width, rt.height, TextureFormat.RGBAFloat, false, true);
            f.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0, false);
            RenderTexture.active = prev;
            var px = f.GetPixels();
            var o = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
            var c32 = new Color32[px.Length];
            for (int i = 0; i < px.Length; i++)
            {
                int x = i % rt.width, y = i / rt.width;
                bool frame = (x == 95 || x == 160) && y >= 95 && y <= 160 || (y == 95 || y == 160) && x >= 95 && x <= 160;
                c32[i] = frame ? new Color32(0, 255, 0, 255) : (Color32)new Color(Mathf.LinearToGammaSpace(px[i].r), Mathf.LinearToGammaSpace(px[i].g), Mathf.LinearToGammaSpace(px[i].b));
            }
            o.SetPixels32(c32); o.Apply(false);
            File.WriteAllBytes(file, o.EncodeToPNG());
            UnityEngine.Object.Destroy(f); UnityEngine.Object.Destroy(o);
        }

        // mean linear colour of the centre 64x64 pixels of a 256x256 float render
        private static Color Measure(Camera cam, RenderTexture rt, Texture2D patch)
        {
            cam.Render();
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            patch.ReadPixels(new Rect(96, 96, 64, 64), 0, 0, false);
            patch.Apply(false);
            RenderTexture.active = prev;
            var px = patch.GetPixels();
            double r = 0, g = 0, b = 0;
            foreach (var c in px) { r += c.r; g += c.g; b += c.b; }
            return new Color((float)(r / px.Length), (float)(g / px.Length), (float)(b / px.Length));
        }
    }
}
