using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Test only (v0.5): open the BepInEx Configuration Manager's window (installed by the user, not ours) at seconds after a scene
    /// load with a search text, and take a screenshot of VaM's window 1.5 s later (viewshot_settings_*.png), so our modules'
    /// window parts (PluginManager lists, RealismStack LUT picker) can be looked at without anyone pressing a key. The window is
    /// reached by reflection on its public DisplayingWindow / SearchString properties; nothing of it is referenced or shipped.
    /// </summary>
    internal static class SettingsWindowShots
    {
        public static readonly List<KeyValuePair<float, string>> Steps = new List<KeyValuePair<float, string>>();
        private static readonly BepInEx.Logging.ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("VamPerf SettingsShots");

        public static void Parse(string text)
        {
            foreach (var s in (text ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int c = s.IndexOf(':');
                if (c > 0 && float.TryParse(s.Substring(0, c).Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float t))
                    Steps.Add(new KeyValuePair<float, string>(t, s.Substring(c + 1).Trim()));
            }
        }

        public static void OnSceneLoaded()
        {
            if (Steps.Count > 0 && ProfilerPlugin.Instance != null) ProfilerPlugin.Instance.StartCoroutine(Run());
        }

        private static IEnumerator Run()
        {
            float t0 = Time.realtimeSinceStartup;
            object cm = null;
            foreach (var kv in Steps)
            {
                while (Time.realtimeSinceStartup - t0 < kv.Key) yield return null;
                if (cm == null)
                {
                    BepInEx.PluginInfo info;
                    if (BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("com.bepis.bepinex.configurationmanager", out info) && info.Instance != null) cm = info.Instance;
                    if (cm == null) { Log.LogWarning("settings window: the Configuration Manager is not installed"); yield break; }
                }
                bool ok = Set(cm, "DisplayingWindow", true); // first: the search needs the window's lists (set before = exception)
                for (int f = 0; f < 5; f++) yield return null;
                ok &= Set(cm, "SearchString", kv.Value);
                Log.LogInfo("settings window open, search '" + kv.Value + "'" + (ok ? "" : " (a property was not found)"));
                float until = Time.realtimeSinceStartup + 1.5f;
                while (Time.realtimeSinceStartup < until) yield return null;
                string file = Path.Combine(ProfilerPlugin.OutDir, "viewshot_settings_" + Safe(kv.Value) + ".png");
                ScreenCapture.CaptureScreenshot(file);
                Log.LogInfo("settings window screenshot " + file);
                yield return null; yield return null;
                Set(cm, "DisplayingWindow", false);
            }
        }

        private static bool Set(object o, string name, object value)
        {
            try
            {
                var p = o.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (p == null || !p.CanWrite) return false;
                p.SetValue(o, value, null);
                return true;
            }
            catch (Exception e) { Log.LogWarning("settings window: " + name + ": " + e.Message); return false; }
        }

        private static string Safe(string s)
        {
            var b = new System.Text.StringBuilder();
            foreach (char ch in s) b.Append(char.IsLetterOrDigit(ch) ? ch : '_');
            return b.Length > 0 ? b.ToString() : "all";
        }
    }
}
