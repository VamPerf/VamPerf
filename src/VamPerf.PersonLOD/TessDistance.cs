using System.Collections.Generic;
using System.Globalization;
using BepInEx.Logging;
using UnityEngine;

namespace VamPerf.PersonLOD
{
    /// <summary>
    /// Part "TessellationByDistance": less skin tessellation when the Person is far from the viewer.
    /// VaM's tessellated skin shaders (and VamPerf's twin) take the factor from the material value _Tess (x the zone's
    /// mask, never below 1 = no tessellation). Up to NearM from the viewer nothing is touched (identical to VaM); from
    /// NearM to FarM the value goes linearly from VaM's own down to 1; beyond FarM the zone is drawn untessellated.
    /// The shaders use fractional tessellation, so the change is continuous (no popping).
    /// Distance = from the viewer (VaM's centre camera target: headset or desktop camera), or from a nearer camera that films
    /// the Person (Watched.cs), to the box around its bones. Runtime only: just the float _Tess on the Person's own GPU material copies changes, and VaM's value goes back
    /// when the Person is near again, when the part is switched off and when the plugin is destroyed. A value VaM itself
    /// writes meanwhile (the user moving the Tessellation slider) is noticed and becomes the new base value.
    /// </summary>
    internal static class TessDistance
    {
        public static bool On;
        public static float NearM = 1.5f, FarM = 4f;
        public static float ForceDistanceM = -1f;   // test: use this distance for every Person (negative = real distance)
        public static ManualLogSource Log;

        private const int Steps = 16;               // the reduction moves in 1/16 steps: no material write on most frames
        private static readonly int TessId = Shader.PropertyToID("_Tess");

        private sealed class Zone { public Material Mat; public float Base; public float Written = float.NaN; }
        private sealed class SkinState { public Atom Atom; public Material[] Source; public List<Zone> Zones = new List<Zone>(); public int Frame = -1, Scanned = -1000, Step; public float Distance; }
        private static readonly Dictionary<DAZSkinV2, SkinState> Skins = new Dictionary<DAZSkinV2, SkinState>();
        /// <summary>Called right before VaM draws this skin (once per frame per skin is enough).</summary>
        public static void OnSkinDraw(DAZSkinV2 skin)
        {
            if (!On)
            {
                if (Skins.Count > 0) RestoreAll();
                return;
            }
            var mats = skin.GPUmaterials;
            if (mats == null || skin.root == null) return;
            int frame = Time.frameCount;
            SkinState s;
            if (!Skins.TryGetValue(skin, out s)) { s = new SkinState(); Skins[skin] = s; }
            if (s.Frame == frame) return;
            s.Frame = frame;
            if (s.Atom == null) s.Atom = skin.GetComponentInParent<Atom>();
            if (StandDown.Foreign(s.Atom)) { Restore(s); return; }

            // which zones are tessellated right now (VaM can swap a zone's shader, e.g. to hide it): rescan now and then
            if (s.Source != mats || frame - s.Scanned >= 90)
            {
                if (s.Source != mats) { Restore(s); s.Zones.Clear(); s.Source = mats; }
                s.Scanned = frame;
                for (int i = 0; i < mats.Length; i++)
                {
                    var m = mats[i];
                    if (m == null || !m.HasProperty(TessId)) continue;
                    bool known = false;
                    for (int k = 0; k < s.Zones.Count; k++) if (s.Zones[k].Mat == m) { known = true; break; }
                    if (!known) s.Zones.Add(new Zone { Mat = m, Base = m.GetFloat(TessId) });
                }
            }
            if (s.Zones.Count == 0) return;
            // plain zones that SkinShader draws with its twin for close-up smoothing carry _Tess too: they are its to drive
            var driven = SmoothPlain.Driven();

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
            float t = FarM > NearM ? Mathf.Clamp01((d - NearM) / (FarM - NearM)) : (d > NearM ? 1f : 0f);
            int step = Mathf.RoundToInt(t * Steps);
            if (d <= NearM) step = 0;   // identical up close, also with rounding
            s.Step = step;

            for (int k = 0; k < s.Zones.Count; k++)
            {
                var z = s.Zones[k];
                if (z.Mat == null || !z.Mat.HasProperty(TessId)) continue;
                if (driven != null && driven.Contains(z.Mat.GetInstanceID())) { z.Written = float.NaN; continue; }
                float cur = z.Mat.GetFloat(TessId);
                // a value that is not the one we wrote was set by VaM (first sight, or the user's slider): new base value
                if (float.IsNaN(z.Written) || Mathf.Abs(cur - z.Written) > 1e-4f) { z.Base = cur; z.Written = float.NaN; }
                if (step == 0 || z.Base <= 1f)
                {
                    if (!float.IsNaN(z.Written)) { z.Mat.SetFloat(TessId, z.Base); z.Written = float.NaN; }
                    continue;
                }
                float want = Mathf.Lerp(z.Base, 1f, step / (float)Steps);
                if (float.IsNaN(z.Written) || Mathf.Abs(want - z.Written) > 1e-4f) { z.Mat.SetFloat(TessId, want); z.Written = want; }
            }
        }

        private static void Restore(SkinState s)
        {
            foreach (var z in s.Zones)
                if (z.Mat != null && !float.IsNaN(z.Written) && z.Mat.HasProperty(TessId))
                {
                    // only where our value is still there: a value VaM wrote meanwhile stays
                    if (Mathf.Abs(z.Mat.GetFloat(TessId) - z.Written) <= 1e-4f) z.Mat.SetFloat(TessId, z.Base);
                    z.Written = float.NaN;
                }
        }

        /// <summary>Drops the entries of skins VaM has destroyed.</summary>
        public static int Prune() { return PersonBounds.Dead(Skins); }

        /// <summary>VaM's own _Tess back on every material we changed.</summary>
        public static void RestoreAll()
        {
            int n = 0;
            foreach (var s in Skins.Values) { foreach (var z in s.Zones) if (!float.IsNaN(z.Written)) n++; Restore(s); }
            if (n > 0 && Log != null) Log.LogInfo("TessellationByDistance: VaM's tessellation back on " + n + " zones");
            Skins.Clear();
        }

        /// <summary>For the state log: per skin drawn this frame, distance and tessellation value.</summary>
        public static string State()
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new System.Text.StringBuilder();
            int frame = Time.frameCount;
            foreach (var kv in Skins)
            {
                var s = kv.Value;
                if (s.Frame < frame - 1 || s.Zones.Count == 0 || kv.Key == null) continue;
                var z = s.Zones[0];
                sb.AppendFormat(inv, " ['{0}': {1} tessellated zones, {2:F2} m, step {3}/{4}, _Tess {5:F2} (VaM {6:F2})]", kv.Key.name, s.Zones.Count, s.Distance, s.Step, Steps,
                    z.Mat != null && z.Mat.HasProperty(TessId) ? z.Mat.GetFloat(TessId) : float.NaN, z.Base);
            }
            return sb.Length > 0 ? sb.ToString() : " no tessellated skin drawn";
        }
    }
}
