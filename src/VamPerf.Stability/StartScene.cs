using System;
using System.IO;
using UnityEngine;

namespace VamPerf.Stability
{
    /// <summary>
    /// The hub's "Play scene": it writes BepInEx\VamPerf\start_scene.txt right before it starts VaM (rules in StartRequest).
    /// The file is read and DELETED at once, so a scene that crashes VaM is never loaded again at the next start. The scene
    /// loads once VaM is up (StartGate, as the crash-recovery load); a recovery load wins, and a scene the user loads first wins
    /// too. Does nothing when the file is not there.
    /// </summary>
    internal sealed class StartScene
    {
        private string _path;
        private readonly StartGate _gate = new StartGate();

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
            StabilityPlugin.Log.LogInfo("start scene requested: " + path + " (loads when VaM is up)");
        }

        private static long Unix(DateTime utc) { return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; }

        public void Update(SuperController sc, bool loading, float now)
        {
            if (_path == null) return;
            bool go = _gate.Step(loading, StabilityPlugin.OwnStartScene(sc), StabilityPlugin.VamReady(sc), Time.frameCount, now);
            if (_gate.Dropped) { StabilityPlugin.Log.LogInfo("start scene " + _path + " dropped: another scene is loading"); _path = null; }
            if (!go) return;
            string path = _path; _path = null;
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
