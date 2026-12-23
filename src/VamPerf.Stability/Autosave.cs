using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx.Configuration;
using MVR.FileManagement;
using SimpleJSON;
using UnityEngine;

namespace VamPerf.Stability
{
    /// <summary>
    /// Crash-recovery autosave. Every IntervalMinutes the scene is written, exactly as VaM's own "Save Scene" builds it
    /// (SuperController.GetSaveJSON), into Saves\scene\VamPerf_autosave\autosave_N.json (N rotating; no screenshot), with
    /// the file forced to the disk. Nothing of VaM's state changes: the current scene name, the browsers' folders and the
    /// view stay as they are (GetSaveJSON moves the view to the scene's load position when that option is on: put back in
    /// the same frame), and VaM's save folder, which decides how file names are written, is set to the autosave folder
    /// only for the call (so every file name in the autosave is a full one and the autosave loads from where it is).
    /// A marker file (BepInEx\VamPerf\session_running.txt) exists while VaM runs; when it is still there at the next
    /// start, the last session did not end normally: a text names the newest autosave of that session (and with
    /// LoadAfterCrash it is loaded once VaM's start scene is up).
    /// </summary>
    internal sealed class Autosave
    {
        private const string FolderRel = "Saves\\scene\\VamPerf_autosave";
        private readonly float _interval;
        private readonly int _slots;
        private readonly bool _skipSame, _loadAfterCrash, _sync, _leaveMarker;
        private readonly float _testAfter;
        private readonly string _folder, _marker;
        private float _next = -1f;
        private int _lastHash;
        private bool _hashValid, _testDone;
        private string _recover, _notice;
        private bool _recoverPending;
        private int _recoverFrame = -1;
        private float _recoverTime;

        public Autosave(ConfigFile cfg)
        {
            _interval = 60f * cfg.Bind("Autosave", "IntervalMinutes", 5f, new ConfigDescription("Minutes between autosaves. Writing the scene stops VaM for a moment (see the log line for how long).", new AcceptableValueRange<float>(0.5f, 120f))).Value;
            _slots = cfg.Bind("Autosave", "Slots", 5, new ConfigDescription("How many autosave files are kept (the oldest is overwritten).", new AcceptableValueRange<int>(1, 50))).Value;
            _skipSame = cfg.Bind("Autosave", "SkipWhenUnchanged", true, "Do not write a new file when the scene is exactly what the last autosave holds.").Value;
            _loadAfterCrash = cfg.Bind("Autosave", "LoadAfterCrash", false, "After a session that did not end normally, load that session's newest autosave once VaM has started.").Value;
            _sync = cfg.Bind("Autosave", "WriteOnMainThread", false, "Off (default): only building the scene data pauses VaM; turning it into text and writing the file run on a worker thread. On: everything on the main thread (longer pause).").Value;
            _leaveMarker = cfg.Bind("Test", "LeaveSessionMarker", false, "Test only: keep the session marker at exit, so the next start sees a session that did not end normally.").Value;
            _testAfter = cfg.Bind("Test", "AutosaveAfterSeconds", -1f, "Test only: one autosave this many seconds after each load (-1 = off).").Value;
            _folder = Path.Combine(Paths(), FolderRel);
            _marker = Path.Combine(StabilityPlugin.OutDir, "session_running.txt");
            MarkerPath = _marker; LeaveMarker = _leaveMarker;
            CheckLastSession();
            try { WriteFlushed(_marker, Encoding.UTF8.GetBytes(DateTime.Now.ToString("o", CultureInfo.InvariantCulture) + "\n")); }
            catch (Exception e) { StabilityPlugin.Log.LogWarning("autosave: session marker not written: " + e.Message); }
        }

        private static string Paths() { return Path.GetFullPath("."); } // VaM's folder (its working directory, as VaM's own code assumes)

        // Does the file look like a whole scene file? (a power cut leaves zero-filled files; a write that failed leaves a cut-off one)
        private static bool Complete(string file, out long length)
        {
            length = 0;
            try
            {
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    length = fs.Length;
                    var head = new byte[(int)Math.Min(4096, length)];
                    int n = fs.Read(head, 0, head.Length);
                    if (n < head.Length) Array.Resize(ref head, n);
                    var tail = new byte[(int)Math.Min(4096, length)];
                    fs.Seek(-tail.Length, SeekOrigin.End);
                    n = fs.Read(tail, 0, tail.Length);
                    if (n < tail.Length) Array.Resize(ref tail, n);
                    return AutosaveRecovery.LooksComplete(head, tail, length);
                }
            }
            catch { return false; }
        }

        private void CheckLastSession()
        {
            var files = new List<SlotFile>();
            if (Directory.Exists(_folder))
                for (int i = 1; i <= _slots; i++)
                    foreach (bool tmp in new[] { false, true })
                    {
                        string f = Path.Combine(_folder, AutosaveSlots.Name(i)) + (tmp ? ".tmp" : "");
                        if (!File.Exists(f)) continue;
                        long len;
                        bool ok = Complete(f, out len);
                        files.Add(new SlotFile { Slot = i, IsTmp = tmp, TimeTicks = File.GetLastWriteTime(f).Ticks, Complete = ok });
                    }
            bool marker = File.Exists(_marker);
            DateTime started = DateTime.MinValue;
            if (marker) { try { DateTime.TryParse(File.ReadAllText(_marker).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out started); } catch { } }
            RecoveryPlan plan = AutosaveRecovery.Plan(files, marker, started == DateTime.MinValue ? 0 : started.Ticks, DateTime.Now.Ticks, TimeSpan.FromDays(2).Ticks);
            foreach (int s in plan.DeleteTmp) { try { File.Delete(Path.Combine(_folder, AutosaveSlots.Name(s)) + ".tmp"); } catch { } }
            foreach (int s in plan.RenameTmp)
            {
                string f = Path.Combine(_folder, AutosaveSlots.Name(s));
                try { File.Move(f + ".tmp", f); StabilityPlugin.Log.LogInfo("autosave: " + AutosaveSlots.Name(s) + " completed from its .tmp (the last write was cut after the old file had been removed)"); } catch { }
            }
            if (!marker) return;
            string when = started == DateTime.MinValue ? "" : " (started " + started.ToString("yyyy-MM-dd HH:mm") + ")";
            if (plan.RecoverSlot == 0)
            {
                StabilityPlugin.Log.LogWarning("autosave: VaM did not close normally last time" + when + "; nothing to recover: " + plan.Why + ".");
                return;
            }
            string newest = Path.Combine(_folder, AutosaveSlots.Name(plan.RecoverSlot));
            var newestTime = new DateTime(plan.RecoverTicks);
            // out of the rotation: this session's own autosaves must never overwrite the file that is worth recovering
            string kept = "recovered_" + newestTime.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".json";
            try { if (!File.Exists(Path.Combine(_folder, kept))) WriteFlushed(Path.Combine(_folder, kept), File.ReadAllBytes(newest)); }
            catch (Exception e) { StabilityPlugin.Log.LogWarning("autosave: could not copy " + Path.GetFileName(newest) + " to " + kept + ": " + e.Message); kept = Path.GetFileName(newest); }
            _recover = FolderRel + "\\" + kept;
            _notice = "VaM did not close normally last time" + when + ". The newest autosave of that session (" + newestTime.ToString("HH:mm") + ") is kept as " + _recover
                + (_loadAfterCrash ? " - loading it." : " - open it with Load Scene.");
            StabilityPlugin.Log.LogWarning("autosave: " + _notice);
            AppDomain.CurrentDomain.SetData("VamPerf.Recovery.Autosave", _recover);
            _recoverPending = _loadAfterCrash;
        }

        /// <summary>The session marker goes at every normal end of VaM, whatever happened to this part meanwhile.</summary>
        public static void RemoveMarker()
        {
            if (LeaveMarker || MarkerPath == null) return; // LeaveMarker = test: as if VaM had been cut off
            try { if (File.Exists(MarkerPath)) File.Delete(MarkerPath); } catch { }
        }
        internal static string MarkerPath;
        internal static bool LeaveMarker;
        public bool RecoveryLoadPending { get { return _recoverPending || _recoverFrame >= 0; } }

        // another load before our recovery load has started: the user chose a scene, the recovery load is dropped
        public void OnLoadStart() { _next = -1f; if (_recoverFrame >= 0) { _recoverFrame = -1; StabilityPlugin.Log.LogInfo("autosave: another scene is loading: the recovery load is dropped (the file stays: " + _recover + ")"); } }

        public void OnLoadEnd(SuperController sc, float now)
        {
            _next = now + _interval;
            _hashValid = false; _testDone = false;
            if (_notice != null) { StabilityPlugin.Banner(_notice, 20f); _notice = null; } // now that VaM is up and shows something
            // VaM's load coroutine still runs for some frames after isLoading goes false (loading panel off, "scene loaded"
            // handlers): the recovery load starts only after that, or its panel would be switched off by the first load's end
            if (_recoverPending) { _recoverPending = false; _recoverFrame = Time.frameCount + 60; _recoverTime = now + 1.5f; }
            _loadedAt = now;
        }
        private float _loadedAt;

        public void Update(SuperController sc, bool loading, float now)
        {
            // what the writer thread has to say (the log is written on the main thread)
            string msg = _result;
            if (msg != null) { _result = null; if (msg.StartsWith("!")) StabilityPlugin.Log.LogWarning(msg.Substring(1)); else StabilityPlugin.Log.LogInfo(msg); }
            if (_recoverFrame >= 0 && !loading && Time.frameCount >= _recoverFrame && now >= _recoverTime)
            {
                _recoverFrame = -1;
                string path = _recover.Replace('\\', '/');
                StabilityPlugin.Log.LogInfo("autosave: loading " + path + " (LoadAfterCrash)");
                sc.Load(path);
                return;
            }
            if (loading || _next < 0f) return;
            bool test = _testAfter >= 0f && !_testDone && now - _loadedAt >= _testAfter;
            if (!test && now < _next) return;
            if (_writing) return; // the last one is still on its way to the disk: try again next frame
            // not while VaM rebuilds something (a character, a subscene or a preset loading goes through its simulation reset): the
            // scene data would be half built. Waits for it, two minutes at most.
            if (_dueSince < 0f) _dueSince = now;
            if (sc.IsSimulationResetting() && now - _dueSince < 120f) return;
            _dueSince = -1f;
            if (test) _testDone = true;
            _next = now + _interval;
            try { Save(sc); }
            catch (Exception e) { StabilityPlugin.Log.LogWarning("autosave failed: " + e.Message); }
        }

        private float _dueSince = -1f;
        private volatile bool _writing;
        private volatile string _result;

        // Main thread: only what needs VaM (building the scene data). Text, comparison and the write run on a worker thread.
        private void Save(SuperController sc)
        {
            var sw = Stopwatch.StartNew();
            Directory.CreateDirectory(_folder);
            // what GetSaveJSON may move (SuperController.MoveToSceneLoadPosition when "use scene load position" is on)
            Transform rig = sc.navigationRig;
            Vector3 rigPos = rig != null ? rig.position : Vector3.zero;
            Quaternion rigRot = rig != null ? rig.rotation : Quaternion.identity;
            float height = sc.playerHeightAdjust;
            Camera mon = sc.MonitorCenterCamera;
            Vector3 monRot = mon != null ? mon.transform.localEulerAngles : Vector3.zero;
            string saveDir = FileManager.CurrentSaveDir;
            JSONClass json;
            try
            {
                FileManager.SetSaveDir(FolderRel, true);
                json = sc.GetSaveJSON(null, true, true);
            }
            finally
            {
                if (saveDir == null) FileManager.SetNullSaveDir(); else FileManager.SetSaveDir(saveDir, false);
                if (rig != null && (rig.position != rigPos || rig.rotation != rigRot)) { rig.position = rigPos; rig.rotation = rigRot; }
                if (sc.playerHeightAdjust != height) sc.playerHeightAdjust = height;
                if (mon != null && mon.transform.localEulerAngles != monRot) mon.transform.localEulerAngles = monRot;
            }
            double buildMs = sw.Elapsed.TotalMilliseconds;
            int atoms = json["atoms"].AsArray != null ? json["atoms"].AsArray.Count : 0;
            string scene = sc.LoadedSceneName;
            string stamp = StabilityPlugin.Stamp();
            _writing = true;
            if (_sync) Write(json, atoms, scene, stamp, buildMs);
            else System.Threading.ThreadPool.QueueUserWorkItem(_ => Write(json, atoms, scene, stamp, buildMs));
        }

        // Worker thread (or the main thread with WriteOnMainThread): no Unity or VaM calls here.
        private void Write(JSONClass json, int atoms, string scene, string stamp, double buildMs)
        {
            string tmpFile = null;
            try
            {
                var sw = Stopwatch.StartNew();
                var sb = new StringBuilder(100000);
                json.ToString(string.Empty, sb);
                string text = sb.ToString();
                int hash = Fnv(text);
                if (_skipSame && _hashValid && hash == _lastHash)
                {
                    _result = "autosave " + stamp + ": scene unchanged, nothing written (" + buildMs.ToString("F0", CultureInfo.InvariantCulture) + " ms building the scene data)";
                    return;
                }
                var stamps = new long[_slots];
                for (int i = 0; i < _slots; i++)
                {
                    string f = Path.Combine(_folder, AutosaveSlots.Name(i + 1));
                    stamps[i] = File.Exists(f) ? File.GetLastWriteTimeUtc(f).Ticks : 0;
                }
                int slot = AutosaveSlots.Next(stamps);
                string target = Path.Combine(_folder, AutosaveSlots.Name(slot));
                string tmp = target + ".tmp";
                tmpFile = tmp;
                byte[] bytes = new UTF8Encoding(false).GetBytes(text);
                WriteFlushed(tmp, bytes);
                if (File.Exists(target)) File.Delete(target);
                File.Move(tmp, target);
                _lastHash = hash; _hashValid = true;
                _result = string.Format(CultureInfo.InvariantCulture, "autosave {0}: {1}\\{2} written ({3} atoms, {4:F0} KB, scene '{5}'): VaM paused {6:F0} ms (building the scene data{7}), text + write {8:F0} ms {9}",
                    stamp, FolderRel, AutosaveSlots.Name(slot), atoms, bytes.Length / 1024.0, scene, _sync ? buildMs + sw.Elapsed.TotalMilliseconds : buildMs, _sync ? " + text + write" : "",
                    sw.Elapsed.TotalMilliseconds, _sync ? "on the main thread" : "on a worker thread");
            }
            catch (Exception e)
            {
                _result = "!autosave failed: " + e.Message;
                try { if (tmpFile != null && File.Exists(tmpFile)) File.Delete(tmpFile); } catch { } // a cut-off file must not be taken for a finished one at the next start
            }
            finally { _writing = false; }
        }

        private static int Fnv(string s)
        {
            unchecked
            {
                uint h = 2166136261;
                for (int i = 0; i < s.Length; i++) { h ^= s[i]; h *= 16777619; }
                return (int)h;
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FlushFileBuffers(IntPtr handle);

        // Written and forced to the disk: a power cut can zero-fill files written shortly before.
        internal static void WriteFlushed(string path, byte[] bytes)
        {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush();
#pragma warning disable 618
                FlushFileBuffers(fs.Handle);
#pragma warning restore 618
            }
        }

        public void OnQuit()
        {
            // an autosave on its way to the disk gets a moment to finish (it is flushed; without this a .tmp would be left)
            for (int i = 0; i < 200 && _writing; i++) System.Threading.Thread.Sleep(10);
            RemoveMarker();
        }
    }
}
