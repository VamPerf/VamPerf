using System.Collections.Generic;
using System.Globalization;
using BepInEx.Logging;
using GPUTools.Hair.Scripts;
using GPUTools.Hair.Scripts.Runtime.Physics;
using UnityEngine;
using HairRender = GPUTools.Hair.Scripts.Runtime.Render.HairRender;

namespace VamPerf.PersonLOD
{
    /// <summary>The viewer's position: VaM's centre camera target (headset or desktop camera), once per frame.</summary>
    internal static class Viewer
    {
        private static int _frame = -1; private static bool _valid; private static Vector3 _pos;

        public static bool Position(out Vector3 pos)
        {
            int frame = Time.frameCount;
            if (_frame != frame)
            {
                _frame = frame;
                Transform t = null;
                var sc = SuperController.singleton;
                if (sc != null)
                {
                    if (sc.centerCameraTarget != null) t = sc.centerCameraTarget.transform;
                    else if (sc.lookCamera != null) t = sc.lookCamera.transform;
                }
                if (t == null && Camera.main != null) t = Camera.main.transform;
                _valid = t != null;
                if (_valid) _pos = t.position;
            }
            pos = _pos;
            return _valid;
        }
    }

    /// <summary>
    /// Part "HairLOD" (off by default: its cost effect is not measured yet): cheaper simulated hair (VaM's GPUTools hair)
    /// when it is far from the viewer or not drawn at all.
    ///  - Strands: VaM draws "hairMultiplier" strands per guide hair with "curveDensity" points each (its own LOD values
    ///    FixedDetail / FixedDensity, read every frame). Up to FarM nothing is touched; beyond FarM both drop to
    ///    MinStrandFraction / MinCurveFraction of VaM's values, and the strand width goes up by the same factor as the
    ///    strand count went down, so the hair keeps its fullness. ONE switch, not a ramp: a different strand count
    ///    re-distributes all strands of the hair (measured: 16 -> 15 strands changed the hair's shadow pattern
    ///    on the skin), so a ramp would make the hair pop at every step while the viewer walks; the single switch happens
    ///    far away, with 10% hysteresis so it does not flip back and forth.
    ///  - Simulation: hair whose renderer is not drawn by any camera or shadow pass runs only every SimStepsHidden-th
    ///    physics step (it keeps following the head, just more slowly); hair beyond FarM can do the same with SimStepsFar
    ///    (1 = every step, the default). "Not drawn" needs real bounds: with VaM's 20 km box hair always counts as
    ///    drawn, so this rule only works together with TightBounds.
    /// Hair in VaM's styling mode and hair that does not use VaM's fixed LOD values is left alone. Runtime only: VaM's
    /// values go back when the hair is near again, when the part is switched off and when the plugin is destroyed; a
    /// value VaM writes meanwhile (the user's sliders) becomes the new base value.
    /// </summary>
    internal static class HairLod
    {
        public static bool On;
        public static float FarM = 5f, MinStrandFraction = 0.5f, MinCurveFraction = 0.5f;
        public static int SimStepsHidden = 4, SimStepsFar = 1;
        public static float ForceDistanceM = -1f;
        public static ManualLogSource Log;

        private const float MaxWidthFactor = 3f;

        private sealed class Hair
        {
            public HairSettings Settings; public HairRender Render;
            public int BaseDetail, BaseDensity, WroteDetail = -1, WroteDensity = -1;
            public float BaseWidth, WroteWidth = float.NaN;
            public int Div = 1, Counter, Skipped, Frame = -1; public bool Far;
            public float Distance; public bool Visible = true;
        }
        private static readonly Dictionary<HairRender, Hair> ByRender = new Dictionary<HairRender, Hair>();
        private static readonly Dictionary<GPHairPhysics, Hair> ByPhysics = new Dictionary<GPHairPhysics, Hair>();

        /// <summary>Right after VaM's per-frame hair update (HairRender.Dispatch).</summary>
        public static void OnHairDispatch(HairRender render)
        {
            if (!On)
            {
                if (ByRender.Count > 0) RestoreAll();
                return;
            }
            Hair h;
            if (!ByRender.TryGetValue(render, out h))
            {
                var parent = render.transform.parent;
                var settings = parent != null ? parent.GetComponent<HairSettings>() : null;
                if (settings == null) return;
                h = new Hair { Settings = settings, Render = render };
                ByRender[render] = h;
                var physics = render.GetComponent<GPHairPhysics>();
                if (physics != null) ByPhysics[physics] = h;
            }
            if (h.Settings == null) return;
            h.Frame = Time.frameCount;
            var lod = h.Settings.LODSettings;
            var phys = h.Settings.PhysicsSettings;
            if (lod == null || phys == null || h.Settings.StandsSettings == null || !lod.UseFixedSettings || phys.StyleMode)
            {
                Restore(h); h.Div = 1; h.Far = false;
                return;
            }
            // values that are not the ones we wrote were set by VaM (first sight, or the user's sliders): new base values
            if (h.WroteDetail < 0 || lod.FixedDetail != h.WroteDetail) { h.BaseDetail = lod.FixedDetail; h.WroteDetail = -1; }
            if (h.WroteDensity < 0 || lod.FixedDensity != h.WroteDensity) { h.BaseDensity = lod.FixedDensity; h.WroteDensity = -1; }
            if (float.IsNaN(h.WroteWidth) || Mathf.Abs(lod.FixedWidth - h.WroteWidth) > 1e-9f) { h.BaseWidth = lod.FixedWidth; h.WroteWidth = float.NaN; }

            float d;
            if (ForceDistanceM >= 0f) d = ForceDistanceM;
            else
            {
                Vector3 cam;
                if (!Viewer.Position(out cam)) return;
                d = (h.Settings.StandsSettings.HeadCenterWorld - cam).magnitude;
            }
            h.Distance = d;
            h.Far = d > (h.Far ? FarM * 0.9f : FarM);   // hysteresis: back to VaM's values only 10% closer than FarM
            if (!h.Far) Restore(h);
            else
            {
                int detail = Mathf.Max(1, Mathf.RoundToInt(h.BaseDetail * MinStrandFraction));
                int density = Mathf.Max(2, Mathf.RoundToInt(h.BaseDensity * MinCurveFraction));
                detail = Mathf.Min(detail, h.BaseDetail); density = Mathf.Min(density, h.BaseDensity);
                float width = h.BaseWidth * Mathf.Min(MaxWidthFactor, h.BaseDetail / (float)detail);
                if (lod.FixedDetail != detail) lod.FixedDetail = detail;
                if (lod.FixedDensity != density) lod.FixedDensity = density;
                if (Mathf.Abs(lod.FixedWidth - width) > 1e-9f) lod.FixedWidth = width;
                h.WroteDetail = detail; h.WroteDensity = density; h.WroteWidth = width;
            }
            h.Visible = render.IsVisible;
            h.Div = !h.Visible ? Mathf.Max(1, SimStepsHidden) : (h.Far ? Mathf.Max(1, SimStepsFar) : 1);
        }

        /// <summary>Before a physics step of one hair: false = leave this step out.</summary>
        public static bool OnFixedDispatch(GPHairPhysics physics)
        {
            if (!On) return true;
            Hair h;
            if (!ByPhysics.TryGetValue(physics, out h) || h.Div <= 1) return true;
            // only while the per-frame update still runs for this hair (otherwise it was disabled or removed)
            if (h.Frame < Time.frameCount - 2) return true;
            if (++h.Counter % h.Div == 0) return true;
            h.Skipped++;
            return false;
        }

        private static void Restore(Hair h)
        {
            if (h.Settings == null) return;
            var lod = h.Settings.LODSettings;
            if (lod == null) return;
            // only where our value is still there: a value VaM wrote meanwhile stays
            if (h.WroteDetail >= 0 && lod.FixedDetail == h.WroteDetail) lod.FixedDetail = h.BaseDetail;
            if (h.WroteDensity >= 0 && lod.FixedDensity == h.WroteDensity) lod.FixedDensity = h.BaseDensity;
            if (!float.IsNaN(h.WroteWidth) && Mathf.Abs(lod.FixedWidth - h.WroteWidth) <= 1e-9f) lod.FixedWidth = h.BaseWidth;
            h.WroteDetail = -1; h.WroteDensity = -1; h.WroteWidth = float.NaN;
        }

        /// <summary>Drops the entries of hair VaM has destroyed.</summary>
        public static int Prune() { return PersonBounds.Dead(ByRender) + PersonBounds.Dead(ByPhysics); }

        /// <summary>VaM's own hair values back everywhere, every physics step runs again.</summary>
        public static void RestoreAll()
        {
            int n = 0;
            foreach (var h in ByRender.Values) { if (h.WroteDetail >= 0) n++; Restore(h); h.Div = 1; }
            if (n > 0 && Log != null) Log.LogInfo("HairLOD: VaM's strand values back on " + n + " hair items");
            ByRender.Clear(); ByPhysics.Clear();
        }

        /// <summary>For the state log.</summary>
        public static string State()
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new System.Text.StringBuilder();
            int frame = Time.frameCount;
            foreach (var h in ByRender.Values)
            {
                if (h.Frame < frame - 1 || h.Settings == null) continue;
                var lod = h.Settings.LODSettings;
                sb.AppendFormat(inv, " ['{0}': {1:F2} m ({2}), strands {3} (VaM {4}), curve points {5} (VaM {6}), width x{7:F2}, {8}, sim every {9}. step, {10} steps left out]",
                    h.Settings.name, h.Distance, h.Far ? "far" : "near", lod.FixedDetail, h.BaseDetail, lod.FixedDensity, h.BaseDensity,
                    h.BaseWidth > 0f ? lod.FixedWidth / h.BaseWidth : 1f, h.Visible ? "drawn" : "not drawn", h.Div, h.Skipped);
            }
            return sb.Length > 0 ? sb.ToString() : " no simulated hair with fixed LOD values";
        }
    }
}
