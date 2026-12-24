using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using VamPerf.PackageIndex;
using GPHairPhysics = GPUTools.Hair.Scripts.Runtime.Physics.GPHairPhysics;
using HairRender = GPUTools.Hair.Scripts.Runtime.Render.HairRender;

namespace VamPerf.PersonLOD
{
    /// <summary>
    /// Part "TightBounds": realistic bounding boxes on everything a Person draws.
    /// VaM gives every skin mesh (DAZSkinV2) and every wrapped item (DAZSkinWrap: clothing, hair scalps, lashes, eye items)
    /// a 10 km box and simulated hair (GPUTools HairRender) a 20 km box, so Unity never culls them: every pixel light of the
    /// scene runs its pass over them and every shadowed light renders them into its shadow map, wherever the Person is.
    /// Here each of those meshes gets, every frame, the box around the Person's bones plus a margin (skin: SkinMarginCm,
    /// items and hair: ItemMarginCm for long hair and loose clothing). Unity then leaves out the lights and shadow-map
    /// renders that cannot reach the Person, and the Person itself when it is out of view.
    /// The box is set right before VaM queues its draw calls (prefix on DAZSkinV2.DrawMeshGPU / DrawMesh and
    /// DAZSkinWrap.DrawMeshGPU / DrawMesh: Graphics.DrawMesh takes the mesh bounds at the call) and, for simulated hair,
    /// right after HairRender.Dispatch (VaM sets its own box there every frame). Items VaM draws "from a bone" already get
    /// a small box from VaM and are left alone, and so is simulated clothing that may detach (it can lie far from the Person).
    /// Runtime only: just Mesh.bounds of VaM's runtime meshes changes; VaM's own
    /// value (saved at the first touch) goes back when the part is switched off or the plugin is destroyed.
    /// Verified (light-room scene + Scene B): regions 1.00 with the boxes on VaM's skin and on ours.
    /// </summary>
    internal static class PersonBounds
    {
        public static bool On;
        public static float SkinMarginCm = 30f;   // around the bones' box, x the Person's scale (skull top, fingertips, heels, belly)
        public static float ItemMarginCm = 60f;   // wrapped items and simulated hair: long hair, loose clothing

        // the rig a mesh belongs to is read at every draw, never remembered: VaM re-assigns DAZSkinWrap.skin and the
        // selected character (also to placeholder characters that sit unposed at the origin)
        private sealed class Entry { public Mesh Mesh; public Bounds Original; public DAZCharacterSelector Selector; public bool Looked; public int Frame = -1; public bool OwnBounds; public ClothSimControl[] Sims; }
        private sealed class BoneBox { public Transform[] Bones; public Transform Root; public int Frame = -1; public Vector3 Min, Max; public float Scale = 1f; public bool Valid; }
        private static readonly Dictionary<DAZSkinV2, Entry> Skins = new Dictionary<DAZSkinV2, Entry>();
        private static readonly Dictionary<DAZSkinWrap, Entry> Wraps = new Dictionary<DAZSkinWrap, Entry>();
        private static readonly Dictionary<HairRender, Entry> Hairs = new Dictionary<HairRender, Entry>();
        private static readonly Dictionary<DAZBones, BoneBox> Boxes = new Dictionary<DAZBones, BoneBox>();
        private static FieldInfo _hairMesh, _wrapMesh, _simEnabled, _allowDetach;
        private static ManualLogSource _log;
        private static bool _failed;
        public static bool Failed { get { return _failed; } }
        public static bool SkinHook, HairHook;    // VaM's skin / hair draw was as expected and is patched: without them the parts do nothing
        public static VamPerf.Shared.ModuleStatus Status;

        /// <summary>Patches VaM's draw methods (signature-checked). The prefixes do nothing while the part is off.</summary>
        public static void Install(Harmony harmony, ManualLogSource log)
        {
            _log = log;
            _wrapMesh = AccessTools.Field(typeof(DAZSkinWrap), "mesh");
            _hairMesh = AccessTools.Field(typeof(HairRender), "mesh");
            _simEnabled = AccessTools.Field(typeof(ClothSimControl), "simEnabledJSON");
            _allowDetach = AccessTools.Field(typeof(ClothSimControl), "allowDetachJSON");
            int n = Patch(harmony, typeof(DAZSkinV2), "DrawMeshGPU", Type.EmptyTypes, nameof(PreSkin), false);
            SkinHook = n > 0;
            n += Patch(harmony, typeof(DAZSkinV2), "DrawMesh", Type.EmptyTypes, nameof(PreSkin), false);
            if (_wrapMesh != null && _wrapMesh.FieldType == typeof(Mesh))
            {
                n += Patch(harmony, typeof(DAZSkinWrap), "DrawMeshGPU", new[] { typeof(bool) }, nameof(PreWrap), false);
                n += Patch(harmony, typeof(DAZSkinWrap), "DrawMesh", Type.EmptyTypes, nameof(PreWrap), false);
            }
            else log.LogWarning("Compat: DAZSkinWrap.mesh not found: clothing and hair items keep VaM's bounds");
            if (_hairMesh != null && _hairMesh.FieldType == typeof(Mesh))
                n += (HairHook = Patch(harmony, typeof(HairRender), "Dispatch", Type.EmptyTypes, nameof(PostHair), true) > 0) ? 1 : 0;
            else log.LogWarning("Compat: HairRender.mesh not found: simulated hair keeps VaM's bounds");
            // hair LOD: a physics step of one simulated hair can be left out (HairLod decides)
            n += Patch(harmony, typeof(GPHairPhysics), "FixedDispatch", Type.EmptyTypes, nameof(PreHairPhysics), false);
            log.LogInfo("Person hooks: " + n + " of 6 methods patched");
        }

        private static int Patch(Harmony harmony, Type type, string name, Type[] args, string ours, bool postfix)
        {
            var m = Compat.Find(_log, type, name, typeof(void), args);
            if (m == null || m.IsStatic) return 0;
            try
            {
                var hm = new HarmonyMethod(typeof(PersonBounds).GetMethod(ours, BindingFlags.Static | BindingFlags.NonPublic));
                if (postfix) harmony.Patch(m, null, hm); else harmony.Patch(m, hm);
                return 1;
            }
            catch (Exception e) { _log.LogWarning(type.Name + "." + name + " not patched: " + e.Message); return 0; }
        }

        /// <summary>The box around a Person's bones (no margin), computed once per frame per rig.</summary>
        public static bool BonesBox(DAZBones root, out Vector3 min, out Vector3 max, out float scale)
        {
            min = max = Vector3.zero; scale = 1f;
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
                Vector3 lo = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), hi = -lo;
                var bones = b.Bones;
                for (int i = 0; i < bones.Length; i++)
                {
                    if (bones[i] == null) continue;
                    Vector3 p = bones[i].position;
                    lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p);
                }
                b.Valid = lo.x <= hi.x;
                b.Min = lo; b.Max = hi;
                Vector3 s = b.Root != null ? b.Root.lossyScale : Vector3.one;
                b.Scale = Mathf.Max(1f, Mathf.Max(Mathf.Abs(s.x), Mathf.Max(Mathf.Abs(s.y), Mathf.Abs(s.z))));
            }
            min = b.Min; max = b.Max; scale = b.Scale;
            return b.Valid;
        }

        private static bool Box(DAZBones root, float marginCm, out Bounds world)
        {
            world = new Bounds();
            Vector3 min, max; float scale;
            if (!BonesBox(root, out min, out max, out scale)) return false;
            float m = marginCm * 0.01f * scale;
            world.SetMinMax(min - new Vector3(m, m, m), max + new Vector3(m, m, m));
            return true;
        }

        // runs right before VaM's Graphics.DrawMesh calls for this skin
        private static void PreSkin(DAZSkinV2 __instance)
        {
            if (_failed) return;
            try
            {
                TessDistance.OnSkinDraw(__instance);
                SmoothPlain.OnSkinDraw(__instance);
                if (!On) return;
                Entry e;
                if (!Skins.TryGetValue(__instance, out e))
                {
                    var mesh = __instance.GetMesh();
                    if (mesh == null || __instance.root == null) return;
                    e = new Entry { Mesh = mesh, Original = mesh.bounds };
                    Skins[__instance] = e;
                }
                int frame = Time.frameCount;
                if (e.Frame == frame || e.Mesh == null) return;
                Bounds world;
                if (!Box(__instance.root, SkinMarginCm, out world)) return;
                e.Frame = frame;
                // VaM draws with the identity matrix + drawOffset, so the mesh's own space is world space minus that offset
                e.Mesh.bounds = new Bounds(world.center - __instance.drawOffset, world.size);
            }
            catch (Exception ex) { Fail(ex); }
        }

        // the same for a wrapped item (clothing, hair scalp, lashes...): it is drawn with the identity matrix, in world space
        private static void PreWrap(DAZSkinWrap __instance)
        {
            if (_failed || !On) return;
            try
            {
                Entry e;
                if (!Wraps.TryGetValue(__instance, out e))
                {
                    var mesh = _wrapMesh.GetValue(__instance) as Mesh;
                    if (mesh == null || __instance.skin == null || __instance.skin.root == null) return;
                    // items VaM draws "from a bone" get VaM's own small box inside its draw method: leave those alone
                    e = new Entry { Mesh = mesh, Original = mesh.bounds, OwnBounds = __instance.dazMesh != null && __instance.dazMesh.drawFromBone != null };
                    var item = __instance.GetComponentInParent<DAZClothingItem>();
                    e.Sims = item != null ? item.GetComponentsInChildren<ClothSimControl>(true) : new ClothSimControl[0];
                    Wraps[__instance] = e;
                }
                int frame = Time.frameCount;
                if (e.Frame == frame || e.Mesh == null || e.OwnBounds) return;
                if (MayDetach(e.Sims))
                {
                    // for good: what has come off stays off when the user switches detaching off again
                    e.OwnBounds = true; e.Frame = -1; e.Mesh.bounds = e.Original;
                    return;
                }
                // the skin this item follows right now (it is drawn where that skin's rig is)
                var skin = __instance.skin;
                Bounds world;
                if (skin == null || !Box(skin.root, ItemMarginCm, out world)) return;
                e.Frame = frame;
                e.Mesh.bounds = world;
            }
            catch (Exception ex) { Fail(ex); }
        }

        // is any cloth simulation of this item running with VaM's "allowDetach" on (not readable = assume so)
        private static bool MayDetach(ClothSimControl[] sims)
        {
            foreach (var s in sims)
                if (s != null && (_simEnabled == null || _allowDetach == null || (IsOn(_simEnabled, s) && IsOn(_allowDetach, s)))) return true;
            return false;
        }

        private static bool IsOn(FieldInfo field, ClothSimControl sim) { var j = field.GetValue(sim) as JSONStorableBool; return j != null && j.val; }

        // simulated hair: a MeshRenderer whose mesh gets VaM's box (stored in the hair asset, 20 km) in every
        // HairRender.Dispatch; right after that it gets the Person's box, in the renderer's own space
        private static void PostHair(HairRender __instance)
        {
            if (_failed) return;
            try
            {
                HairLod.OnHairDispatch(__instance);
                if (!On) return;
                Entry e;
                if (!Hairs.TryGetValue(__instance, out e))
                {
                    var mesh = _hairMesh.GetValue(__instance) as Mesh;
                    if (mesh == null) return;
                    e = new Entry { Mesh = mesh, Original = mesh.bounds };
                    Hairs[__instance] = e;
                }
                if (e.Mesh == null) return;
                if (!e.Looked)
                {
                    // the Person this hair is on, looked up once; hair that is not on a Person keeps VaM's box
                    e.Looked = true;
                    var atom = __instance.GetComponentInParent<Atom>();
                    e.Selector = atom != null ? atom.GetComponentInChildren<DAZCharacterSelector>(true) : null;
                }
                if (e.Selector == null) return;
                // the character that is selected right now (VaM's own box, set a moment ago, stays if there is none)
                var character = e.Selector.selectedCharacter;
                var skin = character != null ? character.skin : null;
                Bounds world;
                if (skin == null || !Box(skin.root, ItemMarginCm, out world)) return;
                e.Frame = Time.frameCount;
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
            catch (Exception ex) { Fail(ex); }
        }

        private static bool PreHairPhysics(GPHairPhysics __instance)
        {
            if (_failed) return true;
            try { return HairLod.OnFixedDispatch(__instance); }
            catch (Exception ex) { Fail(ex); return true; }
        }

        // any error: stop for this session and give everything back, never break VaM's drawing
        private static void Fail(Exception ex)
        {
            _failed = true;
            if (_log != null) _log.LogError("PersonLOD stopped for this session: " + ex);
            try { RestoreAll(); } catch { }
            try { TessDistance.RestoreAll(); } catch { }
            try { HairLod.RestoreAll(); } catch { }
            if (Status == null) return;
            string why = "Stopped for this session after an error, VaM's own values are back: " + ex.Message;
            if (On) Status.Part("TightBounds", VamPerf.Shared.ModuleStatus.Failed, why);
            if (TessDistance.On) Status.Part("TessellationByDistance", VamPerf.Shared.ModuleStatus.Failed, why);
            if (HairLod.On) Status.Part("HairLOD", VamPerf.Shared.ModuleStatus.Failed, why);
            if (SmoothPlain.On) Status.Part("SmoothPlainZones", VamPerf.Shared.ModuleStatus.Failed, why);
            Status.Set(VamPerf.Shared.ModuleStatus.Failed, why);
        }

        /// <summary>VaM's own bounds back on every mesh we touched (part switched off, plugin destroyed).</summary>
        public static void RestoreAll()
        {
            int n = 0;
            foreach (var e in Skins.Values) if (e.Mesh != null && e.Frame >= 0) { e.Mesh.bounds = e.Original; n++; }
            foreach (var e in Wraps.Values) if (e.Mesh != null && e.Frame >= 0) { e.Mesh.bounds = e.Original; n++; }
            foreach (var e in Hairs.Values) if (e.Mesh != null && e.Frame >= 0) { e.Mesh.bounds = e.Original; n++; }
            if (n > 0 && _log != null) _log.LogInfo("TightBounds: VaM's bounds back on " + n + " meshes");
            Skins.Clear(); Wraps.Clear(); Hairs.Clear(); Boxes.Clear();
        }

        /// <summary>Drops the entries of skins, items, hair and rigs that VaM has destroyed (scene load, character change).</summary>
        public static int Prune() { return Dead(Skins) + Dead(Wraps) + Dead(Hairs) + Dead(Boxes); }

        // removes the keys Unity has destroyed (their meshes went with them: nothing to give back)
        internal static int Dead<TKey, TValue>(Dictionary<TKey, TValue> table) where TKey : UnityEngine.Object
        {
            List<TKey> dead = null;
            foreach (var k in table.Keys) if ((UnityEngine.Object)k == null) (dead ?? (dead = new List<TKey>())).Add(k);
            if (dead == null) return 0;
            foreach (var k in dead) table.Remove(k);
            return dead.Count;
        }

        /// <summary>For the state log: how many meshes carry our box right now.</summary>
        public static string State()
        {
            int frame = Time.frameCount, s = 0, w = 0, h = 0;
            foreach (var e in Skins.Values) if (e.Frame >= frame - 1) s++;
            foreach (var e in Wraps.Values) if (e.Frame >= frame - 1) w++;
            foreach (var e in Hairs.Values) if (e.Frame >= frame - 1) h++;
            return s + " skins, " + w + " wrapped items, " + h + " simulated-hair meshes boxed";
        }
    }
}
