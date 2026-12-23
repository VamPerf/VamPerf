using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Diagnostic shadow test (off by default). Right after a scene load, changes every light through VaM's own
    /// light settings (AdjustLightV2 storable "Light": shadowsOn / shadowResolution / renderType), exactly like the
    /// light panel. N seconds later takes a screenshot from a separate camera at the eye camera's pose (the null
    /// HMD does not move, so the view is the same every run), then restores every changed setting and verifies it.
    /// Nothing is saved to disk: scenes in .var packages are read-only and VaM only saves on request.
    /// Overrides: PointShadowsOff | ShadowsOff (every light) | ShadowRes:Medium | ShadowRes:High | RenderType:Auto | StrongestOnly | Baseline
    /// ("Baseline" changes nothing but still takes the screenshot).
    /// </summary>
    internal static class LightTest
    {
        public static string Override = "";
        public static float ShotAfter = 42f;

        private sealed class Saved { public JSONStorable Js; public string Atom; public bool ShadowsOn; public string Res, Render; public float Bias = float.NaN; }
        private static readonly List<Saved> Changed = new List<Saved>();
        private static readonly BepInEx.Logging.ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("VamPerf LightTest");

        public static void OnSceneLoaded()
        {
            if (string.IsNullOrEmpty(Override) || ProfilerPlugin.Instance == null) return;
            Changed.Clear();
            var lights = new List<JSONStorable>();
            var names = new List<string>();
            foreach (var atom in SuperController.singleton.GetAtoms())
            {
                var js = atom.GetStorableByID("Light");
                if (js is AdjustLightV2) { lights.Add(js); names.Add(atom.uid); }
            }
            var sb = new StringBuilder("override " + Override + " on " + lights.Count + " lights:");
            int strongest = -1; float best = float.MinValue;
            for (int i = 0; i < lights.Count; i++)
            {
                var js = lights[i];
                bool on = js.GetBoolJSONParam("on").val;
                float intensity = js.GetFloatJSONParam("intensity").val;
                sb.AppendFormat(" [{0} {1} on={2} int={3:F2} shadows={4} res={5} render={6}]", names[i], js.GetStringChooserJSONParam("type").val, on,
                    intensity, js.GetBoolJSONParam("shadowsOn").val, js.GetStringChooserJSONParam("shadowResolution").val, js.GetStringChooserJSONParam("renderType").val);
                if (on && js.GetBoolJSONParam("shadowsOn").val && intensity > best) { best = intensity; strongest = i; }
            }
            Log.LogInfo(sb.ToString());
            if (Override.StartsWith("Isolate:")) { ProfilerPlugin.Instance.StartCoroutine(IsolatePoints(lights, names, Override.Substring(8))); return; }

            for (int i = 0; i < lights.Count; i++)
            {
                var js = lights[i];
                var shadows = js.GetBoolJSONParam("shadowsOn");
                var res = js.GetStringChooserJSONParam("shadowResolution");
                var render = js.GetStringChooserJSONParam("renderType");
                var s = new Saved { Js = js, Atom = names[i], ShadowsOn = shadows.val, Res = res.val, Render = render.val };
                bool change = false;
                if ((Override == "ShadowsOff" || (Override == "PointShadowsOff" && js.GetStringChooserJSONParam("type").val == "Point")) && shadows.val) { shadows.val = false; change = true; }
                else if (Override.StartsWith("ShadowRes:") && shadows.val && res.val != Override.Substring(10)) { res.val = Override.Substring(10); change = true; }
                else if (Override.StartsWith("RenderType:") && render.val != Override.Substring(11)) { render.val = Override.Substring(11); change = true; }   // Auto / ForcePixel / ForceVertex
                else if (Override.StartsWith("PointBias:") && js.GetStringChooserJSONParam("type").val == "Point")
                {
                    // VaM's own "shadow bias" slider of a point light (0 .. 0.03): for the skin shader's receiver-offset rule at other biases
                    var bias = js.GetFloatJSONParam("pointBias");
                    float want;
                    if (bias != null && float.TryParse(Override.Substring(10), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out want) && bias.val != want)
                    { s.Bias = bias.val; bias.val = want; change = true; Log.LogInfo(names[i] + ": point shadow bias " + s.Bias.ToString("0.000") + " -> " + bias.val.ToString("0.000")); }
                }
                else if (Override == "StrongestOnly" && i != strongest && shadows.val) { shadows.val = false; change = true; }
                if (change) Changed.Add(s);
            }
            Log.LogInfo("changed " + Changed.Count + " lights" + (Override == "StrongestOnly" && strongest >= 0 ? ", kept shadows on " + names[strongest] : ""));
            ProfilerPlugin.Instance.StartCoroutine(ShotThenRestore());
        }

        /// <summary>
        /// "Isolate:Point" / "Isolate:Spot" / "Isolate:name1,name2" (SkinShader calibration): from ShotAfter seconds, for
        /// each chosen light that is on: only that
        /// light on with its shadow, then only that light on without shadow; 5 s per state, shots (ViewShots) after 3 s.
        /// Then every light gets its own on/shadowsOn back (verified). Same timeline in a stock and in a SkinShader run.
        /// </summary>
        // which: a comma list of light types ("Point", "Spot") and/or light atom names
        private static IEnumerator IsolatePoints(List<JSONStorable> lights, List<string> names, string which)
        {
            var on0 = new bool[lights.Count]; var sh0 = new bool[lights.Count];
            for (int i = 0; i < lights.Count; i++) { on0[i] = lights[i].GetBoolJSONParam("on").val; sh0[i] = lights[i].GetBoolJSONParam("shadowsOn").val; }
            float t = Time.realtimeSinceStartup + ShotAfter;
            while (Time.realtimeSinceStartup < t) yield return null;
            for (int p = 0; p < lights.Count; p++)
            {
                string type = lights[p].GetStringChooserJSONParam("type").val;
                var list = which.Split(',', '+');   // '+' too: the test runner splits its value list at ','
                bool pick = Array.IndexOf(list, type) >= 0 || Array.IndexOf(list, names[p]) >= 0; // types and/or names, e.g. "Point,Spot"
                if (!on0[p] || !pick) continue;
                foreach (bool shadow in new[] { true, false })
                {
                    for (int i = 0; i < lights.Count; i++) lights[i].GetBoolJSONParam("on").val = i == p;
                    lights[p].GetBoolJSONParam("shadowsOn").val = shadow;
                    string tag = "iso_" + FileSafe(names[p]) + (shadow ? "_shadow" : "_noshadow");
                    Log.LogInfo("isolate: only " + names[p] + " on, shadows " + shadow);
                    float shot = Time.realtimeSinceStartup + 3f;
                    while (Time.realtimeSinceStartup < shot) yield return null;
                    yield return new WaitForEndOfFrame();
                    try { ViewShots.CaptureAll(tag); } catch (Exception e) { Log.LogWarning("isolate shot failed: " + e.Message); }
                    float next = Time.realtimeSinceStartup + 2f;
                    while (Time.realtimeSinceStartup < next) yield return null;
                }
            }
            // "None" in the list: one more state with every light off (what is left = environment light, emissive things)
            if (Array.IndexOf(which.Split(',', '+'), "None") >= 0)
            {
                for (int i = 0; i < lights.Count; i++) lights[i].GetBoolJSONParam("on").val = false;
                Log.LogInfo("isolate: every light off");
                float shot = Time.realtimeSinceStartup + 3f;
                while (Time.realtimeSinceStartup < shot) yield return null;
                yield return new WaitForEndOfFrame();
                try { ViewShots.CaptureAll("iso_zz_none"); } catch (Exception e) { Log.LogWarning("isolate shot failed: " + e.Message); }
                float next = Time.realtimeSinceStartup + 2f;
                while (Time.realtimeSinceStartup < next) yield return null;
            }
            int ok = 0;
            for (int i = 0; i < lights.Count; i++)
            {
                lights[i].GetBoolJSONParam("on").val = on0[i];
                lights[i].GetBoolJSONParam("shadowsOn").val = sh0[i];
                if (lights[i].GetBoolJSONParam("on").val == on0[i] && lights[i].GetBoolJSONParam("shadowsOn").val == sh0[i]) ok++;
                else Log.LogError("isolate restore mismatch on " + names[i]);
            }
            Log.LogInfo("isolate: restored " + ok + " of " + lights.Count + " lights (verified)");
        }

        // atom names can hold characters a file name cannot ("3PointLightSetup/LightBack", "InvisibleLight#3")
        private static string FileSafe(string name)
        {
            var sb = new StringBuilder(name.Length);
            foreach (char c in name) if (char.IsLetterOrDigit(c) || c == '-' || c == '.') sb.Append(c); else if (c != '#') sb.Append('-');
            return sb.ToString();
        }

        private static IEnumerator ShotThenRestore()
        {
            float until = Time.realtimeSinceStartup + ShotAfter;
            while (Time.realtimeSinceStartup < until) yield return null;
            yield return new WaitForEndOfFrame();
            try { ViewShots.CaptureAll("light_" + Override.Replace(":", "-") + "_" + DateTime.Now.ToString("HHmmss")); } catch (Exception e) { Log.LogWarning("screenshot failed: " + e); }
            Restore();
        }

        private static void Restore()
        {
            int ok = 0;
            foreach (var s in Changed)
            {
                if (s.Js == null) continue;
                s.Js.GetBoolJSONParam("shadowsOn").val = s.ShadowsOn;
                s.Js.GetStringChooserJSONParam("shadowResolution").val = s.Res;
                s.Js.GetStringChooserJSONParam("renderType").val = s.Render;
                if (!float.IsNaN(s.Bias)) { var bias = s.Js.GetFloatJSONParam("pointBias"); if (bias != null) bias.val = s.Bias; }
                if (s.Js.GetBoolJSONParam("shadowsOn").val == s.ShadowsOn && s.Js.GetStringChooserJSONParam("shadowResolution").val == s.Res &&
                    s.Js.GetStringChooserJSONParam("renderType").val == s.Render) ok++;
                else Log.LogError("restore mismatch on " + s.Atom);
            }
            Log.LogInfo("restored " + ok + " of " + Changed.Count + " lights (verified)");
            Changed.Clear();
        }
    }
}
