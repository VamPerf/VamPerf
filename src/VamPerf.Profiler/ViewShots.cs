using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Screenshots for visual checks (SmartShadows etc.): one fixed overall view from the eye camera's pose (the null
    /// HMD does not move, so it is the same every run) and one face close-up per Person: 35 cm in front of the eyes,
    /// aimed between eyes and lips. "Forward" = head bone -> midpoint of the eyes (no assumption about bone axes).
    /// Plus hands and feet per Person (lHand/rHand/lFoot/rFoot), seen from the viewer's side.
    /// Files: viewshot_&lt;tag&gt;_overall.png, viewshot_&lt;tag&gt;_face_&lt;atom&gt;.png, viewshot_&lt;tag&gt;_&lt;part&gt;_&lt;atom&gt;.png in BepInEx\VamPerf.
    /// </summary>
    internal static class ViewShots
    {
        public static float[] After = new float[0]; // seconds after a scene load (several = several shot sets); empty = off
        public static bool Torso;                   // also the torso in profile per Person (breathing look checks)
        public static string[] Views = new string[0]; // hub clips: only these views ("overall", "face", "body_Person" ...); empty = all
        public static int W = 1920, H = 1080;
        internal static int ShotFrame = -10; // the last frame a shot was taken in (FramePhases marks it)
        private static bool Wanted(string fileName)
        {
            if (Views.Length == 0) return true;
            var rest = Path.GetFileNameWithoutExtension(fileName); // viewshot_<date>_<time>_<view>[_<Person>]
            for (int i = 0; i < 3 && rest.IndexOf('_') >= 0; i++) rest = rest.Substring(rest.IndexOf('_') + 1);
            foreach (var v in Views) if (rest == v || rest.StartsWith(v + "_")) return true;
            return false;
        }
        private static readonly BepInEx.Logging.ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("VamPerf ViewShots");

        /// <summary>"42" or "8,20,40"; negative or empty = off.</summary>
        public static float[] Parse(string s)
        {
            var list = new List<float>();
            foreach (var p in (s ?? "").Split(','))
                if (float.TryParse(p.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) && f >= 0f) list.Add(f);
            return list.ToArray();
        }

        public static void OnSceneLoaded()
        {
            if (ProfilerPlugin.Instance == null) return;
            foreach (float t in After) ProfilerPlugin.Instance.StartCoroutine(Later(t));
        }

        private static IEnumerator Later(float seconds)
        {
            float until = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < until) yield return null;
            // a shot planned for after the measuring window stays after it when a scene overlay moves the window
            if (seconds >= FramePhases.StartAfter + FramePhases.Length) while (FramePhases.Pending) yield return null;
            yield return new WaitForEndOfFrame();
            CaptureAll(DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        }

        public static void CaptureAll(string tag)
        {
            ShotFrame = Time.frameCount;
            var eye = EyeCamera();
            if (eye == null) { Log.LogWarning("no eye camera"); return; }
            if (UnityEngine.XR.XRSettings.enabled)
            {
                // what the headset really gets (single-pass stereo eye texture, both eyes): our extra shots use a
                // non-stereo camera and cannot show stereo-only shader problems
                _eyeCam = eye;
                _eyeFile = Path.Combine(ProfilerPlugin.OutDir, "viewshot_" + tag + "_eyes.png");
                Camera.onPostRender += EyePostRender; // next frame's eye render
            }
            try { Capture(eye, eye.transform.position, eye.transform.rotation, 70f, "viewshot_" + tag + "_overall.png"); }
            catch (Exception e) { Log.LogWarning("overall shot failed: " + e.Message); }
            foreach (var atom in SuperController.singleton.GetAtoms())
            {
                if (atom.type != "Person") continue;
                try
                {
                    var cs = atom.GetComponentInChildren<DAZCharacterSelector>(true);
                    var bones = cs != null ? cs.rootBones : null;
                    var head = bones != null ? bones.GetDAZBone("head") : null;
                    var le = bones != null ? bones.GetDAZBone("lEye") : null;
                    var re = bones != null ? bones.GetDAZBone("rEye") : null;
                    if (head == null || le == null || re == null) { Log.LogWarning("no head/eye bones on " + atom.uid); continue; }
                    Vector3 eyes = (le.transform.position + re.transform.position) * 0.5f;
                    Vector3 fwd = eyes - head.transform.position; fwd.y = 0f;
                    if (fwd.sqrMagnitude < 1e-6f) fwd = head.transform.forward;
                    fwd.Normalize();
                    Vector3 aim = eyes - 0.035f * Vector3.up;              // between eyes and lips
                    Vector3 pos = aim + 0.35f * fwd + 0.02f * Vector3.up;
                    Capture(eye, pos, Quaternion.LookRotation(aim - pos, Vector3.up), 40f, "viewshot_" + tag + "_face_" + Safe(atom.uid) + ".png");
                    // v0.7 catchlight check (SkinShader Wet eyes): the same view with a test lamp 1 m in front of the face, a little
                    // above and to the side, as a portrait light (no shadows, only during this shot)
                    Vector3 side = Vector3.Cross(Vector3.up, fwd).normalized;
                    BackLit(eye, pos, aim, eyes + 1.0f * fwd + 0.35f * Vector3.up + 0.25f * side, 40f, "viewshot_" + tag + "_facelight_" + Safe(atom.uid) + ".png", 3f, 3.0f); // intensity 3 = a key light (Scene A's own lights outrank 1)
                    // hands and feet (SmartShadows CasterTrim: nails, fingers, toe shadows on the floor), seen from the
                    // viewer's side: hands 35 cm away, feet 60 cm away and 40 cm higher so the floor shadow is in view
                    foreach (var part in new[] { "lHand", "rHand", "lFoot", "rFoot" })
                    {
                        var b = bones.GetDAZBone(part);
                        if (b == null) { Log.LogWarning("no " + part + " bone on " + atom.uid); continue; }
                        bool foot = part.EndsWith("Foot");
                        Vector3 p = b.transform.position;
                        Vector3 dir = p - eye.transform.position;
                        if (foot) dir.y = 0f;
                        if (dir.sqrMagnitude < 1e-6f) dir = -fwd;
                        dir.Normalize();
                        Vector3 cp = p - (foot ? 0.6f : 0.35f) * dir + (foot ? 0.4f : 0f) * Vector3.up;
                        Capture(eye, cp, Quaternion.LookRotation(p - cp, Vector3.up), 50f, "viewshot_" + tag + "_" + part + "_" + Safe(atom.uid) + ".png");
                    }
                    if (Torso)
                    {
                        // LivingCharacter (breathing): the torso in profile, 0.8 m from the Person's right side at chest height
                        var chest = bones.GetDAZBone("chest");
                        if (chest != null)
                        {
                            Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized, c = chest.transform.position - 0.08f * Vector3.up;
                            Vector3 sp = c + 0.8f * right;
                            Capture(eye, sp, Quaternion.LookRotation(c - sp, Vector3.up), 45f, "viewshot_" + tag + "_torso_" + Safe(atom.uid) + ".png");
                        }
                    }
                    RealismShots(eye, tag, atom, bones, head.transform.position, eyes, fwd);
                }
                catch (Exception e) { Log.LogWarning("close-up shot failed on " + atom.uid + ": " + e.Message); }
            }
        }

        /// <summary>
        /// SkinShader reference views per Person, same lighting stock vs ours: full body (2.6 m in front of the body
        /// centre), right hand against a light and right ear against a light. The back light is a test-only point light
        /// (no shadows, per pixel) that exists only while that one shot renders.
        /// </summary>
        private static void RealismShots(Camera eye, string tag, Atom atom, DAZBones bones, Vector3 headPos, Vector3 eyes, Vector3 fwd)
        {
            string who = Safe(atom.uid);
            Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized; // the Person's right
            var lf = bones.GetDAZBone("lFoot"); var rf = bones.GetDAZBone("rFoot");
            Vector3 feet = lf != null && rf != null ? (lf.transform.position + rf.transform.position) * 0.5f : headPos - 1.5f * Vector3.up;
            Vector3 centre = (headPos + feet) * 0.5f;
            Vector3 bp = centre + 2.6f * fwd;
            Capture(eye, bp, Quaternion.LookRotation(centre - bp, Vector3.up), 45f, "viewshot_" + tag + "_body_" + who + ".png");

            var hand = bones.GetDAZBone("rHand"); var fore = bones.GetDAZBone("rForeArm");
            if (hand != null && fore != null)
            {
                Vector3 wrist = hand.transform.position;
                Vector3 h = wrist + 0.08f * (wrist - fore.transform.position).normalized; // middle of the hand
                Vector3 cam = h + 0.30f * fwd + 0.05f * right;                           // in front, slightly outside
                Vector3 light = h - 0.10f * fwd + 0.04f * right;                         // behind the hand, away from the hip
                BackLit(eye, cam, h, light, 50f, "viewshot_" + tag + "_handlight_" + who + ".png");
            }
            Vector3 ear = eyes - 0.085f * fwd - 0.02f * Vector3.up + 0.075f * right;      // right ear (from the eyes)
            BackLit(eye, ear + 0.15f * fwd + 0.20f * right, ear, ear - 0.10f * fwd + 0.03f * right, 35f,
                "viewshot_" + tag + "_earlight_" + who + ".png");
        }

        private static void BackLit(Camera eye, Vector3 cam, Vector3 target, Vector3 lightPos, float fov, string file, float range = 0.5f, float intensity = 1.5f)
        {
            var go = new GameObject("VamPerfTestBackLight");
            try
            {
                go.transform.position = lightPos;
                var l = go.AddComponent<Light>();
                l.type = LightType.Point; l.range = range; l.intensity = intensity; l.color = new Color(1f, 0.95f, 0.88f);
                l.shadows = LightShadows.None; l.renderMode = LightRenderMode.ForcePixel;
                Capture(eye, cam, Quaternion.LookRotation(target - cam, Vector3.up), fov, file);
            }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }

        private static Camera _eyeCam;
        private static string _eyeFile;

        // runs right after the eye camera rendered: the active render target is then the stereo eye texture
        // (single-pass double-wide: both eyes side by side); saved at half size
        private static void EyePostRender(Camera c)
        {
            if (c != _eyeCam) return;
            Camera.onPostRender -= EyePostRender;
            ShotFrame = Time.frameCount;
            var src = RenderTexture.active;
            if (src == null) { Log.LogWarning("eye shot: no active render target after the eye camera"); return; }
            RenderTexture rt = null; Texture2D tex = null;
            try
            {
                rt = RenderTexture.GetTemporary(src.width / 2, src.height / 2, 0);
                Graphics.Blit(src, rt);
                RenderTexture.active = rt;
                tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                tex.Apply();
                File.WriteAllBytes(_eyeFile, tex.EncodeToPNG());
                Log.LogInfo("shot " + Path.GetFileName(_eyeFile) + " (eye texture " + src.width + "x" + src.height + ", saved at half size)");
            }
            catch (Exception e) { Log.LogWarning("eye shot failed: " + e.Message); }
            finally
            {
                RenderTexture.active = src;
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
                if (tex != null) UnityEngine.Object.Destroy(tex);
            }
        }

        public static Camera EyeCamera()
        {
            foreach (var c in Camera.allCameras) if (c.enabled && c.cullingMask != 0 && c.stereoTargetEye != StereoTargetEyeMask.None) return c; // DLSS's output camera draws nothing (cullingMask 0): its copies were black
            return Camera.main;
        }

        private static void Capture(Camera template, Vector3 pos, Quaternion rot, float fov, string fileName)
        {
            if (!Wanted(fileName)) return;
            var go = new GameObject("VamPerfShotCam");
            RenderTexture rt = null; Texture2D tex = null;
            try
            {
                var cam = go.AddComponent<Camera>();
                cam.CopyFrom(template);
                cam.stereoTargetEye = StereoTargetEyeMask.None;
                cam.fieldOfView = fov;
                cam.nearClipPlane = 0.02f;
                cam.transform.SetPositionAndRotation(pos, rot);
                rt = new RenderTexture(W, H, 24) { antiAliasing = 4 };
                cam.targetTexture = rt;
                cam.Render();
                var prev = RenderTexture.active;
                RenderTexture.active = rt;
                tex = new Texture2D(W, H, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, W, H), 0, 0);
                tex.Apply();
                RenderTexture.active = prev;
                cam.targetTexture = null;
                File.WriteAllBytes(Path.Combine(ProfilerPlugin.OutDir, fileName), tex.EncodeToPNG());
                // 3 decimals + rotation: the overall and hand views follow the live eye camera, and a camera that moved a
                // little between two runs (desk_ss_rev2b_bounds: ~12 px) must be told apart from a real rendering difference
                Log.LogInfo("shot " + fileName + " at " + pos.ToString("F3") + " rot " + rot.eulerAngles.ToString("F2"));
            }
            finally
            {
                if (tex != null) UnityEngine.Object.Destroy(tex);
                if (rt != null) { rt.Release(); UnityEngine.Object.Destroy(rt); }
                UnityEngine.Object.Destroy(go);
            }
        }

        private static string Safe(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s.Replace('#', '_').Replace(' ', '_');
        }
    }
}
