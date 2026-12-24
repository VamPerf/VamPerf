using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using MVR.FileManagement;

namespace VamPerf.PackageIndex
{
    /// <summary>
    /// ~99k FileManager.FileExists calls per Scene A load, almost all misses that hit the disk: DAZMorph.Init looks
    /// for favorites/*.fav per morph, DAZDynamicItem.isHidden for a .hide file per clothing/hair item.
    /// Only .fav / .hide / .prefs paths are remembered: VaM writes those through FileManager; it writes other files
    /// (its video and texture caches) directly, which no invalidation point sees.
    /// Answers are remembered only while a scene is loading (SuperController.isLoading) and dropped when it ends,
    /// on every FileManager write/delete/move/copy/create, and on package-index changes.
    /// shortcut: a plugin write that waits for a user confirm dialog during a load isn't seen until the load ends;
    /// if that ever matters, hook ConfirmPluginActionWithUser's callbacks too.
    /// Security: a cached "exists" is never served to restrictPath calls, so VaM's secure-path check still runs.
    /// </summary>
    internal static class FileExistsCache
    {
        private sealed class State { public string Key; public int Generation; }

        private static readonly object Gate = new object();
        private static readonly Dictionary<string, bool> Answers = new Dictionary<string, bool>();
        private static int _generation;
        private static int _hits, _misses, _mismatches;
        private static bool _verify;
        private static ManualLogSource _log;
        [ThreadStatic] private static bool _bypass;

        private static readonly string[] Mutators =
        {
            "Refresh", "RegisterPackage", "UnregisterPackage", "ClearAll",
            "WriteAllText", "WriteAllBytes", "DeleteFile", "MoveFile", "CopyFile", "DoFileCopy", "DoFileMove",
            "OpenStreamWriter", "OpenStreamForCreate", "CreateDirectory", "DeleteDirectory", "MoveDirectory", "SetFileAttributes",
            "WriteAllTextFromPlugin", "WriteAllBytesFromPlugin", "DeleteFileFromPlugin", "MoveFileFromPlugin", "CopyFileFromPlugin",
            "CreateDirectoryFromPlugin", "DeleteDirectoryFromPlugin", "MoveDirectoryFromPlugin",
        };

        public static void Apply(Harmony harmony, ManualLogSource log, bool verify)
        {
            _log = log;
            _verify = verify;
            var fm = typeof(FileManager);
            var exists = Compat.Find(log, fm, "FileExists", typeof(bool), typeof(string), typeof(bool), typeof(bool));
            var isLoading = AccessTools.PropertyGetter(typeof(SuperController), "isLoading");
            if (exists == null || isLoading == null) { log.LogWarning("FileExistsCache disabled: FileExists or SuperController.isLoading not as expected."); return; }

            var inv = new HarmonyMethod(typeof(FileExistsCache).GetMethod(nameof(Invalidate), BindingFlags.Static | BindingFlags.NonPublic));
            int n = 0;
            foreach (var name in Mutators)
                foreach (var m in AccessTools.GetDeclaredMethods(fm))
                    if (m.Name == name) { harmony.Patch(m, inv, inv); n++; } // before and after: also covers writes that throw midway
            harmony.Patch(exists,
                new HarmonyMethod(typeof(FileExistsCache).GetMethod(nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic)),
                new HarmonyMethod(typeof(FileExistsCache).GetMethod(nameof(Postfix), BindingFlags.Static | BindingFlags.NonPublic)));
            log.LogInfo("FileExistsCache on (" + n + " invalidation points)");
        }

        private static void Invalidate()
        {
            lock (Gate)
            {
                if (Answers.Count == 0) return;
                Answers.Clear();
                _generation++;
            }
        }

        private static bool Loading()
        {
            var sc = SuperController.singleton;
            return sc != null && sc.isLoading;
        }

        private static bool Prefix(string path, bool onlySystemFiles, bool restrictPath, ref bool __result, out State __state)
        {
            __state = null;
            if (_bypass || string.IsNullOrEmpty(path)) return true;
            if (!Loading())
            {
                lock (Gate)
                    if (Answers.Count > 0)
                    {
                        _log.LogInfo(string.Format("FileExistsCache: load done, {0} hits / {1} misses{2}", _hits, _misses,
                            _verify ? ", " + _mismatches + " verify mismatches" : ""));
                        Answers.Clear(); _generation++; _hits = _misses = _mismatches = 0;
                    }
                return true;
            }
            if (!path.EndsWith(".fav", StringComparison.Ordinal) && !path.EndsWith(".hide", StringComparison.Ordinal) && !path.EndsWith(".prefs", StringComparison.Ordinal)) return true;
            string key = (onlySystemFiles ? "1|" : "0|") + path;
            bool known, answer;
            int gen;
            lock (Gate)
            {
                gen = _generation;
                known = Answers.TryGetValue(key, out answer);
                // a cached "exists" for a restrictPath call still runs VaM's secure-path check
                if (known && answer && restrictPath) known = false;
                if (known) _hits++; else _misses++;
            }
            if (!known)
            {
                __state = new State { Key = key, Generation = gen };
                return true;
            }
            if (_verify)
            {
                bool fresh;
                _bypass = true;
                try { fresh = FileManager.FileExists(path, onlySystemFiles, restrictPath); } finally { _bypass = false; }
                if (fresh != answer)
                {
                    lock (Gate) _mismatches++;
                    _log.LogError("FileExistsCache MISMATCH for " + path + ": cached " + answer + ", fresh " + fresh);
                }
            }
            __result = answer;
            return false;
        }

        private static void Postfix(bool __result, State __state)
        {
            if (__state == null) return;
            lock (Gate)
                if (__state.Generation == _generation) Answers[__state.Key] = __result;
        }
    }
}
