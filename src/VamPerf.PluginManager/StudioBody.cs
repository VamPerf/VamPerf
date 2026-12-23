using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using SimpleJSON;
using UnityEngine;

namespace VamPerf.PluginManager
{
    /// <summary>
    /// Scene Studio op "body" (hub contract format 1): a snapshot of any atom's drawn meshes (Persons: skin + worn wrapped items;
    /// other atoms: their MeshRenderers / SkinnedMeshRenderers, unreadable meshes listed in "skipped") (clothing,
    /// scalps) for the hub's 3D stage. Positions are read back once from the GPU buffers VaM draws from (world space, per UV vertex,
    /// seams split), uv / triangles / materials from the meshes VaM draws. Files: studio_body_[atom].bin (N x 3 float position,
    /// N x 2 float uv, I x uint index), studio_body_[atom]_t[k].jpg (each distinct _MainTex), studio_body_[atom].json written LAST.
    /// </summary>
    public partial class PluginManagerPlugin
    {
        // looked up at the first body request: a static initialiser that throws on a patched VaM would stop all of PluginManager
        private static AccessTools.FieldRef<DAZSkinV2, bool> SkinSmoothing;
        private static AccessTools.FieldRef<DAZSkinV2, Mesh> SkinMesh;
        private static AccessTools.FieldRef<DAZSkinWrap, Mesh> WrapMesh;
        private static AccessTools.FieldRef<DAZSkinWrap, ComputeBuffer> WrapVerts;
        private static int _bodyRefs; // 0 not looked up, 1 ok, -1 missing
        private static bool BodyRefs()
        {
            if (_bodyRefs == 0)
                try
                {
                    SkinSmoothing = AccessTools.FieldRefAccess<DAZSkinV2, bool>("_useSmoothing");
                    SkinMesh = AccessTools.FieldRefAccess<DAZSkinV2, Mesh>("mesh");
                    WrapMesh = AccessTools.FieldRefAccess<DAZSkinWrap, Mesh>("mesh");
                    WrapVerts = AccessTools.FieldRefAccess<DAZSkinWrap, ComputeBuffer>("_drawVerticesBuffer");
                    _bodyRefs = 1;
                }
                catch (Exception) { _bodyRefs = -1; }
            return _bodyRefs > 0;
        }

        private const int BodyMaxVerts = 400000;
        // VaM's UI layers (UI 5, LoadUI 22, ScreenUI 23, GUI 24): never part of a body
        private const int UiLayers = (1 << 5) | (1 << 22) | (1 << 23) | (1 << 24);

        // one snapshot being collected: positions in world space, one uv per position, groups over the index list
        private sealed class BodyData
        {
            public readonly List<Vector3> Pos = new List<Vector3>(); public readonly List<Vector2> Uv = new List<Vector2>(); public readonly List<int> Idx = new List<int>();
            public readonly JSONArray Groups = new JSONArray(); public readonly Dictionary<Texture, int> TexIndex = new Dictionary<Texture, int>(); public readonly List<Texture> Tex = new List<Texture>();
            public readonly JSONArray Skipped = new JSONArray(); public int Parts;

            // a mesh already in world space (pos): one group per enabled submesh with a material
            public void Add(string prefix, Mesh mesh, Vector3[] pos, Vector2[] uv, Material[] mats, bool[] on)
            {
                int baseV = Pos.Count, n = mesh.vertexCount;
                for (int i = 0; i < n; i++) { Pos.Add(pos[i]); Uv.Add(uv != null && i < uv.Length ? uv[i] : Vector2.zero); }
                Parts++;
                for (int s = 0; s < mesh.subMeshCount; s++)
                {
                    var m = mats != null && s < mats.Length ? mats[s] : null;
                    if (m == null || (on != null && (s >= on.Length || !on[s]))) continue;
                    var tris = mesh.GetTriangles(s);
                    if (tris.Length == 0) continue;
                    var g = new JSONClass();
                    string mn = m.name.Replace(" (Instance)", "");
                    g["name"] = prefix == null ? mn : prefix + "/" + mn;
                    g["start"].AsInt = Idx.Count; g["count"].AsInt = tris.Length;
                    foreach (int t in tris) Idx.Add(baseV + t);
                    var tex = m.HasProperty("_MainTex") ? m.GetTexture("_MainTex") : null;
                    if (tex != null) { int k; if (!TexIndex.TryGetValue(tex, out k)) { k = Tex.Count; TexIndex[tex] = k; Tex.Add(tex); } g["tex"].AsInt = k; } // no "tex" key = untextured (VaM's SimpleJSON has no null)
                    var col = m.HasProperty("_Color") ? m.GetColor("_Color").linear : Color.white;
                    var ca = new JSONArray(); ca.Add(new JSONData(col.r)); ca.Add(new JSONData(col.g)); ca.Add(new JSONData(col.b)); g["color"] = ca;
                    Groups.Add(g);
                }
            }
        }

        private readonly HashSet<string> _bodyFull = new HashSet<string>(); // atoms with a full snapshot (textures written) in this VaM session

        // texSize 0 = shape only: bin + json, no textures (the hub keeps the last full snapshot's, same numbering)
        private string Body(Atom atom, int texSize)
        {
            var d = new BodyData();
            string err = atom.type == "Person" ? BodyPerson(atom, d) : BodyObjects(atom, d);
            if (err != null) return err;
            if (d.Pos.Count > BodyMaxVerts) return "body: too big (" + d.Pos.Count + " verts)";
            return BodyWrite(atom, d, texSize);
        }

        // a Person: the drawn skin + every drawn wrapped item, positions read back once from the GPU buffers VaM draws from
        private string BodyPerson(Atom atom, BodyData d)
        {
            if (!BodyRefs()) return "body: not supported on this VaM build";
            var sel = atom.GetComponentInChildren<DAZCharacterSelector>(true);
            var ch = sel != null ? sel.selectedCharacter : null;
            var skin = ch != null ? ch.skin : null;
            if (skin == null) return "body: the Person has no character";
            var buf = skin.delayDisplayOneFrame && skin.delayedVertsBuffer != null ? skin.delayedVertsBuffer
                : SkinSmoothing(skin) && skin.smoothedVertsBuffer != null ? skin.smoothedVertsBuffer : skin.rawVertsBuffer;
            if (!AddBuffered(d, null, SkinMesh(skin), buf, skin.drawOffset, skin.GPUmaterials, skin.materialsEnabled)) return "body: the skin is not drawn yet";
            foreach (var w in atom.GetComponentsInChildren<DAZSkinWrap>(false))
                if (w != null && w.draw && w.isActiveAndEnabled) AddBuffered(d, w.gameObject.name, WrapMesh(w), WrapVerts(w), Vector3.zero, w.GPUmaterials, w.materialsEnabled);
            return null;
        }

        private static bool AddBuffered(BodyData d, string prefix, Mesh mesh, ComputeBuffer buf, Vector3 offset, Material[] mats, bool[] on)
        {
            if (mesh == null || buf == null || !buf.IsValid() || mats == null || buf.count < mesh.vertexCount) return false;
            var v = new Vector3[buf.count];
            buf.GetData(v); // one readback per request (the hub asks at most every ~10 s)
            if (offset != Vector3.zero) for (int i = 0; i < v.Length; i++) v[i] += offset;
            d.Add(prefix, mesh, v, mesh.uv, mats, on);
            return true;
        }

        // any other atom: every drawn MeshRenderer / SkinnedMeshRenderer under it (built-ins, CustomUnityAsset contents); meshes Unity cannot
        // read are listed in "skipped"
        private string BodyObjects(Atom atom, BodyData d)
        {
            int drawn = 0;
            foreach (var r in atom.GetComponentsInChildren<Renderer>(false))
            {
                if (!IsDrawn(r)) continue;
                Mesh mesh = null; bool skinned = false;
                var smr = r as SkinnedMeshRenderer;
                if (smr != null) { mesh = smr.sharedMesh; skinned = true; }
                else if (r is MeshRenderer) { var mf = r.GetComponent<MeshFilter>(); mesh = mf != null ? mf.sharedMesh : null; }
                if (mesh == null) continue;
                drawn++;
                string name = r.gameObject.name;
                if (!mesh.isReadable) { d.Skipped.Add(name); continue; }
                Vector3[] pos; Vector2[] uv;
                if (skinned)
                {
                    var baked = new Mesh();
                    try
                    {
                        smr.BakeMesh(baked);
                        // BakeMesh gives the posed mesh around the renderer's transform, scale included
                        var m = Matrix4x4.TRS(r.transform.position, r.transform.rotation, Vector3.one);
                        pos = baked.vertices; for (int i = 0; i < pos.Length; i++) pos[i] = m.MultiplyPoint3x4(pos[i]);
                        uv = mesh.uv;
                        d.Add(name, mesh, pos, uv, r.sharedMaterials, null);
                    }
                    finally { Destroy(baked); }
                }
                else
                {
                    var m = r.localToWorldMatrix;
                    pos = mesh.vertices; for (int i = 0; i < pos.Length; i++) pos[i] = m.MultiplyPoint3x4(pos[i]);
                    uv = mesh.uv;
                    d.Add(name, mesh, pos, uv, r.sharedMaterials, null);
                }
                if (d.Pos.Count > BodyMaxVerts) return "body: too big (" + d.Pos.Count + "+ verts)";
            }
            if (drawn == 0) return "body: nothing drawn";
            if (d.Parts == 0) return "body: not readable (" + d.Skipped.Count + " mesh(es))";
            return null;
        }

        // a renderer VaM shows: on, active, not on a UI layer
        private static bool IsDrawn(Renderer r)
        {
            return r != null && r.enabled && r.gameObject.activeInHierarchy && ((1 << r.gameObject.layer) & UiLayers) == 0 && (r is MeshRenderer || r is SkinnedMeshRenderer) && !Gizmo(r);
        }

        // VaM's edit-mode gizmos (CoreControl / [CameraRig] capsule + spheres with TransparentGreenOverlay / TransparentWhiteOverlay)
        private static bool Gizmo(Renderer r)
        {
            var mats = r.sharedMaterials;
            if (mats == null || mats.Length == 0) return false;
            foreach (var m in mats) if (m == null || m.name.IndexOf("Overlay", StringComparison.OrdinalIgnoreCase) < 0) return false;
            return true;
        }

        /// <summary>studio_state "drawn": the atom has anything a body snapshot can show (Persons always).</summary>
        private static bool AtomDrawn(Atom a)
        {
            if (a.type == "Person") return true;
            foreach (var r in a.GetComponentsInChildren<Renderer>(false)) if (IsDrawn(r)) return true;
            return false;
        }

        private string BodyWrite(Atom atom, BodyData d, int texSize)
        {
            string safe = SafeName(atom.uid);
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                foreach (var q in d.Pos) { bw.Write(q.x); bw.Write(q.y); bw.Write(q.z); }
                foreach (var q in d.Uv) { bw.Write(q.x); bw.Write(q.y); }
                foreach (int t in d.Idx) bw.Write((uint)t);
                bw.Flush();
                if (!WriteAtomicBytes("studio_body_" + safe + ".bin", ms.ToArray())) return "body: file not written";
            }
            for (int k = 0; texSize > 0 && k < d.Tex.Count; k++)
            {
                byte[] jpg = TextureJpg(d.Tex[k], texSize);
                if (jpg == null || !WriteAtomicBytes("studio_body_" + safe + "_t" + k + ".jpg", jpg)) return "body: texture " + k + " not written";
            }
            var j = new JSONClass();
            j["format"].AsInt = 1; j["atom"] = atom.uid; j["scene"] = SuperController.singleton.LoadedSceneName ?? ""; j["loads"].AsInt = _studioLoads;
            j["verts"].AsInt = d.Pos.Count; j["indices"].AsInt = d.Idx.Count;
            var ctl = atom.mainController != null ? atom.mainController.transform : atom.transform;
            var c = new JSONClass();
            var pa = new JSONArray(); pa.Add(new JSONData(ctl.position.x)); pa.Add(new JSONData(ctl.position.y)); pa.Add(new JSONData(ctl.position.z)); c["pos"] = pa;
            var ra = new JSONArray(); ra.Add(new JSONData(ctl.rotation.x)); ra.Add(new JSONData(ctl.rotation.y)); ra.Add(new JSONData(ctl.rotation.z)); ra.Add(new JSONData(ctl.rotation.w)); c["rot"] = ra;
            j["control"] = c; j["groups"] = d.Groups;
            if (texSize == 0) j["shapeOnly"] = "true"; else _bodyFull.Add(atom.uid);
            if (d.Skipped.Count > 0) j["skipped"] = d.Skipped;
            WriteAtomic("studio_body_" + safe + ".json", j.ToString(""));
            Logger.LogInfo("PluginManager studio: body of '" + atom.uid + "': " + d.Pos.Count + " vertices, " + d.Idx.Count / 3 + " triangles, " + d.Groups.Count + " groups, " + d.Tex.Count + " textures, " + d.Parts + " part(s)" + (d.Skipped.Count > 0 ? ", " + d.Skipped.Count + " not readable" : ""));
            return null;
        }


        // the texture as it shows (sRGB), at most size px wide
        private static byte[] TextureJpg(Texture tex, int size)
        {
            int w = Math.Max(16, Math.Min(size, tex.width)), h = Math.Max(16, tex.height * w / Math.Max(1, tex.width));
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            var prev = RenderTexture.active;
            Texture2D t2 = null;
            try
            {
                Graphics.Blit(tex, rt);
                RenderTexture.active = rt;
                t2 = new Texture2D(w, h, TextureFormat.RGB24, false);
                t2.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                t2.Apply();
                return t2.EncodeToJPG(85);
            }
            finally { RenderTexture.active = prev; RenderTexture.ReleaseTemporary(rt); if (t2 != null) Destroy(t2); }
        }

        private bool WriteAtomicBytes(string name, byte[] data)
        {
            try
            {
                Directory.CreateDirectory(VamPerfDir);
                string file = Path.Combine(VamPerfDir, name), tmp = file + ".tmp";
                File.WriteAllBytes(tmp, data);
                if (File.Exists(file)) File.Delete(file);
                File.Move(tmp, file);
                return true;
            }
            catch (Exception e) { Logger.LogWarning("PluginManager studio: " + name + " not written: " + e.Message); return false; }
        }
    }
}
