using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace VamPerf.PersonLOD
{
    /// <summary>
    /// Part "SmoothPlainZones" (v0.6, off by default): close-up smoothing of the skin zones VaM does NOT tessellate (face,
    /// head, arms, hands, a whole male body). Seen from very near, their polygons show as straight edges on the outline.
    /// This part only DECIDES who gets how much: per Person a smoothing factor from the viewer's distance (Factor up to
    /// NearMeters, falling to 1 = off at FarMeters, in 8 steps; a step is left only when the distance is three quarters
    /// of a step away from it, so a viewer or Person that sways around a step's edge does not flip it). It publishes the result as AppDomain data
    /// "VamPerf.Skin.Smooth" (Dictionary&lt;string, float&gt;: atom uid -> factor; a new dictionary object whenever something
    /// changes; null when the part is off). VamPerf's SkinShader, when its own switch [Skin] SmoothPlainZones is on, then
    /// draws that Person's plain zones with its tessellated twin (VaM's own Phong tessellation) at that factor, and names the
    /// materials it drives in "VamPerf.Skin.SmoothedMaterials" (HashSet&lt;int&gt; of instance ids), which TessellationByDistance
    /// leaves alone. No reference between the two DLLs. Without SkinShader the published values have no effect.
    /// Distance = viewer (headset or desktop camera), or a nearer camera that films the Person (Watched.cs), to the box around the bones of the Person's DRAWN skin (VaM also calls
    /// the draw method of placeholder skins on an unposed rig at the origin: those are not counted).
    /// </summary>
    internal static class SmoothPlain
    {
        public const string Key = "VamPerf.Skin.Smooth", DrivenKey = "VamPerf.Skin.SmoothedMaterials";
        public static bool On;
        public static float Factor = 2.5f, NearM = 0.5f, FarM = 1.2f;
        public static float ForceDistanceM = -1f;

        private const int Steps = 8;
        private const float Hold = 0.75f;   // a step is kept until the distance is this many steps away from it (0.5 = no hold)
        private sealed class PersonState { public Atom Atom; public DAZCharacterSelector Selector; public int Frame = -1, Step = -1; public float Distance, Value = 1f; }
        private static readonly Dictionary<DAZSkinV2, PersonState> Skins = new Dictionary<DAZSkinV2, PersonState>();
        private static Dictionary<string, float> _published;

        /// <summary>The step for a distance (0 = at NearM or nearer .. Steps = FarM or further). With a previous step (>= 0) that one
        /// is kept until the distance is Hold steps away from it: SkinShader switches its twin on above 1.15 and off at 1.05, and
        /// the last two steps (1.19 and 1.0 at the defaults) lie on either side of that, so without the hold a head or a breathing
        /// Person swaying around 1.16 m would swap 17-25 zone shaders several times per second.</summary>
        public static int StepAt(float distance, float nearM, float farM, int previous)
        {
            float x = (farM > nearM ? Mathf.Clamp01((distance - nearM) / (farM - nearM)) : (distance > nearM ? 1f : 0f)) * Steps;
            if (previous >= 0 && previous <= Steps && Mathf.Abs(x - previous) <= Hold) return previous;
            return Mathf.RoundToInt(x);
        }

        /// <summary>The factor of a step: Factor at step 0, 1 (= no smoothing) at the last step.</summary>
        public static float FactorOf(int step, float factor)
        {
            return factor <= 1f ? 1f : Mathf.Lerp(factor, 1f, (float)step / Steps);
        }

        /// <summary>Called right before VaM draws this skin.</summary>
        public static void OnSkinDraw(DAZSkinV2 skin)
        {
            if (!On || skin == null || skin.root == null) return;
            int frame = Time.frameCount;
            PersonState s;
            if (!Skins.TryGetValue(skin, out s))
            {
                s = new PersonState { Atom = skin.GetComponentInParent<Atom>() };
                Skins[skin] = s;
            }
            if (s.Frame == frame || s.Atom == null) return;
            if (s.Selector == null) s.Selector = s.Atom.GetComponentInChildren<DAZCharacterSelector>(true);
            // only the skin of the character the Person shows right now; while VaM changes the character (none selected for a
            // moment) nothing is counted: placeholder skins on an unposed rig at the origin would otherwise set the distance
            if (s.Selector == null || s.Selector.selectedCharacter == null || s.Selector.selectedCharacter.skin != skin) return;
            s.Frame = frame;
            float d;
            if (ForceDistanceM >= 0f) d = ForceDistanceM;
            else
            {
                Vector3 min, max; float scale;
                if (!PersonBounds.BonesBox(skin.root, out min, out max, out scale)) return;
                var box = new Bounds(); box.SetMinMax(min, max);
                if (!Watched.Distance(box, skin.gameObject.layer, out d)) return;
            }
            s.Distance = d;
            s.Step = StandDown.Foreign(s.Atom) ? Steps : StepAt(d, NearM, FarM, s.Step);
            s.Value = FactorOf(s.Step, Factor);
        }

        /// <summary>Once per frame (after the draws): publish when a Person's factor changed, a Person came or went.</summary>
        public static void Publish()
        {
            if (!On) return;   // switching the part off calls Clear() once (the plugin's Apply)
            int frame = Time.frameCount;
            Scratch.Clear();
            foreach (var kv in Skins)
            {
                var s = kv.Value;
                if (kv.Key == null || s.Atom == null || s.Frame < frame - 30) continue;   // not drawn for half a second: no entry
                float old;
                string uid = s.Atom.uid;
                if (uid == null) continue;
                if (!Scratch.TryGetValue(uid, out old) || s.Value > old) Scratch[uid] = s.Value;
            }
            // a new object only when something changed (readers compare the reference); nothing is allocated in a steady frame
            Dictionary<string, float> now = Scratch.Count > 0 ? Scratch : null;
            if (Same(now, _published)) return;
            _published = now != null ? new Dictionary<string, float>(now) : null;
            AppDomain.CurrentDomain.SetData(Key, _published);
        }
        private static readonly Dictionary<string, float> Scratch = new Dictionary<string, float>();

        private static bool Same(Dictionary<string, float> a, Dictionary<string, float> b)
        {
            if (a == null || b == null) return a == b;
            if (a.Count != b.Count) return false;
            foreach (var kv in a) { float v; if (!b.TryGetValue(kv.Key, out v) || Mathf.Abs(v - kv.Value) > 1e-4f) return false; }
            return true;
        }

        /// <summary>The materials SkinShader drives for smoothing right now (null = none): TessellationByDistance skips them.</summary>
        public static HashSet<int> Driven()
        {
            return AppDomain.CurrentDomain.GetData(DrivenKey) as HashSet<int>;
        }

        public static int Prune() { return PersonBounds.Dead(Skins); }

        public static void Clear()
        {
            Skins.Clear();
            // only what this part published is taken back (SkinShader's own test stand-in writes the same key)
            object there = AppDomain.CurrentDomain.GetData(Key);
            if (_published != null && (there == null || ReferenceEquals(there, _published))) AppDomain.CurrentDomain.SetData(Key, null);
            _published = null;
        }

        public static string State()
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new System.Text.StringBuilder();
            int frame = Time.frameCount;
            foreach (var kv in Skins)
            {
                var s = kv.Value;
                if (kv.Key == null || s.Atom == null || s.Frame < frame - 30) continue;
                sb.AppendFormat(inv, " ['{0}': {1:F2} m, factor {2:F2}]", s.Atom.uid, s.Distance, s.Value);
            }
            var driven = Driven();
            return (sb.Length > 0 ? sb.ToString() : " no Person drawn") + (driven != null ? " (SkinShader drives " + driven.Count + " plain zones)" : " (SkinShader drives none)");
        }
    }
}
