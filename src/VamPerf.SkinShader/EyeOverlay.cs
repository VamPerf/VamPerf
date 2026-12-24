using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace VamPerf.SkinShader
{
    /// <summary>
    /// v0.6 eyes, step 2: VaM's own eye meshes drawn once more after VaM's draw, with our overlay shaders and the same skinned
    /// buffers (VaM's DAZSkinV2.DrawMeshGPU: Graphics.DrawMesh per zone, verts = raw / smoothed / delayed, normals; decompiled
    /// 1.22). "Wet eyes" adds the tear film's glints and sky reflection on the Cornea (the dome over iris AND pupil) and the eye
    /// white; "Eye socket shadow" multiplies a shade onto the eye white, darker away from the gaze (lEye / rEye bones).
    /// Nothing is drawn while both sliders are 0; VaM's eye drawing is never changed. Any error: overlays off for the session.
    /// </summary>
    internal sealed class EyeOverlay
    {
        private static EyeOverlay _on;
        private readonly ManualLogSource _log;
        private readonly Shader _wet, _socket;
        private readonly Harmony _harmony;
        private float _wetAmount, _socketAmount;
        private sealed class Skin { public int Cornea = -1, Sclera = -1, Iris = -1; public Material Wet, WetSclera, Socket; public Transform LEye, REye; public bool Looked, Told, Fitted, Good; public Vector3 OffL, OffR, AxisL = Vector3.forward, AxisR = Vector3.forward, DomeL, DomeR; public int Layer; public bool LightsTold; public int Refits; public float RefitAt; }
        private readonly Dictionary<DAZSkinV2, Skin> _skins = new Dictionary<DAZSkinV2, Skin>();
        private static FieldInfo _fSuspend, _fMesh, _fSmoothing;
        private static readonly int WetId = Shader.PropertyToID("_VamPerfEyeWet"), SocketId = Shader.PropertyToID("_VamPerfEyeSocket"),
            LId = Shader.PropertyToID("_VamPerfEyeL"), RId = Shader.PropertyToID("_VamPerfEyeR"),
            LFwdId = Shader.PropertyToID("_VamPerfEyeFwdL"), RFwdId = Shader.PropertyToID("_VamPerfEyeFwdR"),
            LightRadiusId = Shader.PropertyToID("_VamPerfEyeLightRadius"),
            DomeLId = Shader.PropertyToID("_VamPerfDomeL"), DomeRId = Shader.PropertyToID("_VamPerfDomeR"), DomeOnId = Shader.PropertyToID("_VamPerfDomeOn");

        public EyeOverlay(ManualLogSource log, Shader wet, Shader socket)
        {
            _log = log; _wet = wet; _socket = socket;
            _fSuspend = AccessTools.Field(typeof(DAZSkinV2), "_renderSuspend");
            _fMesh = AccessTools.Field(typeof(DAZSkinV2), "mesh");
            _fSmoothing = AccessTools.Field(typeof(DAZSkinV2), "_useSmoothing");
            var draw = AccessTools.Method(typeof(DAZSkinV2), "DrawMeshGPU", Type.EmptyTypes);
            if (draw == null || _fMesh == null || _fSmoothing == null || _fSuspend == null || draw.ReturnType != typeof(void))
            { _log.LogWarning("SkinShader eyes: VaM's skin draw not found as expected on this build: eye overlays off"); return; }
            _harmony = new Harmony("dev.vamperf.skinshader.eyes");
            _harmony.Patch(draw, postfix: new HarmonyMethod(typeof(EyeOverlay).GetMethod(nameof(Post), BindingFlags.Static | BindingFlags.NonPublic)));
            _on = this;
            Camera.onPreRender += PreRender; // v0.7: the film's lights, set before every camera render (see PreRender)
        }

        /// <summary>lampCm = the size (diameter, cm) each light is given for its catchlight in the tear film (v0.7).</summary>
        public void Set(float wet, float socket, float lampCm)
        {
            Shader.SetGlobalFloat(LightRadiusId, Mathf.Clamp(lampCm, 0f, 200f) * 0.005f); // diameter cm -> radius m
            _wetAmount = wet < 0.005f ? 0f : wet; _socketAmount = socket < 0.005f ? 0f : socket;
            Shader.SetGlobalFloat(WetId, _wetAmount);
            Shader.SetGlobalFloat(SocketId, _socketAmount);
        }

        private static void Post(DAZSkinV2 __instance)
        {
            var o = _on;
            if (o == null || (o._wetAmount <= 0f && o._socketAmount <= 0f)) return;
            try { o.Draw(__instance); }
            catch (Exception e) { _on = null; o._log.LogError("SkinShader eyes: overlays off for this session: " + e); }
        }

        private void Draw(DAZSkinV2 skin)
        {
            // VaM's own conditions for its GPU draw (DrawMeshGPU): suspended, static, simple material = nothing of ours either
            if (skin == null || (bool)_fSuspend.GetValue(skin) || DAZSkinV2.staticDraw || (skin.GPUuseSimpleMaterial && skin.GPUsimpleMaterial != null)) return;
            var mesh = _fMesh.GetValue(skin) as Mesh;
            if (mesh == null || skin.GPUmaterials == null) return;
            Skin s;
            if (!_skins.TryGetValue(skin, out s)) _skins[skin] = s = Prepare(skin);
            if (s == null) return;
            if (s.RefitAt > 0f && Time.unscaledTime >= s.RefitAt) s.Fitted = false;
            ComputeBuffer verts, normals;
            if (skin.delayDisplayOneFrame) { verts = skin.delayedVertsBuffer; normals = skin.delayedNormalsBuffer; }
            else { verts = (bool)_fSmoothing.GetValue(skin) ? skin.smoothedVertsBuffer : skin.rawVertsBuffer; normals = skin.normalsBuffer; }
            if (verts == null || normals == null)
            {
                if (!s.Told) { s.Told = true; _log.LogInfo("SkinShader eyes: " + skin.name + ": VaM's skinned " + (verts == null ? "vertex" : "normal") + " buffer is not there (delayed " + skin.delayDisplayOneFrame + "): no overlay on it"); }
                return;
            }
            var m = Matrix4x4.identity;
            m.m03 += skin.drawOffset.x; m.m13 += skin.drawOffset.y; m.m23 += skin.drawOffset.z;
            int layer = skin.gameObject.layer;
            s.Layer = layer; // the film's lights are the ones that light this draw layer (PreRender)
            if (!s.Told) { s.Told = true; _log.LogInfo("SkinShader eyes: overlays on " + skin.name + ": cornea " + (Drawn(skin, s.Cornea) ? "drawn" : "not drawn by VaM") + ", sclera " + (Drawn(skin, s.Sclera) ? "drawn" : "not drawn by VaM") + ", " + verts.count + " verts, layer " + layer + ", submeshes " + mesh.subMeshCount); }
            if (_wetAmount > 0f)
            {
                // v0.7: the film's normal from fitted spheres (cornea dome / eyeball), not VaM's smoothed mesh normals, which are too
                // flat to focus a catchlight (a faint haze over the iris instead of the lamp's reflection)
                if (s.LEye != null && s.REye != null && !s.Fitted) Fit(s, mesh, verts, skin.drawOffset, skin.name);
                float dome = s.Good ? 1f : 0f;
                s.Wet.SetFloat(DomeOnId, dome); s.WetSclera.SetFloat(DomeOnId, dome);
                if (s.Good)
                {
                    s.Wet.SetVector(DomeLId, s.LEye.TransformPoint(s.DomeL)); s.Wet.SetVector(DomeRId, s.REye.TransformPoint(s.DomeR));
                    s.WetSclera.SetVector(DomeLId, s.LEye.TransformPoint(s.OffL)); s.WetSclera.SetVector(DomeRId, s.REye.TransformPoint(s.OffR));
                }
                if (Drawn(skin, s.Cornea)) DrawZone(mesh, m, s.Wet, layer, s.Cornea, verts, normals, true);
                if (Drawn(skin, s.Sclera)) DrawZone(mesh, m, s.WetSclera, layer, s.Sclera, verts, normals, true);
            }
            if (_socketAmount > 0f && Drawn(skin, s.Sclera) && s.LEye != null && s.REye != null)
            {
                if (!s.Fitted) Fit(s, mesh, verts, skin.drawOffset, skin.name);
                if (!s.Good) return; // eye centres unknown: no socket shade
                s.Socket.SetVector(LId, s.LEye.TransformPoint(s.OffL)); s.Socket.SetVector(RId, s.REye.TransformPoint(s.OffR));
                s.Socket.SetVector(LFwdId, s.LEye.TransformDirection(s.AxisL)); s.Socket.SetVector(RFwdId, s.REye.TransformDirection(s.AxisR));
                DrawZone(mesh, m, s.Socket, layer, s.Sclera, verts, normals, false);
            }
        }

        // once per skin: the eyeball centres and optical axes from VaM's own skinned eye meshes (the eye bones' origin is not
        // the eyeball centre, every visible white point was within a few degrees of its forward). Centre = centroid of that eye's
        // white, axis = towards its cornea's centroid; kept in the bone's local space, so they follow the eye's motion.
        private void Fit(Skin s, Mesh mesh, ComputeBuffer verts, Vector3 offset, string who)
        {
            s.Fitted = true; s.RefitAt = 0f; s.Good = false; // (a refit after a load that fails leaves no old centres behind)
            if (s.Sclera < 0 || verts.count <= 0 || verts.stride != 12) return;
            var pos = new Vector3[verts.count];
            verts.GetData(pos); // one read-back per skin
            Vector3 sl = Vector3.zero, sr = Vector3.zero, cl = Vector3.zero, cr = Vector3.zero;
            int nl = 0, nr = 0, ml = 0, mr = 0;
            foreach (int sub in new[] { s.Sclera, s.Cornea })
            {
                if (sub < 0) continue;
                var seen = new HashSet<int>();
                foreach (int i in mesh.GetIndices(sub))
                {
                    if (i < 0 || i >= pos.Length || !seen.Add(i)) continue;
                    var p = pos[i] + offset;
                    bool left = (p - s.LEye.position).sqrMagnitude < (p - s.REye.position).sqrMagnitude;
                    if (sub == s.Sclera) { if (left) { sl += p; nl++; } else { sr += p; nr++; } }
                    else if (left) { cl += p; ml++; } else { cr += p; mr++; }
                }
            }
            if (nl == 0 || nr == 0) { _log.LogWarning("SkinShader eyes: " + who + ": eye whites not found per eye: no socket shade" + Refit(s)); return; }
            Vector3 centreL = sl / nl, centreR = sr / nr;
            s.OffL = s.LEye.InverseTransformPoint(centreL); s.OffR = s.REye.InverseTransformPoint(centreR);
            if (ml > 0) s.AxisL = s.LEye.InverseTransformDirection((cl / ml - centreL).normalized);
            if (mr > 0) s.AxisR = s.REye.InverseTransformDirection((cr / mr - centreR).normalized);
            // v0.7 cornea domes: centre = the cornea apex minus 7.8 mm (a real cornea's radius) along the axis; no cornea = the eyeball
            s.DomeL = s.OffL; s.DomeR = s.OffR;
            if (s.Cornea >= 0)
            {
                Vector3 axL = s.LEye.TransformDirection(s.AxisL), axR = s.REye.TransformDirection(s.AxisR);
                float apL = float.MinValue, apR = float.MinValue;
                foreach (int i in mesh.GetIndices(s.Cornea))
                {
                    if (i < 0 || i >= pos.Length) continue;
                    var p = pos[i] + offset;
                    if ((p - s.LEye.position).sqrMagnitude < (p - s.REye.position).sqrMagnitude) apL = Mathf.Max(apL, Vector3.Dot(p - centreL, axL));
                    else apR = Mathf.Max(apR, Vector3.Dot(p - centreR, axR));
                }
                if (apL > 0.0078f) s.DomeL = s.LEye.InverseTransformPoint(centreL + axL * (apL - 0.0078f));
                if (apR > 0.0078f) s.DomeR = s.REye.InverseTransformPoint(centreR + axR * (apR - 0.0078f));
            }
            // v0.7 (iris depth question): where VaM's iris and cornea sit along the left eye's axis, from the eyeball centre
            try
            {
                Vector3 ax = (ml > 0 ? (cl / ml - centreL) : s.LEye.forward).normalized;
                float rad = 0f, apex = float.MinValue, irisSum = 0f; int nIris = 0, nRad = 0;
                foreach (int i in mesh.GetIndices(s.Sclera)) { if (i < 0 || i >= pos.Length) continue; var p = pos[i] + offset; if ((p - s.LEye.position).sqrMagnitude > (p - s.REye.position).sqrMagnitude) continue; rad += (p - centreL).magnitude; nRad++; }
                if (s.Cornea >= 0) foreach (int i in mesh.GetIndices(s.Cornea)) { if (i < 0 || i >= pos.Length) continue; var p = pos[i] + offset; if ((p - s.LEye.position).sqrMagnitude > (p - s.REye.position).sqrMagnitude) continue; apex = Mathf.Max(apex, Vector3.Dot(p - centreL, ax)); }
                if (s.Iris >= 0) foreach (int i in mesh.GetIndices(s.Iris)) { if (i < 0 || i >= pos.Length) continue; var p = pos[i] + offset; if ((p - s.LEye.position).sqrMagnitude > (p - s.REye.position).sqrMagnitude) continue; irisSum += Vector3.Dot(p - centreL, ax); nIris++; }
                _log.LogInfo("SkinShader eyes: " + who + " left eye geometry: eyeball radius " + (nRad > 0 ? rad / nRad * 1000f : 0f).ToString("F1") + " mm, iris at " +
                    (nIris > 0 ? irisSum / nIris * 1000f : float.NaN).ToString("F1") + " mm, cornea apex at " + (apex > float.MinValue ? apex * 1000f : float.NaN).ToString("F1") + " mm along the gaze from the centre");
            }
            catch (Exception e) { _log.LogWarning("SkinShader eyes: eye geometry log: " + e.Message); }
            s.Good = true;
            _log.LogInfo("SkinShader eyes: " + who + " eyeball centres " + (Vector3.Distance(centreL, s.LEye.position) * 1000f).ToString("F1") + " / " +
                (Vector3.Distance(centreR, s.REye.position) * 1000f).ToString("F1") + " mm from the eye bones, axes " +
                Vector3.Angle(s.LEye.TransformDirection(s.AxisL), s.LEye.forward).ToString("F1") + " / " + Vector3.Angle(s.REye.TransformDirection(s.AxisR), s.REye.forward).ToString("F1") +
                " deg from their forward, eye centres " + (Vector3.Distance(centreL, centreR) * 1000f).ToString("F0") + " mm apart" +
                (Mathf.Max(Vector3.Distance(centreL, s.LEye.position), Vector3.Distance(centreR, s.REye.position)) > 0.03f ? Refit(s) : ""));
        }

        // the fit may have seen a skin VaM had not posed yet (a Person added or changed in play): again after 1, 2, 4, 8 and 16 s, then as it is
        private static string Refit(Skin s)
        {
            if (s.Refits >= 5) return "";
            s.RefitAt = Time.unscaledTime + (1 << s.Refits++);
            return ", fitted again in " + (1 << (s.Refits - 1)) + " s";
        }

        // a zone VaM itself draws right now (enabled, its material there, not hidden: a looks item with its own eyes hides VaM's
        // cornea / sclera with VaM's hide shader Custom/Discard while materialsEnabled stays true)
        private static bool Drawn(DAZSkinV2 skin, int i)
        {
            if (i < 0 || i >= skin.GPUmaterials.Length || skin.GPUmaterials[i] == null || skin.materialsEnabled == null || i >= skin.materialsEnabled.Length || !skin.materialsEnabled[i]) return false;
            var sh = skin.GPUmaterials[i].shader;
            if (!_discardLooked) { _discard = Shader.Find("Custom/Discard"); _discardLooked = true; } // VaM's hide shader, found once (re-look a)
            return sh != null && (_discard == null || sh != _discard);
        }
        private static Shader _discard; private static bool _discardLooked;

        private static void DrawZone(Mesh mesh, Matrix4x4 m, Material mat, int layer, int sub, ComputeBuffer verts, ComputeBuffer normals, bool receiveShadows)
        {
            mat.SetBuffer("verts", verts); mat.SetBuffer("normals", normals);
            Graphics.DrawMesh(mesh, m, mat, layer, null, sub, null, false, receiveShadows);
        }

        private Skin Prepare(DAZSkinV2 skin)
        {
            var names = skin.materialNames;
            if (names == null) return null;
            var s = new Skin();
            for (int i = 0; i < names.Length; i++) { if (names[i] == "Cornea") s.Cornea = i; else if (names[i] == "Sclera") s.Sclera = i; else if (names[i] == "Irises") s.Iris = i; }
            if (s.Cornea < 0 && s.Sclera < 0) return null; // not a body skin with VaM's built-in eyes
            s.Wet = new Material(_wet) { name = "VamPerfEyeWet" }; s.WetSclera = new Material(_wet) { name = "VamPerfEyeWetSclera" };
            s.Socket = new Material(_socket) { name = "VamPerfEyeSocket" };
            var atom = skin.GetComponentInParent<Atom>();
            var cs = atom != null ? atom.GetComponentInChildren<DAZCharacterSelector>(true) : null;
            if (cs != null && cs.rootBones != null)
            {
                var l = cs.rootBones.GetDAZBone("lEye"); var r = cs.rootBones.GetDAZBone("rEye");
                s.LEye = l != null ? l.transform : null; s.REye = r != null ? r.transform : null;
            }
            if (s.LEye != null && !s.Looked)
            {
                s.Looked = true; // once per skin: is the bone's forward the gaze? (angle to the head's forward)
                var head = cs.rootBones.GetDAZBone("head");
                if (head != null) _log.LogInfo("SkinShader eyes: " + (atom != null ? atom.uid : "?") + " eye zones cornea " + s.Cornea + " / sclera " + s.Sclera +
                    ", left eye forward vs head forward " + Vector3.Angle(s.LEye.forward, head.transform.forward).ToString("F1") + " deg");
            }
            return s;
        }

        public void Dispose()
        {
            if (_on == this) _on = null;
            Camera.onPreRender -= PreRender;
            if (_testLamp != null) UnityEngine.Object.Destroy(_testLamp);
            if (_harmony != null) _harmony.UnpatchSelf();
            foreach (var s in _skins.Values) if (s != null) { UnityEngine.Object.Destroy(s.Wet); UnityEngine.Object.Destroy(s.WetSclera); UnityEngine.Object.Destroy(s.Socket); }
            _skins.Clear();
            Shader.SetGlobalFloat(WetId, 0f); Shader.SetGlobalFloat(SocketId, 0f);
        }

        // v0.7: Unity does not run the per-light passes of our overlay draw reliably (debug view: only patches, and a light made
        // right before a render, like the profiler's test lamp, never), so the film lights itself in its base pass: before every
        // camera render the 4 strongest lights at each Person's eyes (Unity's falloff, spot cone at the eyes) go to its materials.
        private static readonly int LightPosId = Shader.PropertyToID("_VamPerfEyeLightPos"), LightColId = Shader.PropertyToID("_VamPerfEyeLightCol");
        private readonly Vector4[] _lp = new Vector4[4], _lc = new Vector4[4];
        private readonly float[] _score = new float[4];
        private static readonly LightType[] Types = { LightType.Point, LightType.Spot, LightType.Directional };
        private readonly List<Light> _lights = new List<Light>(); // the lights on _lightsLayer, looked up twice a second (Light.GetLights makes a new array per call)
        private int _lightsLayer = -1; private float _lightsNext;
        private void PreRender(Camera cam)
        {
            if (_wetAmount <= 0f || _skins.Count == 0) return;
            try
            {
                foreach (var s in _skins.Values)
                {
                    if (s == null || !s.Good || s.LEye == null || s.REye == null) continue;
                    Vector3 at = (s.LEye.position + s.REye.position) * 0.5f;
                    for (int k = 0; k < 4; k++) { _lp[k] = Vector4.zero; _lc[k] = Vector4.zero; _score[k] = 0f; }
                    if (s.Layer != _lightsLayer || Time.unscaledTime >= _lightsNext)
                    {
                        _lights.Clear(); _lightsLayer = s.Layer; _lightsNext = Time.unscaledTime + 0.5f;
                        foreach (var type in Types) _lights.AddRange(Light.GetLights(type, s.Layer));
                    }
                    foreach (var l in _lights)
                    {
                        if (l == null || !l.isActiveAndEnabled || l.intensity <= 0f) continue;
                        var type = l.type;
                        Color c = (l.color * l.intensity).linear;
                        float w = 1f; Vector4 pos;
                        if (type == LightType.Directional) { var fw = -l.transform.forward; pos = new Vector4(fw.x, fw.y, fw.z, 0f); }
                        else
                        {
                            Vector3 d = at - l.transform.position;
                            float q = d.sqrMagnitude / Mathf.Max(l.range * l.range, 1e-6f);
                            if (q >= 1f) continue;
                            w = 1f / (1f + 25f * q) * Mathf.Clamp01((1f - q) * 5f); // Unity's point falloff, faded to 0 at the range
                            if (type == LightType.Spot)
                            {
                                float cosA = Vector3.Dot(l.transform.forward, d.normalized), cosOut = Mathf.Cos(l.spotAngle * 0.5f * Mathf.Deg2Rad);
                                w *= Mathf.Clamp01((cosA - cosOut) / Mathf.Max(1f - cosOut, 1e-4f) * 4f);
                            }
                            pos = new Vector4(l.transform.position.x, l.transform.position.y, l.transform.position.z, l.range);
                        }
                        float score = (c.r + c.g + c.b) * w;
                        int slot = -1;
                        for (int k = 0; k < 4; k++) if (score > _score[k] && (slot < 0 || _score[k] < _score[slot])) slot = k;
                        if (slot < 0) continue;
                        _score[slot] = score; _lp[slot] = pos; _lc[slot] = new Vector4(c.r * w, c.g * w, c.b * w, 0f);
                    }
                    if (!s.LightsTold) { s.LightsTold = true; _log.LogInfo("SkinShader eyes: wet film lights at the eyes (layer " + s.Layer + "): " + string.Format("{0:F3} / {1:F3} / {2:F3} / {3:F3}", _score[0], _score[1], _score[2], _score[3]) + " (colour x falloff, 0 = none)"); }
                    s.Wet.SetVectorArray(LightPosId, _lp); s.Wet.SetVectorArray(LightColId, _lc);
                    s.WetSclera.SetVectorArray(LightPosId, _lp); s.WetSclera.SetVectorArray(LightColId, _lc);
                }
            }
            catch (Exception e) { _wetAmount = 0f; Shader.SetGlobalFloat(WetId, 0f); _log.LogError("SkinShader eyes: wet eyes off for this session: " + e); }
        }

        private GameObject _testLamp;
        /// <summary>Test only ([Test] EyeLampSeconds): a lamp 1 m in front of the first fitted Person's eyes along its gaze, 30 cm up.</summary>
        public void PlaceTestLamp()
        {
            foreach (var s in _skins.Values)
            {
                if (s == null || !s.Good || s.LEye == null || s.REye == null) continue;
                Vector3 eyes = (s.LEye.position + s.REye.position) * 0.5f, fwd = s.LEye.TransformDirection(s.AxisL);
                if (_testLamp == null) _testLamp = new GameObject("VamPerfTestEyeLamp");
                _testLamp.transform.position = eyes + fwd * 1f + Vector3.up * 0.3f;
                var l = _testLamp.GetComponent<Light>() ?? _testLamp.AddComponent<Light>();
                l.type = LightType.Point; l.range = 3f; l.intensity = 3f; l.color = new Color(1f, 0.97f, 0.92f); l.shadows = LightShadows.None; l.renderMode = LightRenderMode.ForcePixel;
                foreach (var o in _skins.Values) if (o != null) o.LightsTold = false; // log the film's lights once more
                _log.LogInfo("SkinShader eyes: test lamp placed at " + _testLamp.transform.position.ToString("F3") + " (1 m along the gaze, 0.3 m up)");
                return;
            }
            _log.LogWarning("SkinShader eyes: test lamp: no fitted eye yet (Wet eyes or Eye socket shadow must be on)");
        }

        /// <summary>Forget skins VaM destroyed (scene loads), and fit every eye again: VaM reuses Persons across scenes with other
        /// eye morphs, and a fit made during a load may have seen a skin not posed yet.</summary>
        public void Prune()
        {
            foreach (var kv in _skins) if (kv.Key != null && kv.Value != null) { kv.Value.Fitted = false; kv.Value.Refits = 0; }
            var dead = new List<DAZSkinV2>();
            foreach (var kv in _skins) if (kv.Key == null) dead.Add(kv.Key);
            foreach (var k in dead) { var s = _skins[k]; if (s != null) { UnityEngine.Object.Destroy(s.Wet); UnityEngine.Object.Destroy(s.WetSclera); UnityEngine.Object.Destroy(s.Socket); } _skins.Remove(k); }
        }
    }
}
