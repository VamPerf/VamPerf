using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;
using HairRender = GPUTools.Hair.Scripts.Runtime.Render.HairRender;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Test, off by default : realistic bounds on a Person's meshes.
    /// VaM gives every skin mesh (DAZSkinV2) and every wrapped item (DAZSkinWrap: clothing, hair and other items that
    /// follow the skin) a 10 km bounding box (mesh.bounds = 10000^3 around its transform), so Unity never culls them:
    /// every pixel light of the scene runs its pass over them and every shadowed light renders them into its shadow
    /// map, wherever the Person is. Modes (config SkinBounds):
    ///   Bones  = the skin meshes get, every frame, the box around the Person's bones + SkinBoundsMarginCm;
    ///   All    = the same, and every wrapped item and every simulated-hair renderer (GPUTools HairRender: VaM gives it a
    ///            20 km box) gets that box with SkinBoundsWrapMarginCm (long hair, loose clothing);
    ///   Survey = nothing is changed, only the log below (what bounds VaM itself uses).
    /// The box is set right before VaM queues its draw calls (prefix on DAZSkinV2.DrawMeshGPU / DrawMesh and
    /// DAZSkinWrap.DrawMeshGPU / DrawMesh; Graphics.DrawMesh takes the mesh bounds at the call; for simulated hair a
    /// postfix on HairRender.Dispatch, which sets VaM's box every frame). Unity then leaves out
    /// the lights and shadow-map renders that cannot reach the mesh, and the mesh itself when it is out of view.
    /// Runtime only: only Mesh.bounds of VaM's runtime meshes changes; VaM's own value (saved at the first touch) goes
    /// back when the plugin is destroyed. Independent of the skin shader.
    /// Log, SkinBoundsLogSeconds after a load, per Person: each skin and each wrapped item with its box and the lights
    /// that reach it / are culled (box test), and a survey of the Person's Unity renderers (sim hair, sim clothing...)
    /// with the bounds they have.
    /// To check: ViewShots with the test on vs off must be identical (no lost light at the edge of a light's range,
    /// nothing cut off at the edge of the view).
    /// </summary>
    internal static class SkinBoundsTest
    {
        public static string Mode = "";           // "" = off, "Bones", "All", "Survey"
        public static float MarginCm = 30f;       // skin: around the bones' box, x the Person's scale (skull top, fingertips, heels, belly)
        public static float WrapMarginCm = 60f;   // wrapped items: long hair, loose clothing
        public static float LogAfter = 20f;

        private sealed class Entry { public Mesh Mesh; public Bounds Original, World; public DAZBones Root; public int Frame = -1; public bool OwnBounds; }
        private sealed class BoneBox { public Transform[] Bones; public Transform Root; public int Frame = -1; public Vector3 Min, Max; public float Scale = 1f; public bool Valid; }
        private static readonly Dictionary<DAZSkinV2, Entry> Skins = new Dictionary<DAZSkinV2, Entry>();
        private static readonly Dictionary<DAZSkinWrap, Entry> Wraps = new Dictionary<DAZSkinWrap, Entry>();
        private static readonly Dictionary<HairRender, Entry> Hairs = new Dictionary<HairRender, Entry>();
        private static readonly Dictionary<DAZBones, BoneBox> Boxes = new Dictionary<DAZBones, BoneBox>();
        private static readonly FieldInfo HairMesh = AccessTools.Field(typeof(HairRender), "mesh");
        private static readonly FieldInfo WrapMesh = AccessTools.Field(typeof(DAZSkinWrap), "mesh");
        private static readonly BepInEx.Logging.ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("VamPerf SkinBounds");
        private static bool _failed;

        public static bool On { get { return Mode == "Bones" || Mode == "All" || Mode == "Survey"; } }
        private static bool SetSkins { get { return Mode == "Bones" || Mode == "All"; } }
        private static bool SetWraps { get { return Mode == "All"; } }

        public static void Install(Harmony harmony)
        {
            if (!On) return;
            int n = 0;
            if (SetSkins) n += Patch(harmony, typeof(DAZSkinV2), "DrawMeshGPU", Type.EmptyTypes, nameof(PreSkin)) + Patch(harmony, typeof(DAZSkinV2), "DrawMesh", Type.EmptyTypes, nameof(PreSkin));
            if (SetWraps && WrapMesh != null)
                n += Patch(harmony, typeof(DAZSkinWrap), "DrawMeshGPU", new[] { typeof(bool) }, nameof(PreWrap)) + Patch(harmony, typeof(DAZSkinWrap), "DrawMesh", Type.EmptyTypes, nameof(PreWrap));
            if (SetWraps && WrapMesh == null) Log.LogWarning("DAZSkinWrap.mesh not found: wrapped items keep VaM's bounds");
            if (SetWraps && HairMesh != null) n += Patch(harmony, typeof(HairRender), "Dispatch", Type.EmptyTypes, nameof(PostHair), true);
            if (SetWraps && HairMesh == null) Log.LogWarning("HairRender.mesh not found: simulated hair keeps VaM's bounds");
            Log.LogInfo(string.Format(CultureInfo.InvariantCulture, "bounds test, mode {0}: skin = bones + {1:F0} cm, wrapped items and simulated hair = bones + {2:F0} cm, {3} methods patched", Mode, MarginCm, WrapMarginCm, n));
        }

        // compatibility rule: patch only what still looks as expected (instance method with these parameters)
        private static int Patch(Harmony harmony, Type type, string name, Type[] args, string prefix, bool postfix = false)
        {
            var m = AccessTools.Method(type, name, args);
            if (m == null || m.IsStatic) { Log.LogWarning(type.Name + "." + name + " not found: not patched"); return 0; }
            try
            {
                var hm = new HarmonyMethod(typeof(SkinBoundsTest).GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic));
                if (postfix) harmony.Patch(m, null, hm); else harmony.Patch(m, hm);
                return 1;
            }
            catch (Exception e) { Log.LogWarning(type.Name + "." + name + ": " + e.Message); return 0; }
        }

        // the box around a Person's bones, once per frame per rig (skin and wrapped items share it)
        private static bool BonesBox(DAZBones root, float marginCm, out Bounds world)
        {
            world = new Bounds();
            if (root == null) return false;
            BoneBox b;
            if (!Boxes.TryGetValue(root, out b))
            {
                var tf = new List<Transform>();
                if (root.dazBones != null) foreach (var bone in root.dazBones) if (bone != null) tf.Add(bone.transform);
                b = new BoneBox { Bones = tf.ToArray(), Root = root.transform };
                Boxes[root] = b;
            }
            int frame = Time.frameCount;
            if (b.Frame != frame)
            {
                b.Frame = frame;
                Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), max = -min;
                var bones = b.Bones;
                for (int i = 0; i < bones.Length; i++)
                {
                    if (bones[i] == null) continue;
                    Vector3 p = bones[i].position;
                    min = Vector3.Min(min, p); max = Vector3.Max(max, p);
                }
                b.Valid = min.x <= max.x;
                b.Min = min; b.Max = max;
                Vector3 s = b.Root != null ? b.Root.lossyScale : Vector3.one;
                b.Scale = Mathf.Max(1f, Mathf.Max(Mathf.Abs(s.x), Mathf.Max(Mathf.Abs(s.y), Mathf.Abs(s.z))));
            }
            if (!b.Valid) return false;
            float m = marginCm * 0.01f * b.Scale;
            world.SetMinMax(b.Min - new Vector3(m, m, m), b.Max + new Vector3(m, m, m));
            return true;
        }

        // runs right before VaM's Graphics.DrawMesh calls for this skin
        private static void PreSkin(DAZSkinV2 __instance)
        {
            if (_failed) return;
            try
            {
                Entry e;
                if (!Skins.TryGetValue(__instance, out e))
                {
                    var mesh = __instance.GetMesh();
                    if (mesh == null || __instance.root == null) return;
                    e = new Entry { Mesh = mesh, Original = mesh.bounds, Root = __instance.root };
                    Skins[__instance] = e;
                }
                int frame = Time.frameCount;
                if (e.Frame == frame || e.Mesh == null) return;
                Bounds world;
                if (!BonesBox(e.Root, MarginCm, out world)) return;
                e.Frame = frame; e.World = world;
                // VaM draws with the identity matrix + drawOffset, so the mesh's own space is world space minus that offset
                e.Mesh.bounds = new Bounds(world.center - __instance.drawOffset, world.size);
            }
            catch (Exception ex) { _failed = true; Log.LogError("bounds test stopped: " + ex); RestoreAll(); }
        }

        // the same for a wrapped item (clothing, hair item...): it is drawn with the identity matrix, in world space
        private static void PreWrap(DAZSkinWrap __instance)
        {
            if (_failed) return;
            try
            {
                Entry e;
                if (!Wraps.TryGetValue(__instance, out e))
                {
                    var mesh = WrapMesh.GetValue(__instance) as Mesh;
                    if (mesh == null || __instance.skin == null || __instance.skin.root == null) return;
                    // items VaM draws "from a bone" get VaM's own small box inside its draw method: leave those alone
                    e = new Entry { Mesh = mesh, Original = mesh.bounds, Root = __instance.skin.root, OwnBounds = __instance.dazMesh != null && __instance.dazMesh.drawFromBone != null };
                    Wraps[__instance] = e;
                }
                int frame = Time.frameCount;
                if (e.Frame == frame || e.Mesh == null || e.OwnBounds) return;
                Bounds world;
                if (!BonesBox(e.Root, WrapMarginCm, out world)) return;
                e.Frame = frame; e.World = world;
                e.Mesh.bounds = world;
            }
            catch (Exception ex) { _failed = true; Log.LogError("bounds test stopped: " + ex); RestoreAll(); }
        }

        // simulated hair: a MeshRenderer whose mesh gets VaM's box (stored in the hair asset, 20 km in Scene A) in every
        // HairRender.Dispatch; right after that it gets the Person's box, in the renderer's own space
        private static void PostHair(HairRender __instance)
        {
            if (_failed) return;
            try
            {
                Entry e;
                if (!Hairs.TryGetValue(__instance, out e))
                {
                    var mesh = HairMesh.GetValue(__instance) as Mesh;
                    if (mesh == null) return;
                    e = new Entry { Mesh = mesh, Original = mesh.bounds };
                    Hairs[__instance] = e;
                }
                if (e.Mesh == null) return;
                if (e.Root == null)
                {
                    // hair that is not on a Person keeps VaM's box
                    var atom = __instance.GetComponentInParent<Atom>();
                    var sel = atom != null ? atom.GetComponentInChildren<DAZCharacterSelector>(true) : null;
                    var skin = sel != null && sel.selectedCharacter != null ? sel.selectedCharacter.skin : null;
                    if (skin == null || skin.root == null) return;
                    e.Root = skin.root;
                }
                Bounds world;
                if (!BonesBox(e.Root, WrapMarginCm, out world)) return;
                e.Frame = Time.frameCount; e.World = world;
                // the box around the world box's 8 corners in the renderer's space (never smaller than the world box)
                Transform t = __instance.transform;
                Vector3 c = world.center, x = world.extents;
                Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), max = -min;
                for (int i = 0; i < 8; i++)
                {
                    Vector3 p = t.InverseTransformPoint(c + new Vector3((i & 1) != 0 ? x.x : -x.x, (i & 2) != 0 ? x.y : -x.y, (i & 4) != 0 ? x.z : -x.z));
                    min = Vector3.Min(min, p); max = Vector3.Max(max, p);
                }
                var local = new Bounds(); local.SetMinMax(min, max);
                e.Mesh.bounds = local;
            }
            catch (Exception ex) { _failed = true; Log.LogError("bounds test stopped: " + ex); RestoreAll(); }
        }

        public static void OnSceneLoaded()
        {
            if (On && ProfilerPlugin.Instance != null && LogAfter >= 0f) ProfilerPlugin.Instance.StartCoroutine(Report());
        }

        // VaM's own values of one simulated hair (GPUTools HairSettings on the renderer's parent): what a hair LOD can change
        private static string HairValues(HairRender hr)
        {
            if (hr == null || hr.transform.parent == null) return "";
            var hs = hr.transform.parent.GetComponent<GPUTools.Hair.Scripts.HairSettings>();
            if (hs == null || hs.LODSettings == null || hs.PhysicsSettings == null) return "";
            var lod = hs.LODSettings; var ph = hs.PhysicsSettings;
            var mesh = HairMesh != null ? HairMesh.GetValue(hr) as Mesh : null;
            return string.Format(CultureInfo.InvariantCulture,
                "; hair '{0}': fixed LOD {1}, strands per guide {2}, curve points {3}, width {4:F5}, LOD distance {5:F1}-{6:F1} m, sim {7} x{8} iterations, style mode {9}, {10} guide vertices",
                hs.name, lod.UseFixedSettings, lod.FixedDetail, lod.FixedDensity, lod.FixedWidth, lod.Distance.Min, lod.Distance.Max,
                ph.IsEnabled ? "on" : "off", ph.Iterations, ph.StyleMode, mesh != null ? mesh.vertexCount : 0);
        }

        // a mesh whose box is not VaM's 10 km one (someone gave it a real box)
        private static bool Small(Mesh mesh)
        {
            if (mesh == null) return false;
            Vector3 s = mesh.bounds.size;
            return Mathf.Max(s.x, Mathf.Max(s.y, s.z)) < 100f;
        }

        private static string V(Vector3 v) { return v.x.ToString("F2", CultureInfo.InvariantCulture) + " x " + v.y.ToString("F2", CultureInfo.InvariantCulture) + " x " + v.z.ToString("F2", CultureInfo.InvariantCulture); }

        // "8 of 13 lights reach, culled: a, b" for a world box
        private static string LightsFor(List<Light> lights, Bounds b, StringBuilder detail)
        {
            int reach = 0, pixel = 0;
            var culled = new List<string>();
            foreach (var l in lights)
            {
                if (l.type == LightType.Directional) continue;
                bool can = CanReach(l, b);
                var la = l.GetComponentInParent<Atom>();
                string name = la != null ? la.uid : l.name;
                pixel++; if (can) reach++; else culled.Add(name);
                if (detail != null)
                    detail.AppendFormat(CultureInfo.InvariantCulture, " [{0} {1} range {2:F1}{3} shadows {4}: {5:F2} m from the box -> {6}]", name, l.type, l.range,
                        l.type == LightType.Spot ? " cone " + l.spotAngle.ToString("F0", CultureInfo.InvariantCulture) : "", l.shadows != LightShadows.None, Mathf.Sqrt(b.SqrDistance(l.transform.position)), can ? "reaches" : "CULLED");
            }
            return reach + " of " + pixel + " point/spot lights reach it, culled: " + (culled.Count > 0 ? string.Join(", ", culled.ToArray()) : "none");
        }

        // per Person: skins, wrapped items and Unity renderers with their bounds, and which lights reach each box
        private static IEnumerator Report()
        {
            float until = Time.realtimeSinceStartup + LogAfter;
            while (Time.realtimeSinceStartup < until) yield return null;
            var inv = CultureInfo.InvariantCulture;
            var file = new StringBuilder();
            Say(file, string.Format(inv, "bounds report, mode {0}, skin margin {1:F0} cm, wrapped-item margin {2:F0} cm, {3:F0} s after the scene load", Mode, MarginCm, WrapMarginCm, LogAfter));
            var lights = new List<Light>();
            foreach (var l in UnityEngine.Object.FindObjectsOfType<Light>()) if (l.isActiveAndEnabled && l.intensity > 0f) lights.Add(l);
            foreach (var atom in SuperController.singleton.GetAtoms())
            {
                if (atom == null || atom.type != "Person" || !atom.on) continue;
                var sel = atom.GetComponentInChildren<DAZCharacterSelector>(true);
                var drawnSkin = sel != null && sel.selectedCharacter != null ? sel.selectedCharacter.skin : null;
                // the drawn skin
                if (drawnSkin != null)
                {
                    var mesh = drawnSkin.GetMesh();
                    Entry e; Skins.TryGetValue(drawnSkin, out e);
                    var detail = new StringBuilder();
                    string lightsText = e != null && e.Frame >= 0 ? LightsFor(lights, e.World, detail)
                        : Small(mesh) ? "box set by another module (PersonLOD); " + LightsFor(lights, new Bounds(mesh.bounds.center + drawnSkin.drawOffset, mesh.bounds.size), detail)
                        : "box not set (VaM's own bounds)";
                    Say(file, string.Format(inv, "{0} skin '{1}' ({2} materials): bounds now {3} m, VaM's own {4:F0} m; {5};{6}", atom.uid, drawnSkin.name, drawnSkin.numMaterials,
                        mesh != null ? V(mesh.bounds.size) : "no mesh", e != null ? e.Original.size.x : (Small(mesh) ? 10000f : (mesh != null ? mesh.bounds.size.x : 0f)), lightsText, detail));
                }
                // wrapped items that are drawn (clothing, hair items, ...)
                int nWrap = 0;
                foreach (var w in atom.GetComponentsInChildren<DAZSkinWrap>(false))
                {
                    if (!w.isActiveAndEnabled || !w.draw) continue;
                    nWrap++;
                    var mesh = WrapMesh != null ? WrapMesh.GetValue(w) as Mesh : null;
                    Entry e; Wraps.TryGetValue(w, out e);
                    string lightsText = e != null && e.Frame >= 0 ? LightsFor(lights, e.World, null)
                        : e != null && e.OwnBounds ? "drawn from a bone: VaM's own small box kept"
                        : Small(mesh) ? "box set by VaM (drawn from a bone) or another module (PersonLOD); " + LightsFor(lights, mesh.bounds, null)
                        : "box not set (VaM's own bounds)";
                    Say(file, string.Format(inv, "{0} wrapped item '{1}' ({2} verts, {3} materials, shadows {4}): bounds now {5} m, VaM's own {6:F0} m; {7}", atom.uid, w.name,
                        mesh != null ? mesh.vertexCount : 0, w.GPUmaterials != null ? w.GPUmaterials.Length : 0, w.dazMesh != null && w.dazMesh.castShadows,
                        mesh != null ? V(mesh.bounds.size) : "no mesh", e != null ? e.Original.size.x : (Small(mesh) ? 10000f : (mesh != null ? mesh.bounds.size.x : 0f)), lightsText));
                }
                // Unity renderers of the Person (sim hair, sim clothing, ...): what bounds do they have?
                int nRend = 0, nHuge = 0;
                var sb = new StringBuilder();
                foreach (var r in atom.GetComponentsInChildren<Renderer>(false))
                {
                    if (!r.enabled || !r.gameObject.activeInHierarchy) continue;
                    if (r is ParticleSystemRenderer || r is LineRenderer || r is TrailRenderer) continue;
                    if (r.sharedMaterial == null) continue;
                    nRend++;
                    Vector3 s = r.bounds.size;
                    float big = Mathf.Max(s.x, Mathf.Max(s.y, s.z));
                    bool huge = big > 5f;
                    if (huge) nHuge++;
                    var hr = r.GetComponent<HairRender>();
                    Entry he = null;
                    bool boxed = hr != null && ((Hairs.TryGetValue(hr, out he) && he.Frame >= 0) || !huge);
                    if (nRend <= 40)
                        sb.AppendFormat(inv, " [{0} '{1}'{6} {2} m{3}, shader {4}, shadows {5}{7}]", r.GetType().Name, r.name, V(s), huge ? " HUGE" : "",
                            r.sharedMaterial.shader != null ? r.sharedMaterial.shader.name : "-", r.shadowCastingMode, hr != null ? " (simulated hair)" : "",
                            (boxed ? "; " + LightsFor(lights, r.bounds, null) : "") + HairValues(hr));
                }
                Say(file, string.Format(inv, "{0}: {1} wrapped items drawn, {2} Unity renderers ({3} with bounds over 5 m):{4}", atom.uid, nWrap, nRend, nHuge, sb));
            }
            // own file, forced to the disk: BepInEx's log is overwritten by the next VaM start and a power cut within
            // seconds of a run zero-fills files that were only in the cache
            try
            {
                string path = System.IO.Path.Combine(ProfilerPlugin.OutDir, "skinbounds_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt");
                byte[] bytes = Encoding.UTF8.GetBytes(file.ToString());
                using (var fs = new System.IO.FileStream(path, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.Read))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush();
#pragma warning disable 618
                    FlushFileBuffers(fs.Handle); // the raw handle: FileStream.SafeFileHandle makes a second owner on VaM's old Mono (see SliderStore.cs)
#pragma warning restore 618
                }
            }
            catch (Exception ex) { Log.LogWarning("bounds report file: " + ex.Message); }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FlushFileBuffers(IntPtr handle);

        private static void Say(StringBuilder file, string line) { Log.LogInfo(line); file.AppendLine(line); }

        // conservative: true unless the light's range sphere or (spot) its cone misses the box for sure
        private static bool CanReach(Light l, Bounds b)
        {
            if (l.type == LightType.Directional || l.type == LightType.Area) return true;
            Vector3 p = l.transform.position;
            if (b.SqrDistance(p) > l.range * l.range) return false;
            if (l.type != LightType.Spot || b.Contains(p)) return true;
            Vector3 to = b.center - p;
            float d = to.magnitude, r = b.extents.magnitude;
            if (d <= r) return true;
            float half = l.spotAngle * 0.5f * Mathf.Deg2Rad + Mathf.Asin(r / d); // cone widened by the box's bounding sphere
            return half >= Mathf.PI * 0.5f || Vector3.Dot(l.transform.forward, to / d) >= Mathf.Cos(half);
        }

        /// <summary>VaM's own bounds back on every mesh we touched.</summary>
        public static void RestoreAll()
        {
            int n = 0;
            foreach (var e in Skins.Values) if (e.Mesh != null && e.Frame >= 0) { e.Mesh.bounds = e.Original; n++; }
            foreach (var e in Wraps.Values) if (e.Mesh != null && e.Frame >= 0) { e.Mesh.bounds = e.Original; n++; }
            foreach (var e in Hairs.Values) if (e.Mesh != null && e.Frame >= 0) { e.Mesh.bounds = e.Original; n++; }
            if (n > 0) Log.LogInfo("bounds test: VaM's bounds back on " + n + " meshes");
            Skins.Clear(); Wraps.Clear(); Hairs.Clear(); Boxes.Clear();
        }
    }
}
