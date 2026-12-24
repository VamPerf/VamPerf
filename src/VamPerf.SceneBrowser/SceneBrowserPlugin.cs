using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using SimpleJSON;
using uFileBrowser;
using UnityEngine;
using VamPerf.PackageIndex;

namespace VamPerf.SceneBrowser
{
    /// <summary>The hub's scene classification inside VaM's own file browser: "[Main]" / "[Variant]" / "[Lite]" / "[Look demo]" in
    /// front of a package scene's name, and optionally look-demo scenes hidden. Reads BepInEx\VamPerf\scene_classes.json (written
    /// by the hub); without that file nothing changes. One patch: VaM's FileBrowser.SyncDisplayed (it lays out one page).</summary>
    [BepInPlugin(Guid, "VamPerf SceneBrowser", "1.0.0")]
    public class SceneBrowserPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.scenebrowser";
        private static ManualLogSource _log;
        private static ConfigEntry<bool> _labels, _hideDemos;
        private static FieldInfo _sorted;
        private static MethodInfo _hide;
        private static bool _on;
        private static volatile SceneClasses _classes;        // swapped whole by the reader thread
        private static string _file, _readError;
        private static DateTime _fileTime = DateTime.MinValue;
        private static float _nextCheck;
        private static int _reading;
        private static object _savedList;                     // VaM's own list while a page is laid out without look demos
        private static FileBrowser _savedFor;
        private static bool _loggedLoad;
        private static int _lastHidden = -1, _lastTotal = -1;

        private static VamPerf.Shared.ModuleStatus _status;
        private bool _statusOn;
        // end of start-up (after every Awake): running unless a failure was reported
        private void Start()
        {
            if (_statusOn && _status.State == VamPerf.Shared.ModuleStatus.Off) _status.Set(VamPerf.Shared.ModuleStatus.Running);
            // read before the first browser opens: nothing lays its first page out again once the classes are there
            if (_on) { try { Refresh(); } catch (Exception e) { Logger.LogWarning("SceneBrowser: " + _file + " not checked yet: " + e.Message); } }
        }

        private void Awake()
        {
            _status = new VamPerf.Shared.ModuleStatus("SceneBrowser", Info.Metadata.Version.ToString());
            _log = Logger;
            // bound first so both show in the settings window also while the module is off
            _labels = Config.Bind("Browser", "Labels", true, "Put the class in front of a package scene's name: [Main], [Variant], [Lite], [Look demo].");
            _hideDemos = Config.Bind("Browser", "HideLookDemos", false, "Hide scenes the hub classes as look demos (scenes that only show a look package). Takes effect at the next page shown.");
            if (!Config.Bind("General", "Enabled", false, "Show the hub's scene classes in VaM's file browser (needs the hub: it writes BepInEx\\VamPerf\\scene_classes.json).").Value)
            {
                Logger.LogInfo("SceneBrowser: off (General.Enabled = false)");
                _status.Set(VamPerf.Shared.ModuleStatus.Off, "Switched off in its settings.");
                return;
            }
            _statusOn = true;
            Compat.Check(Logger);
            try
            {
                Type t = typeof(FileBrowser);
                const BindingFlags f = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                MethodInfo sync = Compat.Find(Logger, t, "SyncDisplayed", typeof(void));
                _sorted = t.GetField("sortedFilesAndDirs", f);
                _hide = Compat.Find(Logger, t, "HideButton", typeof(void), typeof(FileButton));
                if (sync == null || _hide == null || _sorted == null || _sorted.FieldType != typeof(List<FileBrowser.FileAndDirInfo>))
                {
                    Logger.LogWarning("SceneBrowser: VaM's file browser is not as expected: off");
                    _status.Set(VamPerf.Shared.ModuleStatus.StoodDown, "VaM's file browser is not as expected (another VaM build?).");
                    return;
                }
                _file = Path.Combine(Path.Combine(Paths.BepInExRootPath, "VamPerf"), "scene_classes.json");
                const BindingFlags s = BindingFlags.Static | BindingFlags.NonPublic;
                Type me = typeof(SceneBrowserPlugin);
                // prefix first (the shortened list is what every other patch and VaM see), the list back after everything else
                new Harmony(Guid).Patch(sync,
                    prefix: new HarmonyMethod(me.GetMethod(nameof(SyncPrefix), s)) { priority = Priority.First },
                    postfix: new HarmonyMethod(me.GetMethod(nameof(SyncPostfix), s)) { priority = Priority.Last },
                    finalizer: new HarmonyMethod(me.GetMethod(nameof(SyncFinalizer), s)));
                _on = true;
                Logger.LogInfo("SceneBrowser: on (labels " + _labels.Value + ", hide look demos " + _hideDemos.Value + "); classes from " + _file);
            }
            catch (Exception e) { _on = false; Logger.LogError("SceneBrowser: not set up: " + e); _status.Set(VamPerf.Shared.ModuleStatus.Failed, "Could not set up its browser hooks: " + e.Message); }
        }

        // the file is checked at most every 2 s while a browser lays out pages; a changed file is read on a worker thread
        private static void Refresh()
        {
            if (Time.unscaledTime < _nextCheck || _reading != 0) return;
            _nextCheck = Time.unscaledTime + 2f;
            DateTime t = File.Exists(_file) ? File.GetLastWriteTimeUtc(_file) : DateTime.MinValue;
            if (t == _fileTime) return;
            _fileTime = t;
            if (t == DateTime.MinValue) { _classes = null; return; }
            Interlocked.Exchange(ref _reading, 1);
            string path = _file;
            new Thread(() =>
            {
                try { _classes = Parse(File.ReadAllText(path)); _readError = null; }
                catch (Exception e) { _classes = null; _readError = e.Message; }
                finally { Interlocked.Exchange(ref _reading, 0); }
            }) { IsBackground = true, Name = "VamPerf SceneBrowser read" }.Start();
        }

        // format 1 (the hub's contract): { format: 1, packages: { uid: { scenes: { path: class } } } }; another format = nothing
        private static SceneClasses Parse(string text)
        {
            var root = JSON.Parse(text) as JSONClass;
            if (root == null || root["format"].AsInt != 1) throw new Exception("not format 1");
            var c = new SceneClasses();
            var packages = root["packages"] as JSONClass;
            if (packages == null) return c;
            foreach (string uid in packages.Keys)
            {
                var scenes = packages[uid]["scenes"] as JSONClass;
                if (scenes == null) continue;
                foreach (string path in scenes.Keys) c.Add(uid, path, scenes[path].Value);
            }
            return c;
        }

        private static string KindOf(SceneClasses c, FileBrowser.FileAndDirInfo e)
        {
            var fe = e.FileEntry;
            return fe == null ? null : c.KindOf(fe.Uid);
        }

        private static void SyncPrefix(FileBrowser __instance)
        {
            if (!_on) return;
            try
            {
                Refresh();
                if (!_loggedLoad && (_classes != null || _readError != null))
                {
                    _loggedLoad = true;
                    _log.LogInfo(_classes != null ? "SceneBrowser: classes of " + _classes.Packages + " packages read" : "SceneBrowser: " + _file + " not read (" + _readError + "): no classes shown");
                }
                var c = _classes;
                if (c == null || !_hideDemos.Value) return;
                var list = (List<FileBrowser.FileAndDirInfo>)_sorted.GetValue(__instance);
                if (list == null) return;
                List<FileBrowser.FileAndDirInfo> kept = null;
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (KindOf(c, e) == "lookdemo")
                    {
                        if (kept == null) { kept = new List<FileBrowser.FileAndDirInfo>(list.Count); for (int j = 0; j < i; j++) kept.Add(list[j]); }
                        if (e.button != null) _hide.Invoke(__instance, new object[] { e.button }); // a button shown on the last page
                    }
                    else if (kept != null) kept.Add(e);
                }
                int hidden = kept == null ? 0 : list.Count - kept.Count;
                if (hidden != _lastHidden || list.Count != _lastTotal) { _lastHidden = hidden; _lastTotal = list.Count; _log.LogInfo("SceneBrowser: " + hidden + " look demo(s) hidden of " + list.Count + " entries"); }
                if (kept == null) return;
                _savedList = list; _savedFor = __instance;
                _sorted.SetValue(__instance, kept); // VaM's own page count and "x-y of N" then follow the shorter list
            }
            catch (Exception e) { Fail(e, __instance); }
        }

        private static void SyncPostfix(FileBrowser __instance)
        {
            if (!_on) return;
            try
            {
                var c = _classes;
                var list = (List<FileBrowser.FileAndDirInfo>)(_savedFor == __instance && _savedList != null ? _savedList : _sorted.GetValue(__instance));
                if (list == null) return;
                bool show = c != null && _labels.Value;
                foreach (var e in list)
                {
                    FileButton b = e.button;
                    if (b == null || b.label == null || e.FileEntry == null) continue;
                    string want = show ? SceneClasses.Label(b.text, KindOf(c, e)) : b.text; // VaM's own name, so nothing ever doubles
                    if (b.label.text != want) b.label.text = want;
                }
            }
            catch (Exception e) { Fail(e, __instance); }
        }

        private static void SyncFinalizer(FileBrowser __instance)
        {
            if (_savedFor != __instance || _savedList == null) return;
            try { _sorted.SetValue(__instance, _savedList); }
            catch (Exception e) { _log.LogError("SceneBrowser: VaM's list could not be put back: " + e.Message); }
            finally { _savedList = null; _savedFor = null; }
        }

        // anything unexpected: VaM's list back, the part off for the session (VaM's browser as it is)
        private static void Fail(Exception e, FileBrowser fb)
        {
            _on = false;
            SyncFinalizer(fb);
            try // VaM's own names back on the buttons that show our classes
            {
                var list = fb != null ? (List<FileBrowser.FileAndDirInfo>)_sorted.GetValue(fb) : null;
                if (list != null) foreach (var x in list) if (x.button != null && x.button.label != null && x.button.label.text != x.button.text) x.button.label.text = x.button.text;
            }
            catch { }
            _log.LogError("SceneBrowser: stopped for this session: " + e);
            if (_status != null) _status.Set(VamPerf.Shared.ModuleStatus.Failed, "Stopped for this session after an error; VaM's browser list is as VaM makes it.");
        }
    }
}
