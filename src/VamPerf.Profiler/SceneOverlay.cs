using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SimpleJSON;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Test scenes built on top of a scene the user owns: a VamPerf "overlay" is a VaM scene file that
    /// holds only OUR atoms (VaM's built-in atom types, no assets, no data of the base scene). After the base scene has
    /// loaded, every atom of the overlay is added with VaM's own calls (SuperController.AddAtomByType, then
    /// Atom.RestoreTransform / RestoreParentAtom / Restore / LateRestore / PostRestore, the same per-atom steps a scene
    /// load makes). Unlike VaM's "merge load" this touches nothing else: the desktop camera, player height, world scale
    /// and the running animation stay as the base scene set them, and no load is reported, so every "seconds after load"
    /// timer of the profiler still counts from the base scene; only the FramePhases / CharacterRunStats windows start later
    /// when the overlay is not ready by then.
    /// The overlay file is still a normal VaM scene: it can be opened or merge-loaded by hand.
    /// Log: each added atom; for lights the type, range, shadows and position VaM ended up with (read back).
    /// </summary>
    internal static class SceneOverlay
    {
        public static string Path = "";   // overlay scene file (absolute, or relative to VaM's folder); "" = off
        public static float Delay = 1f;   // seconds after the base scene finished loading

        private static readonly BepInEx.Logging.ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("VamPerf SceneOverlay");

        public static void OnSceneLoaded()
        {
            if (string.IsNullOrEmpty(Path) || ProfilerPlugin.Instance == null) return;
            ProfilerPlugin.Instance.StartCoroutine(ApplyThenMeasure());
        }

        // the measuring windows wait for the overlay: adding two Persons takes 6-17 s with frames of up to 6.7 s, and their last loading frames come up to 2.5 s later
        private static IEnumerator ApplyThenMeasure()
        {
            yield return ProfilerPlugin.Instance.StartCoroutine(Apply());
            float from = Time.realtimeSinceStartup + 5f;
            FramePhases.OverlayReady(from);
            CharacterRunStats.OverlayReady(from);
        }

        private static IEnumerator Apply()
        {
            float until = Time.realtimeSinceStartup + Delay;
            while (Time.realtimeSinceStartup < until) yield return null;
            var sc = SuperController.singleton;
            JSONArray atoms = null;
            string file = System.IO.Path.IsPathRooted(Path) ? Path : System.IO.Path.Combine(Directory.GetCurrentDirectory(), Path);
            try { atoms = JSON.Parse(File.ReadAllText(file))["atoms"].AsArray; }
            catch (Exception e) { Log.LogError("overlay " + file + " not readable: " + e.Message); }
            if (sc == null || atoms == null || atoms.Count == 0) { Log.LogError("overlay: nothing to add from " + file); yield break; }

            float t0 = Time.realtimeSinceStartup;
            var added = new List<KeyValuePair<Atom, JSONClass>>();
            foreach (JSONNode n in atoms)
            {
                var ja = n as JSONClass;
                if (ja == null) continue;
                string uid = ja["id"], type = ja["type"];
                if (sc.GetAtomByUid(uid) != null) { Log.LogWarning("overlay: atom " + uid + " exists already, left alone"); continue; }
                yield return sc.StartCoroutine(sc.AddAtomByType(type, uid));
                var a = sc.GetAtomByUid(uid);
                if (a == null) { Log.LogError("overlay: could not add " + uid + " (" + type + ")"); continue; }
                added.Add(new KeyValuePair<Atom, JSONClass>(a, ja));
            }
            yield return null;
            // the per-atom steps of a scene load, in its order
            try
            {
                foreach (var kv in added) kv.Key.RestoreTransform(kv.Value);
                foreach (var kv in added) kv.Key.RestoreParentAtom(kv.Value);
                foreach (var kv in added) kv.Key.Restore(kv.Value);
                foreach (var kv in added) kv.Key.LateRestore(kv.Value);
                foreach (var kv in added) kv.Key.PostRestore();
            }
            catch (Exception e) { Log.LogError("overlay: restore failed: " + e); }
            yield return null;

            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            foreach (var kv in added)
            {
                var l = kv.Key.GetComponentInChildren<Light>(true);
                if (l != null)
                    sb.AppendFormat(inv, " [{0}: {1} range {2:F1} intensity {3:F2} shadows {4} {5} at ({6:F2}, {7:F2}, {8:F2}){9}]", kv.Key.uid, l.type, l.range, l.intensity,
                        l.shadows != LightShadows.None, l.renderMode, l.transform.position.x, l.transform.position.y, l.transform.position.z, l.isActiveAndEnabled ? "" : " OFF");
                else sb.Append(" [" + kv.Key.uid + ": " + kv.Key.type + "]");
            }
            Log.LogInfo(string.Format(inv, "overlay {0}: {1} of {2} atoms added in {3:F1} s, {4:F1} s after the scene load:{5}",
                System.IO.Path.GetFileName(file), added.Count, atoms.Count, Time.realtimeSinceStartup - t0, Time.realtimeSinceStartup - until + Delay, sb));
        }
    }
}
