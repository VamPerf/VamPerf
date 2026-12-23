using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using MVR.Hub;
using UnityEngine;
using VamPerf.PackageIndex;

namespace VamPerf.Stability
{
    /// <summary>
    /// The hub's "download all missing packages" (the hub may not download from the Hub itself, so VaM's OWN downloader does it):
    /// get_missing.txt (GetMissingRequest) is read and DELETED at start; once VaM's start scene is up, VaM's own Hub calls run in
    /// order: OpenMissingPackagesPanel (VaM asks the Hub about its missing packages), DownloadAllMissingPackages, and its download
    /// queue runs to the end (VaM refreshes its packages itself when the queue empties). Progress goes to get_missing_status.json
    /// (rewritten about once a second, flushed: late writes are lost in a power cut); with quit=1 VaM quits 3 s after the end.
    /// VaM runs in the background meanwhile (the hub minimises it); the old value comes back at the end. Any failure = "failed".
    /// </summary>
    internal sealed class GetMissing
    {
        private const float FindTimeoutSeconds = 60f, QuietSeconds = 2f, StartTimeoutSeconds = 180f, StallSeconds = 300f;
        private static volatile bool _found, _findError, _feed;
        private static FieldInfo _missingF, _namesF, _isDownloadedF, _progressF;

        private readonly string _statusFile = Path.Combine(StabilityPlugin.OutDir, "get_missing_status.json");
        private readonly bool _quit;
        private bool _oldBackground, _ended;
        private int _frame = -1;
        private float _time, _phaseAt, _quietSince = -1f, _quitAt = -1f, _nextWrite, _startDeadline, _movedAt;
        private string _lastSig = "";
        private string _state = "starting", _error, _current = "";
        private int _total, _onHub, _downloaded, _failed;
        private readonly List<string> _notOnHub = new List<string>(), _failedNames = new List<string>();
        private List<HubResourcePackage> _queued;

        /// <summary>true from a taken request until its end: no start scene is loaded meanwhile.</summary>
        public bool Active { get { return !_ended; } }

        private GetMissing(bool quit) { _quit = quit; }

        /// <summary>The request, or null when there is none (or it is refused).</summary>
        public static GetMissing Take(Harmony harmony)
        {
            string file = Path.Combine(StabilityPlugin.OutDir, "get_missing.txt");
            if (!File.Exists(file)) return null;
            string text; long fileUnix;
            try { text = File.ReadAllText(file); fileUnix = Unix(File.GetLastWriteTimeUtc(file)); File.Delete(file); }
            catch (Exception e) { StabilityPlugin.Log.LogWarning("get missing: " + file + " not taken (" + e.Message + ")"); return null; }
            bool quit; string why;
            if (!GetMissingRequest.Parse(text, fileUnix, Unix(DateTime.UtcNow), out quit, out why)) { StabilityPlugin.Log.LogWarning("get missing request ignored: " + why); return null; }
            var g = new GetMissing(quit);
            g._startDeadline = Time.realtimeSinceStartup + StartTimeoutSeconds; // a start scene that never ends must not keep VaM waiting hidden
            g._oldBackground = Application.runInBackground;
            Application.runInBackground = true;
            try
            {
                var t = typeof(HubBrowse);
                const BindingFlags f = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                _missingF = t.GetField("missingPackages", f); _namesF = t.GetField("checkMissingPackageNames", f);
                _progressF = typeof(HubResourcePackage).GetField("downloadProgressJSON", f);
                _isDownloadedF = typeof(HubResourcePackage).GetField("isDownloadedJSON", f); // set when a download arrives (NeedsDownload only after VaM's refresh at the end)
                var ok = Compat.Find(StabilityPlugin.Log, t, "FindMissingPackagesCallback", typeof(void), typeof(SimpleJSON.JSONNode));
                var err = Compat.Find(StabilityPlugin.Log, t, "FindMissingPackagesErrorCallback", typeof(void), typeof(string));
                var names = AccessTools.PropertyGetter(typeof(MVR.FileManagement.PackageBuilder), "MissingPackageNames");
                if (_missingF == null || _namesF == null || ok == null || err == null || names == null || names.ReturnType != typeof(List<string>)) throw new Exception("VaM's Hub code is not as expected");
                harmony.Patch(ok, null, new HarmonyMethod(typeof(GetMissing).GetMethod(nameof(FoundPost), BindingFlags.Static | BindingFlags.NonPublic)));
                harmony.Patch(err, null, new HarmonyMethod(typeof(GetMissing).GetMethod(nameof(ErrorPost), BindingFlags.Static | BindingFlags.NonPublic)));
                harmony.Patch(names, null, new HarmonyMethod(typeof(GetMissing).GetMethod(nameof(NamesPost), BindingFlags.Static | BindingFlags.NonPublic)));
                _feed = true;
            }
            catch (Exception e) { g.Fail(e.Message, Time.realtimeSinceStartup); return g; }
            StabilityPlugin.Log.LogInfo("get missing requested by the hub (quit when done: " + quit + "): runs after VaM's start scene");
            g.Write(true);
            return g;
        }

        // VaM fills MissingPackageNames only in PackageBuilder.SyncPackagesList, i.e. once its Package Manager screen was built; on a
        // fresh start nobody opened it, the list is empty and "Download all" asked the Hub for nothing (0 of ~122 in a test).
        // While a request runs, an empty list is rebuilt by VaM's own rule from that method (every package's missing dependencies,
        // packages marked "ignore missing dependency errors" left out).
        private static void NamesPost(ref List<string> __result)
        {
            if (!_feed || (__result != null && __result.Count > 0)) return;
            try
            {
                var set = new HashSet<string>();
                foreach (var p in MVR.FileManagement.FileManager.GetPackages())
                    if (p != null && !p.IgnoreMissingDependencyErrors && p.PackageDependenciesMissing != null)
                        foreach (var n in p.PackageDependenciesMissing) set.Add(n);
                var list = new List<string>(set);
                list.Sort();
                __result = list;
            }
            catch { _feed = false; } // never throw into VaM's getter: VaM's own (empty) list stays
        }

        private static void FoundPost() { _found = true; }
        private static void ErrorPost() { _findError = true; }

        private static long Unix(DateTime utc) { return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; }

        // as StartScene: VaM's load coroutine still runs some frames after isLoading goes false
        public void OnLoadEnd(float now) { if (_state == "starting" && _frame < 0) { _frame = Time.frameCount + 60; _time = now + 1.5f; } }

        // another load (a crash-recovery load) starts before ours: wait for its end too
        public void OnLoadStart() { if (_state == "starting") _frame = -1; }

        /// <param name="otherLoadPending">a crash-recovery load is about to start (it goes first)</param>
        public void Update(bool loading, float now, bool otherLoadPending)
        {
            if (_ended) return;
            if (_quitAt >= 0f) { if (now >= _quitAt) { _ended = true; StabilityPlugin.Log.LogInfo("get missing: quitting VaM as the hub asked"); Application.Quit(); } return; }
            try { Step(loading || (SuperController.singleton != null && SuperController.singleton.isLoading), now, otherLoadPending); }
            catch (Exception e) { Fail(e.Message, now); }
            if (now >= _nextWrite) Write(false);
        }

        private void Step(bool loading, float now, bool otherLoadPending)
        {
            var hb = HubBrowse.singleton;
            if (_state == "starting")
            {
                if (loading || otherLoadPending) return;
                if (_frame < 0) { if (now < _startDeadline) return; StabilityPlugin.Log.LogWarning("get missing: no end of VaM's start scene seen in " + StartTimeoutSeconds + " s: starting anyway"); _frame = 0; }
                if (Time.frameCount < _frame || now < _time) return;
                if (hb == null) { Fail("VaM's Hub browser is not there", now); return; }
                if (!hb.HubEnabled) { Finish("hub_off", now); return; }
                var names = hb.packageManager != null ? hb.packageManager.MissingPackageNames : null;
                if (names == null) { Fail("VaM's package manager is not there", now); return; }
                _total = names.Count;
                if (_total == 0) { Finish("done", now); return; }
                _found = false; _findError = false;
                _state = "finding"; _phaseAt = now;
                StabilityPlugin.Log.LogInfo("get missing: VaM asks the Hub about " + _total + " missing package(s)");
                hb.Show(); // its UI must be up: OpenMissingPackagesPanel returns silently while its panel is missing (Finish hides it again)
                hb.OpenMissingPackagesPanel();
            }
            else if (_state == "finding")
            {
                if (_findError) { Finish("hub_error", now, "VaM's request to the Hub failed (see VaM's log)"); return; }
                if (!_found) { if (now - _phaseAt > FindTimeoutSeconds) Finish("hub_error", now, "no answer from the Hub in " + FindTimeoutSeconds + " s"); return; }
                var list = _missingF.GetValue(hb) as List<HubResourcePackageUI>;
                var sent = _namesF.GetValue(hb) as List<string>;
                if (list == null || list.Count == 0) { Finish("hub_error", now, "the Hub answered with an error (see VaM's log)"); return; }
                _total = sent != null ? sent.Count : list.Count;
                _queued = new List<HubResourcePackage>();
                foreach (var ui in list)
                {
                    var p = ui != null ? ui.connectedItem : null;
                    if (p == null) continue;
                    if (p.CanBeDownloaded) _queued.Add(p); else if (p.NeedsDownload) _notOnHub.Add(p.Name);
                }
                _onHub = _queued.Count;
                StabilityPlugin.Log.LogInfo("get missing: " + _onHub + " of " + _total + " on the Hub, " + _notOnHub.Count + " not (" + string.Join(", ", _notOnHub.ToArray()) + ")");
                if (_onHub == 0) { Finish("done", now); return; }
                _state = "downloading"; _phaseAt = now; _quietSince = -1f; _movedAt = now; _lastSig = "";
                hb.DownloadAllMissingPackages();
            }
            else if (_state == "downloading")
            {
                Count();
                // VaM's download request has no timeout; a stalled connection would keep "downloading" (and a hidden VaM) for ever
                string sig = _downloaded + "/" + _failed + "/" + _current + "/" + Progress() + "/" + hb.DownloadCount;
                if (sig != _lastSig) { _lastSig = sig; _movedAt = now; }
                else if (now - _movedAt > StallSeconds) { Fail("download stalled: nothing moved for " + StallSeconds + " s" + (_current.Length > 0 ? " (" + _current + ")" : ""), now); return; }
                bool idle = !hb.IsDownloading && hb.DownloadCount == 0;
                if (!idle) { _quietSince = -1f; return; }
                if (_quietSince < 0f) _quietSince = now;
                if (now - _quietSince >= QuietSeconds && now - _phaseAt >= QuietSeconds) Finish("done", now);
            }
        }

        private void Count()
        {
            int ok = 0, bad = 0; string cur = "";
            _failedNames.Clear();
            foreach (var p in _queued)
            {
                if (p.HadDownloadError) { bad++; _failedNames.Add(p.Name); }
                else if (!p.NeedsDownload || Downloaded(p)) ok++;
                else if (p.IsDownloading) cur = p.Name;
            }
            _downloaded = ok; _failed = bad; _current = cur;
        }

        private string Progress()
        {
            if (_progressF == null || _queued == null) return "";
            foreach (var p in _queued) if (p.IsDownloading && _progressF.GetValue(p) is JSONStorableFloat v) return v.val.ToString("F3", CultureInfo.InvariantCulture);
            return "";
        }

        private void Finish(string state, float now, string error = null)
        {
            if (_queued != null)
            {
                Count();
                // VaM can end a package without an error flag and without installing it (an HTTP error saved as a file, a failed
                // save): at the end every queued package that is still needed counts as failed, so the counts add up to on_hub
                if (state == "done")
                    foreach (var p in _queued)
                        if (!p.HadDownloadError && p.NeedsDownload) { _failed++; _downloaded = Math.Max(0, _downloaded - (Downloaded(p) ? 1 : 0)); _failedNames.Add(p.Name); }
            }
            _current = ""; _feed = false;
            _state = state; if (error != null) _error = error;
            try { var hb = HubBrowse.singleton; if (hb != null) { hb.CloseMissingPackagesPanel(); hb.Hide(); } } catch { }
            Application.runInBackground = _oldBackground;
            StabilityPlugin.Log.LogInfo("get missing: " + state + " (" + _downloaded + " downloaded, " + _failed + " failed, " + _notOnHub.Count + " not on the Hub, of " + _total + ")" + (error != null ? ": " + error : ""));
            Write(true);
            if (_quit) _quitAt = now + 3f; else _ended = true;
        }

        private static bool Downloaded(HubResourcePackage p) { return _isDownloadedF != null && _isDownloadedF.GetValue(p) is JSONStorableBool b && b.val; }

        private void Fail(string message, float now) { Finish("failed", now, message); }

        private void Write(bool force)
        {
            _nextWrite = Time.realtimeSinceStartup + 1f;
            var sb = new StringBuilder("{\"format\":1");
            sb.Append(",\"state\":").Append(Str(_state));
            sb.Append(",\"total\":").Append(_total).Append(",\"on_hub\":").Append(_onHub).Append(",\"downloaded\":").Append(_downloaded).Append(",\"failed\":").Append(_failed);
            sb.Append(",\"not_on_hub\":").Append(Arr(_notOnHub)).Append(",\"failed_names\":").Append(Arr(_failedNames));
            sb.Append(",\"current\":").Append(Str(_current));
            if (_error != null) sb.Append(",\"error\":").Append(Str(_error));
            sb.Append(",\"written\":").Append(Unix(DateTime.UtcNow).ToString(CultureInfo.InvariantCulture)).Append('}');
            try
            {
                string tmp = _statusFile + ".tmp";
                Autosave.WriteFlushed(tmp, new UTF8Encoding(false).GetBytes(sb.ToString()));
                if (File.Exists(_statusFile)) File.Delete(_statusFile);
                File.Move(tmp, _statusFile);
            }
            catch (Exception e) { if (force) StabilityPlugin.Log.LogWarning("get missing: status file not written: " + e.Message); }
        }

        private static string Arr(List<string> l)
        {
            var sb = new StringBuilder("[");
            for (int i = 0; i < l.Count; i++) { if (i > 0) sb.Append(','); sb.Append(Str(l[i])); }
            return sb.Append(']').ToString();
        }

        private static string Str(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in s ?? "")
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }

        /// <summary>At quit / module stop: VaM's background setting back if the request had not ended.</summary>
        public void Close()
        {
            if (!_ended && _quitAt < 0f)
            {
                // a stop from outside (module stop, an error in our caller) leaves the hub a final state, not a stale one
                Application.runInBackground = _oldBackground;
                _state = "failed"; if (_error == null) _error = "stopped (module stop or VaM closing) before the end"; _current = "";
                Write(true);
            }
            _ended = true; _feed = false;
        }
    }
}
