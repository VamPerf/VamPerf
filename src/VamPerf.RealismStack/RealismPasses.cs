using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace VamPerf.RealismStack
{
    /// <summary>What the passes do this frame (set by the plugin; one camera at a time).</summary>
    internal static class RS
    {
        public static Material Grade, AO, Contact;  // from vamperf_realism.bundle; null when the bundle is missing
        public static bool AoOn, ToneOn, Aces, DepthView, HalfRes = true;
        public static float Sharpen;                // 0 = off
        public static Vector4 Cas = new Vector4(0f, 0.5f, 1f, 5f); // CAS: strength (0 = off), contrast adaptation, sweet-spot radius (>= 1 = everywhere), edge power
        public static float Dither;                 // 0 = off; 1 = +-0.5 of one 8-bit step
        public static bool FinishOn { get { return Cas.x > 0f || Dither > 0f; } }
        public static Vector4 GradeParams = new Vector4(1.46f, 1f, 1f, 0f), White = Vector4.one, AoParams = new Vector4(1f, 0.12f, 12f, 0.2f); // intensity, radius m, samples, light influence
        // contact shadows: the lights that get them (each Person's most important ones), x length m, y strength, z steps, w max distance
        public static readonly Light[] ContactLights = new Light[4];
        public static int ContactCount;
        public static bool ContactAll, ContactHalf, ContactView;
        public static Vector4 ContactParams = new Vector4(0.04f, 0.8f, 12f, 5f);
        public static Texture2D Lut;                // v0.5: a LUT strip after the tone mapping (null = none)
        public static Vector4 LutParams;            // 1/width, 1/height, size - 1, contribution
    }

    /// <summary>
    /// The eyes a pass works for. VaM's VR renders single-pass double-wide: both eyes side by side in one texture, one
    /// camera render, every post-effect blit drawn once per eye half. The shaders (VamPerfRealismStereo.cginc) find the eye
    /// from the pixel's x and use that eye's projection; here: whether the camera is double-wide, and each eye's projection.
    /// </summary>
    internal static class Eyes
    {
        private static readonly Vector4[] Proj = new Vector4[2];

        /// <summary>Single-pass double-wide stereo (VaM's VR). Single-pass instanced (texture array) is not supported.</summary>
        public static bool DoubleWide(Camera cam)
        {
            if (!cam.stereoEnabled) return false;
            var d = UnityEngine.XR.XRSettings.eyeTextureDesc;
            return d.vrUsage == VRTextureUsage.TwoEyes && d.dimension == TextureDimension.Tex2D;
        }

        public static bool Instanced(Camera cam) { return cam.stereoEnabled && UnityEngine.XR.XRSettings.eyeTextureDesc.dimension == TextureDimension.Tex2DArray; }

        /// <summary>The camera's projection for one eye (mono: the camera's own; multi-pass stereo: the eye being drawn).</summary>
        public static Matrix4x4 Projection(Camera cam, int eye, bool stereo)
        {
            if (stereo) return cam.GetStereoProjectionMatrix(eye == 1 ? Camera.StereoscopicEye.Right : Camera.StereoscopicEye.Left);
            if (cam.stereoEnabled) return cam.GetStereoProjectionMatrix(cam.stereoActiveEye == Camera.MonoOrStereoscopicEye.Right ? Camera.StereoscopicEye.Right : Camera.StereoscopicEye.Left);
            return cam.projectionMatrix;
        }

        public static Matrix4x4 View(Camera cam, int eye, bool stereo)
        {
            if (stereo) return cam.GetStereoViewMatrix(eye == 1 ? Camera.StereoscopicEye.Right : Camera.StereoscopicEye.Left);
            if (cam.stereoEnabled) return cam.GetStereoViewMatrix(cam.stereoActiveEye == Camera.MonoOrStereoscopicEye.Right ? Camera.StereoscopicEye.Right : Camera.StereoscopicEye.Left);
            return cam.worldToCameraMatrix;
        }

        /// <summary>The values VamPerfRealismStereo.cginc reads, for one blit into a target targetWidth pixels wide.</summary>
        public static void Set(Material m, Camera cam, bool stereo, int targetWidth)
        {
            for (int e = 0; e < 2; e++)
            {
                var p = Projection(cam, stereo ? e : 0, stereo);
                Proj[e] = new Vector4(1f / p[0, 0], 1f / p[1, 1], p[0, 2], p[1, 2]);
            }
            m.SetVector("_VamPerfStereo", new Vector4(stereo ? 1f : 0f, 1f / Mathf.Max(1, targetWidth), cam.nearClipPlane, 0f));
            m.SetVectorArray("_VamPerfEyeProj", Proj);
        }

        /// <summary>Width of a reduced copy of a double-wide target: even per eye, so a 2x2 pixel quad (screen derivatives) never spans the seam.</summary>
        public static int ReducedWidth(int fullWidth, int div, bool stereo)
        {
            if (!stereo) return Mathf.Max(1, fullWidth / div);
            int eye = Mathf.Max(2, (fullWidth / 2 / div) & ~1);
            return 2 * eye;
        }

        /// <summary>Width of the target a blit to dst draws into (null = the camera's own target, the size of src).</summary>
        public static int TargetWidth(RenderTexture dst, RenderTexture src) { return dst != null ? dst.width : src.width; }
    }

    /// <summary>
    /// Contact shadows on a camera: before each render, the selected lights' positions for our skin shader (it marches only
    /// for those) and, with HalfResolution, the half-resolution mask (one channel per light) drawn right after the camera's
    /// depth texture, so the skin's light passes read one texel instead of marching. VR: one mask, each eye in its half.
    /// The shader state is global: contact is ON only from this camera's OnPreRender to its OnPostRender (max distance 0
    /// otherwise), so other cameras (VaM's mirrors render during this camera's culling, WindowCamera atoms, the monitor
    /// view in VR) never use this camera's mask or depth.
    /// </summary>
    [RequireComponent(typeof(Camera))]
    public sealed class RealismContactPass : MonoBehaviour
    {
        private Camera _cam;
        private CommandBuffer _cb;
        private RenderTexture _mask;
        private readonly Vector4[] _world = new Vector4[4], _view = new Vector4[8];

        private void OnPreRender()
        {
            if (_cam == null) _cam = GetComponent<Camera>();
            bool stereo = Eyes.DoubleWide(_cam);
            for (int e = 0; e < 2; e++)
            {
                var w2c = Eyes.View(_cam, e, stereo);
                for (int i = 0; i < 4; i++)
                {
                    var l = i < RS.ContactCount ? RS.ContactLights[i] : null;
                    if (l == null || !l.isActiveAndEnabled) { _world[i] = _view[i + 4 * e] = new Vector4(0f, 0f, 0f, -1f); continue; }
                    if (l.type == LightType.Directional)
                    {
                        Vector3 d = -l.transform.forward, v = w2c.MultiplyVector(d).normalized;
                        _world[i] = new Vector4(d.x, d.y, d.z, 0f); _view[i + 4 * e] = new Vector4(v.x, v.y, -v.z, 0f);
                    }
                    else
                    {
                        Vector3 p = l.transform.position, v = w2c.MultiplyPoint(p);
                        _world[i] = new Vector4(p.x, p.y, p.z, 1f); _view[i + 4 * e] = new Vector4(v.x, v.y, -v.z, l.range);
                    }
                }
            }
            bool half = RS.ContactHalf && RS.Contact != null;
            Shader.SetGlobalVectorArray("_VamPerfContactLights", _world);
            Shader.SetGlobalVector("_VamPerfContact", RS.ContactParams);
            Shader.SetGlobalVector("_VamPerfContactMode", new Vector4(RS.ContactAll && !half ? 1f : 0f, half ? 1f : 0f, 0f, 0f));
            if (!half) { RemoveCb(); ReleaseMask(); return; }
            int fw = stereo ? 2 * UnityEngine.XR.XRSettings.eyeTextureWidth : _cam.pixelWidth, fh = stereo ? UnityEngine.XR.XRSettings.eyeTextureHeight : _cam.pixelHeight;
            int mw = Eyes.ReducedWidth(fw, 2, stereo), mh = Mathf.Max(1, fh / 2);
            if (_mask == null || _mask.width != mw || _mask.height != mh)
            {
                RemoveCb(); ReleaseMask();
                _mask = new RenderTexture(mw, mh, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { name = "VamPerfContactMask", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
                _mask.Create();
            }
            Eyes.Set(RS.Contact, _cam, stereo, mw);
            RS.Contact.SetVector("_VamPerfContactSize", new Vector4(1f / mw, 1f / mh, mw, mh));
            RS.Contact.SetVectorArray("_VamPerfContactView", _view);
            RS.Contact.SetMatrix("_VamPerfContactToWorld0", Eyes.View(_cam, 0, stereo).inverse);
            RS.Contact.SetMatrix("_VamPerfContactToWorld1", Eyes.View(_cam, 1, stereo).inverse);
            if (_cb == null)
            {
                _cb = new CommandBuffer { name = "VamPerf contact mask" };
                _cb.Blit(Texture2D.blackTexture, _mask, RS.Contact, 0);
                _cam.AddCommandBuffer(CameraEvent.AfterDepthTexture, _cb);
            }
            Shader.SetGlobalTexture("_VamPerfContactMask", _mask);
        }

        // contact off for every other camera: VamContact skips everything beyond _VamPerfContact.w
        private static void ContactOff()
        {
            Shader.SetGlobalVector("_VamPerfContact", new Vector4(RS.ContactParams.x, RS.ContactParams.y, RS.ContactParams.z, 0f));
            Shader.SetGlobalVector("_VamPerfContactMode", Vector4.zero);
        }

        private void OnPostRender() { ContactOff(); }

        private void RemoveCb()
        {
            if (_cb == null) return;
            if (_cam != null) _cam.RemoveCommandBuffer(CameraEvent.AfterDepthTexture, _cb);
            _cb.Release(); _cb = null;
        }

        private void ReleaseMask() { if (_mask != null) { _mask.Release(); Destroy(_mask); _mask = null; } }

        private void OnDisable() { RemoveCb(); ContactOff(); }
        private void OnDestroy() { RemoveCb(); ReleaseMask(); ContactOff(); }
    }

    /// <summary>Our ambient occlusion, after the opaque objects and before transparent ones (hair cards, eyes' glass).</summary>
    [RequireComponent(typeof(Camera))]
    public sealed class RealismOpaquePass : MonoBehaviour
    {
        [ImageEffectOpaque]
        private void OnRenderImage(RenderTexture src, RenderTexture dst)
        {
            if (!RS.AoOn || RS.AO == null) { Graphics.Blit(src, dst); return; }
            var cam = GetComponent<Camera>();
            bool stereo = Eyes.DoubleWide(cam);
            // even width per eye also at full resolution: with an odd eye width (VaM's render scale) 2x2 pixel quads would span the seam
            int w = Eyes.ReducedWidth(src.width, RS.HalfRes ? 2 : 1, stereo), h = RS.HalfRes ? Mathf.Max(1, src.height / 2) : src.height;
            RS.AO.SetVector("_VamPerfAOSize", new Vector4(1f / w, 1f / h, w, h));
            RS.AO.SetVector("_VamPerfAO", new Vector4(RS.AoParams.x, RS.AoParams.y, RS.AoParams.z, h));
            RS.AO.SetFloat("_VamPerfAOLight", RS.AoParams.w);
            var ao = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear);
            var tmp = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear);
            Eyes.Set(RS.AO, cam, stereo, w);
            Graphics.Blit(src, ao, RS.AO, 0);
            RS.AO.SetVector("_VamPerfAODir", new Vector4(1f, 0f, 0f, 0f)); Graphics.Blit(ao, tmp, RS.AO, 1);
            RS.AO.SetVector("_VamPerfAODir", new Vector4(0f, 1f, 0f, 0f)); Graphics.Blit(tmp, ao, RS.AO, 1);
            RS.AO.SetTexture("_VamPerfAOTex", ao);
            Eyes.Set(RS.AO, cam, stereo, Eyes.TargetWidth(dst, src));
            Graphics.Blit(src, dst, RS.AO, 2);
            RenderTexture.ReleaseTemporary(tmp); RenderTexture.ReleaseTemporary(ao);
        }
    }

    /// <summary>Filmic tone mapping + colour grading (or the camera-depth / contact-mask debug views).</summary>
    [RequireComponent(typeof(Camera))]
    public sealed class RealismGradePass : MonoBehaviour
    {
        private void OnRenderImage(RenderTexture src, RenderTexture dst)
        {
            var cam = GetComponent<Camera>();
            bool stereo = Eyes.DoubleWide(cam);
            int tw = Eyes.TargetWidth(dst, src);
            if (RS.DepthView && RS.AO != null) { Eyes.Set(RS.AO, cam, stereo, tw); Graphics.Blit(src, dst, RS.AO, 3); return; }
            if (RS.ContactView && RS.ContactHalf && RS.Contact != null) { Eyes.Set(RS.Contact, cam, stereo, tw); Graphics.Blit(src, dst, RS.Contact, 1); return; }
            if (!RS.ToneOn || RS.Grade == null) { Graphics.Blit(src, dst); return; }
            if (RS.Aces) RS.Grade.EnableKeyword("VAMPERF_TONEMAP_ACES"); else RS.Grade.DisableKeyword("VAMPERF_TONEMAP_ACES");
            RS.Grade.SetVector("_VamPerfGrade", RS.GradeParams);
            RS.Grade.SetVector("_VamPerfWhite", RS.White);
            if (RS.Lut != null) { RS.Grade.EnableKeyword("VAMPERF_LUT"); RS.Grade.SetTexture("_VamPerfLut", RS.Lut); RS.Grade.SetVector("_VamPerfLutParams", RS.LutParams); }
            else RS.Grade.DisableKeyword("VAMPERF_LUT");
            Eyes.Set(RS.Grade, cam, stereo, tw);
            Graphics.Blit(src, dst, RS.Grade, 0);
        }
    }

    /// <summary>Test only ([Test] EyeCaptures): added last on the attached camera for one frame, saves what the camera's effect chain
    /// produced (VR: both eyes of the double-wide eye texture, half size; desktop: the screen picture) as a PNG, then removes itself.
    /// The profiler's VR eye shot is taken in OnPostRender, before the image effects run.</summary>
    [RequireComponent(typeof(Camera))]
    public sealed class RealismEyeCapture : MonoBehaviour
    {
        public string File;
        public static System.Action<string> Log;
        private void OnRenderImage(RenderTexture src, RenderTexture dst)
        {
            Graphics.Blit(src, dst);
            if (File == null) return;
            int w = Mathf.Max(1, src.width / 2), h = Mathf.Max(1, src.height / 2);
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Graphics.Blit(src, rt);
            var prev = RenderTexture.active; RenderTexture.active = rt;
            var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0); tex.Apply();
            RenderTexture.active = prev; RenderTexture.ReleaseTemporary(rt);
            try { System.IO.File.WriteAllBytes(File, tex.EncodeToPNG()); if (Log != null) Log("eye capture " + System.IO.Path.GetFileName(File) + " (" + src.width + "x" + src.height + ")"); }
            catch (Exception e) { if (Log != null) Log("eye capture failed: " + e.Message); }
            Destroy(tex); File = null; Destroy(this);
        }
    }
    /// <summary>Test only ([Test] PostMimic): VamPerf DLSS' final blit without DLSS. The camera renders into a window-size ARGBHalf target
    /// and OnPostRender blits it to the screen through "VamPerf.Dlss.Post". Reason: dlcs1-3 saw no CAS / dither there.
    /// Mode 0 = through the post pass, 1 = plain blit, 2 = post pass with dither 64 (unmissable).</summary>
    [RequireComponent(typeof(Camera))]
    public sealed class RealismPostMimic : MonoBehaviour
    {
        public static int Mode;
        private RenderTexture _rt;
        private void OnPreCull()
        {
            if (_rt == null || _rt.width != Screen.width || _rt.height != Screen.height)
            {
                if (_rt != null) { _rt.Release(); Destroy(_rt); }
                _rt = new RenderTexture(Screen.width, Screen.height, 24, RenderTextureFormat.ARGBHalf);
            }
            GetComponent<Camera>().targetTexture = _rt;
        }
        private void OnPostRender()
        {
            GetComponent<Camera>().targetTexture = null;
            var post = AppDomain.CurrentDomain.GetData("VamPerf.Dlss.Post") as object[];
            var mat = post != null && post.Length == 2 ? post[0] as Material : null;
            if (mat != null && Mode != 1 && post[1] is int)
            {
                var keep = mat.GetVector("_VamPerfDither");
                if (Mode == 2) mat.SetVector("_VamPerfDither", new Vector4(64f, 0f, 0f, 0f));
                Graphics.Blit(_rt, (RenderTexture)null, mat, (int)post[1]);
                mat.SetVector("_VamPerfDither", keep);
            }
            else Graphics.Blit(_rt, (RenderTexture)null);
        }
        private void OnDestroy() { if (_rt != null) { _rt.Release(); Destroy(_rt); } }
    }

    /// <summary>At the very end: the light 5-tap sharpen (after VaM's FXAA, which softens), or the finish pass = CAS with a sweet spot
    /// around each eye's lens centre + dithering (VRToolkit-style).</summary>
    [RequireComponent(typeof(Camera))]
    public sealed class RealismSharpenPass : MonoBehaviour
    {
        private void OnRenderImage(RenderTexture src, RenderTexture dst)
        {
            if (RS.Grade == null || (RS.Sharpen <= 0f && !RS.FinishOn)) { Graphics.Blit(src, dst); return; }
            // with VamPerf DLSS upscaling, CAS + dither run in its final blit at window size (PublishForDlss), not here on the render-size image
            if (RS.FinishOn && DlssActive()) { if (RS.Sharpen > 0f) Draw(RS.Grade, src, dst, GetComponent<Camera>(), RS.Sharpen, false); else Graphics.Blit(src, dst); return; }
            var cam = GetComponent<Camera>();
            Draw(RS.Grade, src, dst, cam, RS.Sharpen, RS.FinishOn);
        }

        internal static bool DlssActive() { return object.Equals(AppDomain.CurrentDomain.GetData("VamPerf.Dlss.Active"), true); } // C# 4: tools\stereo_test.ps1 builds this file with Unity 2018.1

        private static Material _post;
        private static object[] _postData;
        private static bool _published;
        /// <summary>Every frame (plugin Update): while CAS or dither is on, VamPerf DLSS (dlss 95db61d) gets our finish pass for its final blit
        /// (AppDomain "VamPerf.Dlss.Post" = { material, pass }; source = its output at window size, target = the window, one image).</summary>
        public static void PublishForDlss(Camera cam)
        {
            if (!RS.FinishOn || RS.Grade == null || cam == null)
            {
                if (_published) { AppDomain.CurrentDomain.SetData("VamPerf.Dlss.Post", null); _published = false; }
                return;
            }
            if (_post == null) { _post = new Material(RS.Grade) { hideFlags = HideFlags.DontSave | HideFlags.DontUnloadUnusedAsset }; _postData = new object[] { _post, 2 }; }
            Eyes.Set(_post, cam, false, Screen.width);
            _post.SetVector("_VamPerfCas", RS.Cas);
            _post.SetVector("_VamPerfDither", new Vector4(RS.Dither, Time.frameCount % 64, 0f, 0f));
            if (!_published) { AppDomain.CurrentDomain.SetData("VamPerf.Dlss.Post", _postData); _published = true; }
        }

        // the finish pass when CAS or dither is on (it replaces the light sharpen then), else the light sharpen
        private static void Draw(Material m, RenderTexture src, RenderTexture dst, Camera cam, float light, bool finish)
        {
            Eyes.Set(m, cam, Eyes.DoubleWide(cam), Eyes.TargetWidth(dst, src));
            if (finish)
            {
                m.SetVector("_VamPerfCas", RS.Cas);
                m.SetVector("_VamPerfDither", new Vector4(RS.Dither, Time.frameCount % 64, 0f, 0f));
                Graphics.Blit(src, dst, m, 2);
            }
            else { m.SetFloat("_VamPerfSharpen", light); Graphics.Blit(src, dst, m, 1); }
        }

        private static Material _shared;
        /// <summary>For VamPerf DLSS (AppDomain "VamPerf.Realism.Sharpen"), after its upscale: our CAS + sweet spot + dither when they are on in
        /// RealismStack, else the light 5-tap sharpen with DLSS' amount (0..1); per eye in VR; own material copy.</summary>
        public static void Sharpen(RenderTexture src, RenderTexture dst, Camera cam, float amount)
        {
            if (RS.Grade == null || (amount <= 0f && !RS.FinishOn)) { Graphics.Blit(src, dst); return; }
            if (_shared == null) _shared = new Material(RS.Grade) { hideFlags = HideFlags.DontSave | HideFlags.DontUnloadUnusedAsset };
            Draw(_shared, src, dst, cam, amount, RS.FinishOn);
        }
    }
}
