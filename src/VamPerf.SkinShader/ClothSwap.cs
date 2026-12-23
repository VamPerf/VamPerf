using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace VamPerf.SkinShader
{
    /// <summary>
    /// v0.6 cloth: our fabric shader on worn clothing. Only while [Cloth] "Fabric sheen" is
    /// above 0: at 0 every item keeps VaM's own clothing shader (nothing changed, no cost). VaM draws clothing like skin
    /// (DAZSkinWrap: runtime material copies in GPUmaterials, skinning buffers bound per slot through caches that FlushBuffers
    /// clears), so the swap is the skin's: our shader on VaM's copy, VaM's renderQueue kept (layered clothing sorts the same),
    /// FlushBuffers so VaM binds its buffers again. Which items: ClothRules. Back to VaM's shader on 0, on A/B (F9), below VaM's
    /// High shader quality, at every scene load and when the plugin goes; a material VaM hides meanwhile gets VaM's shader in
    /// its hide entry instead. Persons are rescanned every 3 s (new clothing has no atom event).
    /// </summary>
    internal sealed class ClothSwap
    {
        public const string VamClothShader = "Custom/Subsurface/TransparentGlossNMNoCullSeparateAlphaComputeBuff";
        private sealed class Entry { public DAZSkinWrap Wrap; public Atom Atom; public Shader Vam; public string Item; }
        private readonly Dictionary<Material, Entry> _on = new Dictionary<Material, Entry>();
        private readonly ManualLogSource _log;
        private readonly Shader _ours;
        private float _sheen, _nextScan;
        private string[] _exclude = ClothRules.ParseExclude(ClothRules.DefaultExclude);
        private bool _stock;

        public ClothSwap(ManualLogSource log, Shader ours) { _log = log; _ours = ours; }

        public int Count { get { return _on.Count; } }
        /// <summary>Test only ([Test] ClothForceOurs): our shader also at Fabric sheen 0 (its base against VaM's clothing shader).</summary>
        public bool Force;

        public void Set(float sheen, string exclude)
        {
            var ex = ClothRules.ParseExclude(exclude);
            bool exChanged = string.Join(",", ex) != string.Join(",", _exclude);
            _sheen = sheen < 0.005f ? 0f : sheen;
            _exclude = ex;
            Shader.SetGlobalFloat("_VamPerfClothSheen", _sheen);
            if (_sheen == 0f && !Force) Restore("fabric sheen 0");
            else if (exChanged) Restore("exclude list changed");
            _nextScan = 0f;
        }

        /// <summary>Main thread, every frame while no scene loads; stock = A/B or VaM's shader quality below High.</summary>
        public void Tick(float now, bool stock)
        {
            if (stock != _stock) { _stock = stock; if (stock) Restore("VaM's own clothing (A/B or shader quality)"); _nextScan = 0f; }
            if ((_sheen == 0f && !Force) || _stock || _ours == null || now < _nextScan) return;
            _nextScan = now + 3f;
            var sc = SuperController.singleton;
            if (sc == null) return;
            var flush = new HashSet<DAZSkinWrap>();
            int added = 0;
            try { added = Scan(sc, flush); }
            finally { foreach (var w in flush) if (w != null) w.FlushBuffers(); } // VaM binds its buffers again, also after an error
            if (added > 0) _log.LogInfo("SkinShader cloth: fabric shader on " + added + " clothing material(s), " + _on.Count + " in all");
        }

        private int Scan(SuperController sc, HashSet<DAZSkinWrap> flush)
        {
            int added = 0;
            foreach (var a in sc.GetAtoms())
            {
                if (a == null || a.type != "Person" || !a.on) continue;
                MaterialOptions[] opts = null;
                foreach (var w in a.GetComponentsInChildren<DAZSkinWrap>())
                {
                    if (w == null || !w.isActiveAndEnabled || w.GPUmaterials == null) continue;
                    for (int i = 0; i < w.GPUmaterials.Length; i++)
                    {
                        var m = w.GPUmaterials[i];
                        if (m == null || _on.ContainsKey(m) || m.shader == null || m.shader.name != VamClothShader) continue;
                        Color spec = m.HasProperty("_SpecColor") ? m.GetColor("_SpecColor") : Color.black;
                        bool bump = m.HasProperty("_BumpMap") && m.GetTexture("_BumpMap") != null;
                        if (!ClothRules.Eligible(w.name, bump, Mathf.Max(spec.r, Mathf.Max(spec.g, spec.b)), m.renderQueue, _exclude)) continue;
                        int q = m.renderQueue; // VaM's queue (its Render Queue slider writes it): kept across the shader change
                        _on[m] = new Entry { Wrap = w, Atom = a, Vam = m.shader, Item = w.name };
                        m.shader = _ours;
                        m.renderQueue = q;
                        flush.Add(w);
                        added++;
                        // VaM's hide entry (made at an earlier hide, never updated by VaM) would bring its own shader back after a
                        // hide + show: it gets ours
                        var hd = SkinShaderPlugin.HideEntry(a, m, ref opts);
                        if (hd != null) hd[m] = _ours;
                    }
                }
            }
            return added;
        }

        public void Restore(string why)
        {
            if (_on.Count == 0) return;
            var flush = new HashSet<DAZSkinWrap>();
            int n = 0, hidden = 0;
            var optsOf = new Dictionary<Atom, MaterialOptions[]>(); // each Person's material options searched once (re-look c)
            foreach (var kv in _on)
            {
                var m = kv.Key; var e = kv.Value;
                if (m == null) continue;
                if (m.shader == _ours) { int q = m.renderQueue; m.shader = e.Vam; m.renderQueue = q; n++; if (e.Wrap != null) flush.Add(e.Wrap); } // the current queue
                else hidden++;
                // VaM's hide entry back to VaM's shader, hidden right now or not
                MaterialOptions[] opts = null;
                if (e.Atom != null) optsOf.TryGetValue(e.Atom, out opts);
                var hd = e.Atom != null ? SkinShaderPlugin.HideEntry(e.Atom, m, ref opts) : null;
                if (e.Atom != null) optsOf[e.Atom] = opts;
                if (hd != null && hd[m] == _ours) hd[m] = e.Vam;
            }
            foreach (var w in flush) if (w != null) w.FlushBuffers();
            _on.Clear();
            _log.LogInfo("SkinShader cloth: VaM's clothing shader back on " + n + " material(s)" + (hidden > 0 ? ", " + hidden + " hidden by VaM or changed (their hide entries handed back)" : "") + " (" + why + ")");
        }
    }
}
