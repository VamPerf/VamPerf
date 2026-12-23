using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using uFileBrowser;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Scene browser timing (test only, SceneBrowserTestAfterSeconds): some seconds after a scene load it opens VaM's
    /// "Load Scene" browser the way the menu button does (SuperController.LoadSceneDialog), clicks the first flattened
    /// shortcut (every scene of every package in one list), turns a page, closes, opens again and closes. Per step: the
    /// time of the call itself, the longest frame in the 1.5 s after it (UI layout runs at the end of the frame), the
    /// number of files and file buttons, and where the time went (inclusive times of the browser's own methods).
    /// Output: log lines + browser_*.csv. Nothing is selected, no scene is loaded.
    /// </summary>
    internal static class BrowserTest
    {
        public static float After = -1f;
        private static ManualLogSource _log;
        private static readonly Dictionary<string, double> Ms = new Dictionary<string, double>();
        private static readonly Dictionary<string, int> Calls = new Dictionary<string, int>();
        private static readonly string[][] Targets =
        {
            new[] { "uFileBrowser.FileBrowser", "GotoDirectory" }, new[] { "uFileBrowser.FileBrowser", "UpdateFileList" },
            new[] { "uFileBrowser.FileBrowser", "UpdateFileListCacheThreadSafe" }, new[] { "uFileBrowser.FileBrowser", "UpdateDirectoryList" },
            new[] { "uFileBrowser.FileBrowser", "SyncDisplayed" }, new[] { "uFileBrowser.FileBrowser", "SyncSort" },
            new[] { "uFileBrowser.FileBrowser", "CreateFileButton" }, new[] { "uFileBrowser.FileBrowser", "SetShortCuts" },
            new[] { "uFileBrowser.FileBrowser", "CreateShortCutButton" },
            new[] { "MVR.FileManagement.FileManager", "GetShortCutsForDirectory" }, new[] { "MVR.FileManagement.FileManager", "FindAllFilesRegex" },
            new[] { "MVR.FileManagement.FileManager", "FindVarFilesRegex" }, new[] { "MVR.FileManagement.FileManager", "FindRegularFilesRegex" },
        };
        private static bool _running;

        public static void Apply(Harmony harmony, ManualLogSource log)
        {
            _log = log;
            var prefix = new HarmonyMethod(typeof(BrowserTest).GetMethod(nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic));
            var postfix = new HarmonyMethod(typeof(BrowserTest).GetMethod(nameof(Postfix), BindingFlags.Static | BindingFlags.NonPublic));
            foreach (var t in Targets)
            {
                var type = AccessTools.TypeByName(t[0]);
                if (type == null) { log.LogWarning("[BrowserTest] type not found: " + t[0]); continue; }
                foreach (var m in AccessTools.GetDeclaredMethods(type))
                {
                    if (m.Name != t[1] || m.IsAbstract || m.IsGenericMethodDefinition) continue;
                    try { harmony.Patch(m, prefix, postfix); } catch (Exception e) { log.LogWarning("[BrowserTest] could not time " + t[1] + ": " + e.Message); }
                }
            }
        }

        private static void Prefix(out long __state) { __state = _running ? Stopwatch.GetTimestamp() : 0; }
        private static void Postfix(long __state, MethodBase __originalMethod)
        {
            if (__state == 0) return;
            double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
            string n = __originalMethod.Name;
            double a; Ms.TryGetValue(n, out a); Ms[n] = a + ms;
            int c; Calls.TryGetValue(n, out c); Calls[n] = c + 1;
        }

        public static void OnSceneLoaded()
        {
            if (After >= 0f && ProfilerPlugin.Instance != null && !_started) { _started = true; ProfilerPlugin.Instance.StartCoroutine(Run()); }
        }
        private static bool _started;

        private static IEnumerator Run()
        {
            float until = Time.realtimeSinceStartup + After;
            while (Time.realtimeSinceStartup < until) yield return null;
            var sc = SuperController.singleton;
            FileBrowser fb = sc != null ? sc.fileBrowserUI : null;
            if (fb == null) { _log.LogWarning("[BrowserTest] no file browser"); yield break; }
            const BindingFlags f = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            FieldInfo filesF = typeof(FileBrowser).GetField("cachedFiles", f), dirsF = typeof(FileBrowser).GetField("cachedDirs", f),
                      shortF = typeof(FileBrowser).GetField("shortCutButtons", f), shownF = typeof(FileBrowser).GetField("displayedFileButtons", f), sortedF = typeof(FileBrowser).GetField("sortedFilesAndDirs", f);
            StreamWriter csv = null;
            try { csv = new StreamWriter(Path.Combine(ProfilerPlugin.OutDir, "browser_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv")) { AutoFlush = true }; csv.WriteLine("step,call_ms,longest_frame_ms,files,dirs,shown,detail"); }
            catch (Exception e) { _log.LogWarning("[BrowserTest] csv: " + e.Message); }

            var steps = new List<KeyValuePair<string, Action>>();
            steps.Add(new KeyValuePair<string, Action>("open", () => sc.LoadSceneDialog()));
            steps.Add(new KeyValuePair<string, Action>("all scenes (flattened shortcut)", () =>
            {
                var list = shortF != null ? shortF.GetValue(fb) as IList : null;
                int pick = -1;
                if (list != null) for (int i = 0; i < list.Count; i++) { var b = list[i] as ShortCutButton; if (b != null && b.flatten) { pick = i; break; } }
                if (pick < 0) throw new Exception("no flattened shortcut among " + (list != null ? list.Count : 0) + " shortcut buttons");
                fb.OnShortCutClick(pick);
            }));
            steps.Add(new KeyValuePair<string, Action>("next page", () => fb.NextPage()));
            steps.Add(new KeyValuePair<string, Action>("close", () => fb.Hide()));
            steps.Add(new KeyValuePair<string, Action>("open again", () => sc.LoadSceneDialog()));
            steps.Add(new KeyValuePair<string, Action>("close again", () => fb.Hide()));
            // the floor of any button building: Unity's Instantiate of VaM's file button prefab alone, 100 times (destroyed again)
            steps.Add(new KeyValuePair<string, Action>("100 x Instantiate of the file button prefab", () =>
            {
                for (int i = 0; i < 100; i++) UnityEngine.Object.Destroy(UnityEngine.Object.Instantiate(fb.fileButtonPrefab, Vector3.zero, Quaternion.identity));
            }));

            foreach (var step in steps)
            {
                Ms.Clear(); Calls.Clear();
                string error = null;
                _running = true;
                var sw = Stopwatch.StartNew();
                try { step.Value(); } catch (Exception e) { error = e.Message; }
                sw.Stop();
                _running = false;
                float longest = 0f, end = Time.realtimeSinceStartup + 1.5f;
                yield return null; // the frame that holds the call (its end runs the UI layout) is measured by the next frame's delta
                while (Time.realtimeSinceStartup < end) { if (Time.unscaledDeltaTime > longest) longest = Time.unscaledDeltaTime; yield return null; }
                int files = Count(filesF, fb), dirs = Count(dirsF, fb), shown = Count(shownF, fb);
                // what the page shows, in list order: the same in every build that shows the same page
                string pageInfo = "";
                try
                {
                    var sorted = sortedF != null ? sortedF.GetValue(fb) as List<FileBrowser.FileAndDirInfo> : null;
                    uint h = 2166136261; int on = 0, labelled = 0; string firstName = null, lastName = null, labelEx = null;
                    if (sorted != null)
                        foreach (var info in sorted)
                        {
                            if (info.button == null || !info.button.gameObject.activeSelf) continue;
                            on++; if (firstName == null) firstName = info.Name; lastName = info.Name;
                            // a label that differs from VaM's own name = another plugin's text (SceneBrowser's classes)
                            if (info.button.label != null && info.button.label.text != info.button.text) { labelled++; if (labelEx == null) labelEx = info.button.label.text; }
                            foreach (char ch in info.FullName) { h ^= ch; h *= 16777619; }
                        }
                    pageInfo = " page: " + on + " active, hash " + h.ToString("X8") + ", '" + firstName + "' .. '" + lastName + "', text '" + (fb.showingCountText != null ? fb.showingCountText.text : "") + "', labels changed " + labelled + (labelEx != null ? " (e.g. '" + labelEx + "')" : "");
                }
                catch (Exception e) { pageInfo = " page: " + e.Message; }
                var names = new List<string>(Ms.Keys);
                names.Sort((a, b) => Ms[b].CompareTo(Ms[a]));
                var detail = new System.Text.StringBuilder();
                foreach (string n in names) detail.Append(n).Append(' ').Append(Ms[n].ToString("F1", CultureInfo.InvariantCulture)).Append(" ms x").Append(Calls[n]).Append("; ");
                string line = string.Format(CultureInfo.InvariantCulture, "[BrowserTest] {0}: call {1:F1} ms, longest frame after it {2:F1} ms, files {3}, folders {4}, buttons shown {5}{6} | {7}",
                    step.Key, sw.Elapsed.TotalMilliseconds, longest * 1000f, files, dirs, shown, (error != null ? " ERROR " + error : "") + pageInfo, detail);
                _log.LogInfo(line);
                if (csv != null) csv.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1:F1},{2:F1},{3},{4},{5},{6}", step.Key.Replace(',', ';'), sw.Elapsed.TotalMilliseconds, longest * 1000f, files, dirs, shown, (error != null ? "ERROR " + error + " " : "") + detail.ToString().Replace(',', ' ')));
            }
            if (csv != null) csv.Dispose();
        }

        private static int Count(FieldInfo field, object o)
        {
            var c = field != null ? field.GetValue(o) as ICollection : null;
            if (c != null) return c.Count;
            var e = field != null ? field.GetValue(o) as IEnumerable : null; // HashSet<T> is not an ICollection
            if (e == null) return -1;
            int n = 0; foreach (var x in e) n++;
            return n;
        }
    }
}
