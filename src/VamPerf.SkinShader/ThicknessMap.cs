using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace VamPerf.SkinShader
{
    /// <summary>
    /// v0.3 skin thickness map for translucency (option "Translucency thickness map", off by default). Once per skin mesh type
    /// (a Person's merged skin, told apart by its vertex count), the rest pose with the character's morphs (DAZMesh
    /// morphedUVVertices / morphedUVNormals / UVTriangles, indexed like VaM's GPU skinning buffers) gets one ray per vertex
    /// cast inwards against a temporary mesh collider (far below the scene, own layer, back faces hit): the distance to the
    /// opposite surface = the thickness there (ears ~2-5 mm, nose, fingers ~1-1.5 cm, capped at 5 cm). Two slots (e.g. a
    /// female and a male mesh), bound as global buffers; the shader picks the slot whose count equals the bound skinning
    /// buffer's, else keeps the curvature guess. Nothing is set on VaM's materials.
    /// </summary>
    internal sealed class ThicknessMap : IDisposable
    {
        private const int Layer = 31;
        private const float Max = 0.05f, Inset = 0.0005f;
        private readonly ManualLogSource _log;
        private readonly ComputeBuffer _dummy;
        private readonly ComputeBuffer[] _buf = new ComputeBuffer[2];
        private readonly int[] _count = new int[2];
        private readonly HashSet<int> _skip = new HashSet<int>();
        private bool _on;

        public ThicknessMap(ManualLogSource log)
        {
            _log = log;
            _dummy = new ComputeBuffer(1, 4);
            _dummy.SetData(new[] { Max });
            Bind();
        }

        public bool On { get { return _on; } set { if (_on != value) { _on = value; Bind(); } } }

        private void Bind()
        {
            Shader.SetGlobalBuffer("_VamPerfThick0", _buf[0] ?? _dummy);
            Shader.SetGlobalBuffer("_VamPerfThick1", _buf[1] ?? _dummy);
            Shader.SetGlobalVector("_VamPerfThickN", new Vector4(_buf[0] != null ? Padded(_count[0]) : 0, _buf[1] != null ? Padded(_count[1]) : 0, _on ? 1 : 0, 0));
        }

        // the shader finds the slot by the element count of VaM's bound "verts" buffer, which DAZSkinV2 pads to whole
        // 256-thread groups plus one null vertex: ceil(numUVVertices / 256) x 256 + 1 (keyed to numUVVertices, the
        // map never matched and the debug view showed "no map" on every skin pixel)
        private static int Padded(int n) { return (n + 255) / 256 * 256 + 1; }

        /// <summary>Bake this skin's mesh type if the map is on and it has none yet (a hitch of tens of ms, once per type).</summary>
        public void Ensure(DAZSkinV2 skin)
        {
            if (!_on || skin == null || skin.dazMesh == null) return;
            int n = skin.dazMesh.numUVVertices;
            if ((_buf[0] != null && _count[0] == n) || (_buf[1] != null && _count[1] == n) || _skip.Contains(n)) return;
            int slot = _buf[0] == null ? 0 : _buf[1] == null ? 1 : -1;
            int other = slot == 1 ? 0 : 1;
            if (slot >= 0 && _buf[other] != null && Padded(_count[other]) == Padded(n))
            {
                _skip.Add(n);
                _log.LogInfo("SkinShader thickness map: " + skin.name + " (" + n + " vertices) has the same skinning buffer size as the mesh in slot " + other + " (" + _count[other] + "): keeps the curvature guess");
                return;
            }
            if (slot < 0) { _skip.Add(n); _log.LogInfo("SkinShader thickness map: already two skin mesh types; " + skin.name + " (" + n + " vertices) keeps the curvature guess"); return; }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string why;
            float[] t = Bake(skin.dazMesh, out why);
            if (t == null) { _skip.Add(n); _log.LogWarning("SkinShader thickness map: " + skin.name + " not baked: " + why); return; }
            _buf[slot] = new ComputeBuffer(n, 4);
            _buf[slot].SetData(t);
            _count[slot] = n;
            Bind();
            var sorted = (float[])t.Clone();
            Array.Sort(sorted);
            int thin = 0; foreach (float x in t) if (x < 0.006f) thin++;
            _log.LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "SkinShader thickness map: {0} ({1} vertices) baked in {2} ms into slot {3}: 5% {4:F1} mm, median {5:F1} mm, 95% {6:F1} mm, {7} vertices under 6 mm",
                skin.name, n, sw.ElapsedMilliseconds, slot, sorted[n / 20] * 1000, sorted[n / 2] * 1000, sorted[n * 19 / 20] * 1000, thin));
        }

        private static float[] Bake(DAZMesh mesh, out string why)
        {
            var verts = mesh.morphedUVVertices;
            var normals = mesh.morphedUVNormals;
            var tris = mesh.UVTriangles;
            if (verts == null || normals == null || tris == null || verts.Length != normals.Length || verts.Length != mesh.numUVVertices)
            { why = "rest-pose arrays missing or of the wrong size"; return null; }
            var go = new GameObject("VamPerfThicknessBake") { layer = Layer, hideFlags = HideFlags.HideAndDontSave };
            go.transform.position = new Vector3(0f, -10000f, 0f);
            var m = new Mesh { hideFlags = HideFlags.HideAndDontSave };
            bool back = Physics.queriesHitBackfaces;
            try
            {
                if (verts.Length > 65000) m.indexFormat = IndexFormat.UInt32;
                m.vertices = verts;
                m.triangles = tris;
                var mc = go.AddComponent<MeshCollider>();
                mc.sharedMesh = m;
                Physics.queriesHitBackfaces = true; // the opposite surface faces outwards: seen from inside it is a back face
                int mask = 1 << Layer;
                Vector3 at = go.transform.position;
                var t = new float[verts.Length];
                var s = new float[Cone.Length];
                RaycastHit hit;
                // one ray per vertex left polygon-edged "thin" patches (jaw sides, shoulders: rays hitting coincident or
                // inner geometry within a millimetre) -> 5 rays in a 20 deg cone around the inward normal, each starting 1 mm
                // further in (skips coincident layers), the median; then two passes of averaging over mesh neighbours
                for (int i = 0; i < verts.Length; i++)
                {
                    Vector3 nrm = normals[i];
                    if (nrm.sqrMagnitude < 1e-8f) { t[i] = Max; continue; }
                    nrm.Normalize();
                    Vector3 t1 = Vector3.Cross(nrm, Mathf.Abs(nrm.y) < 0.9f ? Vector3.up : Vector3.right).normalized, t2 = Vector3.Cross(nrm, t1);
                    Vector3 o = at + verts[i] - nrm * Inset;
                    for (int k = 0; k < Cone.Length; k++)
                    {
                        Vector3 d = (-nrm + (t1 * Cone[k].x + t2 * Cone[k].y) * 0.36f).normalized;
                        s[k] = Physics.Raycast(o + d * Skip, d, out hit, Max, mask, QueryTriggerInteraction.Ignore) ? Mathf.Min(hit.distance + Skip + Inset, Max) : Max;
                    }
                    Array.Sort(s);
                    t[i] = s[Cone.Length / 2];
                }
                for (int pass = 0; pass < 2; pass++) t = Smooth(t, tris);
                why = null;
                return t;
            }
            catch (Exception e) { why = e.Message; return null; }
            finally
            {
                Physics.queriesHitBackfaces = back;
                UnityEngine.Object.Destroy(go);
                UnityEngine.Object.Destroy(m);
            }
        }

        private static readonly Vector2[] Cone = { Vector2.zero, new Vector2(1f, 0f), new Vector2(-1f, 0f), new Vector2(0f, 1f), new Vector2(0f, -1f) };
        private const float Skip = 0.001f; // each ray starts 1 mm further in (coincident layers)

        // each vertex = mean of itself and its triangle neighbours (a neighbour counts once per shared triangle)
        private static float[] Smooth(float[] t, int[] tris)
        {
            var sum = (float[])t.Clone();
            var cnt = new int[t.Length];
            for (int i = 0; i < cnt.Length; i++) cnt[i] = 1;
            for (int k = 0; k + 2 < tris.Length; k += 3)
            {
                int a = tris[k], b = tris[k + 1], c = tris[k + 2];
                sum[a] += t[b] + t[c]; sum[b] += t[a] + t[c]; sum[c] += t[a] + t[b];
                cnt[a] += 2; cnt[b] += 2; cnt[c] += 2;
            }
            for (int i = 0; i < sum.Length; i++) sum[i] /= cnt[i];
            return sum;
        }

        public void Dispose()
        {
            Shader.SetGlobalVector("_VamPerfThickN", Vector4.zero);
            foreach (var b in _buf) if (b != null) b.Release();
            _dummy.Release();
        }
    }
}
