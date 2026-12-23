using System;
using System.Collections;
using System.IO;
using System.Text;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Research dump for SkinShader (realism phase): per Person and skin, VaM's skinning mode and, per material zone,
    /// the shader actually drawn (GPU copy), VaM's base shader, render queue, keywords, which known skin textures and
    /// params are set. Read-only. File: skins_&lt;stamp&gt;.txt in BepInEx\VamPerf.
    /// </summary>
    internal static class SkinDump
    {
        public static float After = -1f; // seconds after a scene load; < 0 = off

        private static readonly string[] Textures = { "_MainTex", "_SpecTex", "_GlossTex", "_BumpMap", "_DetailMap", "_DecalTex", "_AlphaTex" };
        private static readonly string[] Colors = { "_Color", "_SpecColor", "_SubdermisColor" };
        private static readonly string[] Floats = { "_SpecOffset", "_SpecInt", "_Shininess", "_Fresnel", "_GlossOffset", "_IBLFilter",
            "_AlphaAdjust", "_DiffOffset", "_DiffuseBumpiness", "_SpecularBumpiness", "_Cutoff" };

        public static void OnSceneLoaded()
        {
            if (After < 0 || ProfilerPlugin.Instance == null) return;
            ProfilerPlugin.Instance.StartCoroutine(Later(After));
        }

        private static IEnumerator Later(float seconds)
        {
            float until = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < until) yield return null;
            try { Dump(); } catch (Exception e) { FramePhases.Log("SkinDump failed: " + e); }
        }

        private static void Dump()
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            foreach (var atom in SuperController.singleton.GetAtoms())
            {
                if (atom.type != "Person") continue;
                foreach (var skin in atom.GetComponentsInChildren<DAZSkinV2>())
                {
                    var mesh = skin.dazMesh;
                    sb.AppendFormat("== {0} / {1} ({2}) skinMethod={3} GPUAutoSwapShader={4} numMaterials={5} vertexCount={6}\n",
                        atom.uid, skin.name, skin.GetType().Name, skin.skinMethod, skin.GPUAutoSwapShader, skin.numMaterials,
                        skin.GetMesh() != null ? skin.GetMesh().vertexCount : -1);
                    var names = skin.materialNames;
                    for (int i = 0; i < skin.numMaterials; i++)
                    {
                        var gm = skin.GPUmaterials != null && i < skin.GPUmaterials.Length ? skin.GPUmaterials[i] : null;
                        var bm = mesh != null && mesh.materials != null && i < mesh.materials.Length ? mesh.materials[i] : null;
                        sb.AppendFormat("[{0}] zone={1} enabled={2} castShadows={3}\n", i, names != null && i < names.Length ? names[i] : "?",
                            skin.materialsEnabled != null && i < skin.materialsEnabled.Length && skin.materialsEnabled[i],
                            skin.materialsShadowCastEnabled != null && i < skin.materialsShadowCastEnabled.Length && skin.materialsShadowCastEnabled[i]);
                        Describe(sb, "  drawn", gm, inv);
                        Describe(sb, "  base ", bm, inv);
                    }
                }
                // v0.6 cloth research: every wrapped item (clothing, hair items) with the materials it draws
                foreach (var wrap in atom.GetComponentsInChildren<DAZSkinWrap>())
                {
                    if (wrap == null || !wrap.isActiveAndEnabled) continue;
                    var names = wrap.materialNames;
                    var item = wrap.GetComponentInParent<DAZDynamicItem>();
                    sb.AppendFormat("== {0} / wrap '{1}' item '{2}' materials={3}\n", atom.uid, wrap.name, item != null ? item.name : "?", names != null ? names.Length : -1);
                    for (int i = 0; names != null && i < names.Length; i++)
                    {
                        var gm = wrap.GPUmaterials != null && i < wrap.GPUmaterials.Length ? wrap.GPUmaterials[i] : null;
                        var bm = wrap.dazMesh != null && wrap.dazMesh.materials != null && i < wrap.dazMesh.materials.Length ? wrap.dazMesh.materials[i] : null;
                        sb.AppendFormat("[{0}] {1}\n", i, names[i]);
                        Describe(sb, "  drawn", gm, inv);
                        Describe(sb, "  base ", bm, inv);
                    }
                }
            }
            string file = Path.Combine(ProfilerPlugin.OutDir, "skins_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt");
            File.WriteAllText(file, sb.ToString());
            FramePhases.Log("SkinDump: wrote " + file);
        }

        private static void Describe(StringBuilder sb, string label, Material m, IFormatProvider inv)
        {
            if (m == null) { sb.AppendLine(label + ": (none)"); return; }
            sb.AppendFormat("{0}: material='{1}' id={2} shader='{3}' queue={4} keywords=[{5}]\n", label, m.name, m.GetInstanceID(),
                m.shader != null ? m.shader.name : "null", m.renderQueue, string.Join(" ", m.shaderKeywords));
            var t = new StringBuilder();
            foreach (var p in Textures)
                if (m.HasProperty(p)) { var tex = m.GetTexture(p); t.AppendFormat(" {0}={1}", p, tex == null ? "-" : tex.name + "(" + tex.width + "x" + tex.height + ")"); }
            foreach (var p in Colors)
                if (m.HasProperty(p)) { var c = m.GetColor(p); t.AppendFormat(inv, " {0}=({1:F2},{2:F2},{3:F2},{4:F2})", p, c.r, c.g, c.b, c.a); }
            foreach (var p in Floats)
                if (m.HasProperty(p)) t.AppendFormat(inv, " {0}={1:F3}", p, m.GetFloat(p));
            if (t.Length > 0) sb.AppendLine("     " + t);
        }
    }
}
