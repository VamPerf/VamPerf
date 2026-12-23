using System.Collections.Generic;
using UnityEngine;

namespace VamPerf.Dlss
{
    /// <summary>
    /// Texture LOD bias while DLSS renders at a lower resolution (NVIDIA: log2(render / display) - 1), else textures are sampled
    /// from a coarser mip and their detail never reaches DLSS (edges reconstructed, the bed's weave stayed blurry).
    /// Unity 2018.1 has no global bias: it is set per Texture2D on the runtime object (never saved) and every original is put back.
    /// </summary>
    internal sealed class MipBias
    {
        private readonly Dictionary<Texture2D, float> _orig = new Dictionary<Texture2D, float>();
        private float _bias;   // 0 = none applied

        public int Count => _orig.Count;

        /// <summary>SkinOnly: only the textures of the Persons' skin materials (a negative bias puts moire on fine regular weaves of
        /// the environment in every DLSS model, also with zero motion vectors = the bias itself; skin detail is not periodic).</summary>
        public bool SkinOnly = true;
        private static readonly string[] SkinProps = { "_MainTex", "_BumpMap", "_SpecTex", "_GlossTex", "_DetailMap", "_DecalTex" };

        /// <summary>Applies <paramref name="bias"/> to every loaded texture with mips (new ones too; with SkinOnly the skins' textures); 0 restores all.</summary>
        public void Set(float bias)
        {
            if (bias == 0f) { Restore(); return; }
            bool changed = bias != _bias; _bias = bias;
            var gone = new List<Texture2D>(); foreach (var k in _orig.Keys) if (k == null) gone.Add(k); foreach (var k in gone) _orig.Remove(k);   // destroyed textures
            IEnumerable<Texture2D> all = SkinOnly ? SkinTextures() : (IEnumerable<Texture2D>)Resources.FindObjectsOfTypeAll<Texture2D>();
            foreach (var t in all)
            {
                if (t == null || t.mipmapCount <= 1) continue;
                float o;
                if (!_orig.TryGetValue(t, out o)) { o = t.mipMapBias; _orig[t] = o; }
                else if (!changed) continue;
                t.mipMapBias = o + bias;
            }
        }

        public string Found = "";   // diagnostics: what the last skin search found
        private List<Texture2D> SkinTextures()
        {
            var set = new HashSet<Texture2D>(); int skins = 0, gpu = 0, mats = 0, other = 0, noMip = 0;
            foreach (var s in Object.FindObjectsOfType<DAZSkinV2>())
            {
                if (s == null) continue; skins++;
                // the GPU copies VaM draws with, else the mesh's own materials (a skin not GPU-skinned yet)
                var list = s.GPUmaterials != null && s.GPUmaterials.Length > 0 ? s.GPUmaterials : (s.dazMesh != null ? s.dazMesh.materials : null);
                if (s.GPUmaterials != null && s.GPUmaterials.Length > 0) gpu++;
                if (list == null) continue;
                foreach (var m in list)
                {
                    if (m == null) continue; mats++;
                    foreach (var p in SkinProps)
                        if (m.HasProperty(p)) { var tex = m.GetTexture(p); var t = tex as Texture2D; if (t != null) { if (set.Add(t) && t.mipmapCount <= 1) noMip++; } else if (tex != null) other++; }
                }
            }
            Found = skins + " skins (" + gpu + " GPU), " + mats + " materials, " + set.Count + " Texture2D (" + noMip + " without mips), " + other + " other textures";
            return new List<Texture2D>(set);
        }

        public void Restore()
        {
            foreach (var kv in _orig) if (kv.Key != null) kv.Key.mipMapBias = kv.Value;
            _orig.Clear(); _bias = 0f;
        }
    }
}
