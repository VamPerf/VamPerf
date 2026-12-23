using System;
using System.IO;
using UnityEngine;

namespace VamPerf.Stability
{
    /// <summary>
    /// The hub's "Play scene": it writes BepInEx\VamPerf\start_scene.txt right before it starts VaM (rules in StartRequest).
    /// The file is read and DELETED at once, so a scene that crashes VaM is never loaded again at the next start. The scene
    /// loads once VaM's own start scene has fully ended (as the crash-recovery load); a recovery load wins, and a scene the
    /// user loads first wins too. Does nothing when the file is not there.
    /// </summary>
    internal sealed class StartScene
    {
        private string _path;
        private int _frame = -1;
        private float _time;

        public StartScene(bool recoveryPending)
        {
            string file = Path.Combine(StabilityPlugin.OutDir, "start_scene.txt");
            if (!File.Exists(file)) return;
            string text; long fileUnix;
            try
            {
                text = File.ReadAllText(file);
                fileUnix = Unix(File.GetLastWriteTimeUtc(file));
                File.Delete(file);
            }
            catch (Exception e) { StabilityPlugin.Log.LogWarning("start scene: " + file + " not taken (" + e.Message + "): no scene loaded"); return; }
            string path, why;
            if (!StartRequest.Parse(text, fileUnix, Unix(DateTime.UtcNow), out path, out why)) { StabilityPlugin.Log.LogWarning("start scene request ignored: " + why); return; }
            if (recoveryPending) { StabilityPlugin.Log.LogInfo("start scene " + path + " not loaded: the crash recovery or the hub's package download runs instead"); return; }
            _path = path;
            // shortcut: waits for VaM's own start-scene load; a VaM without any start scene never loads the request (VaM ships one)
            StabilityPlugin.Log.LogInfo("start scene requested: " + path + " (loads after VaM's start scene)");
        }

        private static long Unix(DateTime utc) { return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; }

        // another load before ours has started: the user chose a scene, the request is dropped
        public void OnLoadStart()
        {
            if (_frame < 0) return;
            StabilityPlugin.Log.LogInfo("start scene " + _path + " dropped: another scene is loading");
            _frame = -1; _path = null;
        }

        // VaM's load coroutine still runs some frames after isLoading goes false: start only after that (as the recovery load)
        public void OnLoadEnd(float now)
        {
            if (_path != null && _frame < 0) { _frame = Time.frameCount + 60; _time = now + 1.5f; }
        }

        public void Update(SuperController sc, bool loading, float now)
        {
            if (_frame < 0 || loading || Time.frameCount < _frame || now < _time) return;
            string path = _path; _frame = -1; _path = null;
            if (!MVR.FileManagement.FileManager.FileExists(path))
            {
                StabilityPlugin.Log.LogWarning("start scene " + path + " not found (package missing or disabled?): not loaded");
                StabilityPlugin.Banner("VamPerf: the scene to start with was not found: " + path, 12f);
                return;
            }
            StabilityPlugin.Log.LogInfo("start scene: loading " + path);
            sc.Load(path);
        }
    }
}
