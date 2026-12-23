using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using MVR.FileManagement;

namespace VamPerf.PackageIndex
{
    /// <summary>
    /// Package (.var) data that only changes when the package index changes, remembered until it does:
    /// - FileManager.FindVarFilesRegex: walks every file of every package (~120 ms each with 2193 packages),
    ///   called 4x per Person (clothing/hair x female/male) and by the scene browser.
    /// - VarDirectoryEntry.GetFiles(pattern): regex over a package folder, ~4k calls per load from the morph import.
    /// Data only: cached lists are copied out, never handed out. Dropped at every method that changes the index.
    /// </summary>
    internal static class VarFindCache
    {
        private sealed class State { public string Key; public int Start; public int Generation; }

        private static readonly object Gate = new object();
        private static readonly Dictionary<string, List<FileEntry>> Find = new Dictionary<string, List<FileEntry>>();
        private static readonly Dictionary<DirectoryEntry, Dictionary<string, List<FileEntry>>> DirFiles =
            new Dictionary<DirectoryEntry, Dictionary<string, List<FileEntry>>>();
        private static int _generation;
        private static int _findHits, _findMisses, _dirHits, _dirMisses;
        private static bool _verify;
        private static ManualLogSource _log;
        [ThreadStatic] private static bool _bypass;

        public static void Apply(Harmony harmony, ManualLogSource log, bool findCache, bool dirCache, bool verify)
        {
            _log = log;
            _verify = verify;
            var fm = typeof(FileManager);
            // every method that changes allVarFileEntries / package folders (verified in the decompiled FileManager)
            var refresh = Compat.Find(log, fm, "Refresh", typeof(void));
            var register = Compat.Find(log, fm, "RegisterPackage", typeof(VarPackage), typeof(string));
            var unregister = Compat.Find(log, fm, "UnregisterPackage", typeof(void), typeof(VarPackage));
            var clearAll = Compat.Find(log, fm, "ClearAll", typeof(void));
            if (refresh == null || register == null || unregister == null || clearAll == null)
            {
                log.LogWarning("Var data caches disabled: not every invalidation point could be verified.");
                return;
            }
            var inv = Method(nameof(Invalidate));
            harmony.Patch(refresh, inv, inv);
            harmony.Patch(register, inv);
            harmony.Patch(unregister, inv);
            harmony.Patch(clearAll, inv);

            if (findCache)
            {
                var find = Compat.Find(log, fm, "FindVarFilesRegex", typeof(void), typeof(string), typeof(string), typeof(List<FileEntry>));
                if (find != null) { harmony.Patch(find, Method(nameof(FindPrefix)), Method(nameof(FindPostfix))); log.LogInfo("VarFileSearchCache on"); }
            }
            if (dirCache)
            {
                var getFiles = Compat.Find(log, typeof(DirectoryEntry), "GetFiles", typeof(List<FileEntry>), typeof(string));
                if (getFiles != null) { harmony.Patch(getFiles, Method(nameof(GetFilesPrefix)), Method(nameof(GetFilesPostfix))); log.LogInfo("VarFolderFilesCache on"); }
            }
            if (verify) log.LogInfo("Verify: every cache hit is compared with VaM's own result");
        }

        private static HarmonyMethod Method(string name) =>
            new HarmonyMethod(typeof(VarFindCache).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));

        private static void Invalidate()
        {
            lock (Gate)
            {
                if (_findHits + _findMisses + _dirHits + _dirMisses > 0)
                    _log.LogInfo(string.Format("Var data caches since last index change: search {0} hits / {1} misses, folder files {2} hits / {3} misses",
                        _findHits, _findMisses, _dirHits, _dirMisses));
                Find.Clear();
                DirFiles.Clear();
                _generation++;
                _findHits = _findMisses = _dirHits = _dirMisses = 0;
            }
        }

        // ---- FileManager.FindVarFilesRegex(dir, regex, foundFiles) ----

        private static bool FindPrefix(string dir, string regex, List<FileEntry> foundFiles, out State __state)
        {
            __state = null;
            if (_bypass || foundFiles == null || dir == null || regex == null) return true;
            string key = dir + "\n" + regex;
            List<FileEntry> hit;
            int gen;
            lock (Gate)
            {
                gen = _generation;
                if (Find.TryGetValue(key, out hit)) _findHits++; else _findMisses++;
            }
            if (hit == null)
            {
                // foundFiles may already hold regular (non-var) files from FindAllFiles: remember where ours start
                __state = new State { Key = key, Start = foundFiles.Count, Generation = gen };
                return true;
            }
            if (_verify)
            {
                var fresh = new List<FileEntry>();
                _bypass = true;
                try { FileManager.FindVarFilesRegex(dir, regex, fresh); } finally { _bypass = false; }
                Report("search '" + dir + "' '" + regex + "'", hit, fresh);
            }
            foundFiles.AddRange(hit);
            return false;
        }

        private static void FindPostfix(List<FileEntry> foundFiles, State __state)
        {
            if (__state == null) return;
            var result = foundFiles.GetRange(__state.Start, foundFiles.Count - __state.Start);
            lock (Gate)
                if (__state.Generation == _generation) Find[__state.Key] = result; // index changed meanwhile: don't store
        }

        // ---- DirectoryEntry.GetFiles(pattern), package folders only ----

        private static bool GetFilesPrefix(DirectoryEntry __instance, string pattern, ref List<FileEntry> __result, out State __state)
        {
            __state = null;
            // only package folders are fixed until the next index change; disk folders change at any time
            if (_bypass || pattern == null || !(__instance is VarDirectoryEntry)) return true;
            List<FileEntry> hit = null;
            int gen;
            lock (Gate)
            {
                gen = _generation;
                if (DirFiles.TryGetValue(__instance, out var byPattern) && byPattern.TryGetValue(pattern, out hit)) _dirHits++; else _dirMisses++;
            }
            if (hit == null)
            {
                __state = new State { Key = pattern, Generation = gen };
                return true;
            }
            if (_verify)
            {
                _bypass = true;
                try { Report("folder '" + __instance.Path + "' '" + pattern + "'", hit, __instance.GetFiles(pattern)); } finally { _bypass = false; }
            }
            __result = new List<FileEntry>(hit); // VaM returns a new list per call; callers may change it
            return false;
        }

        private static void GetFilesPostfix(DirectoryEntry __instance, List<FileEntry> __result, State __state)
        {
            if (__state == null || __result == null) return;
            lock (Gate)
            {
                if (__state.Generation != _generation) return;
                if (!DirFiles.TryGetValue(__instance, out var byPattern)) DirFiles[__instance] = byPattern = new Dictionary<string, List<FileEntry>>();
                byPattern[__state.Key] = new List<FileEntry>(__result);
            }
        }

        private static void Report(string what, List<FileEntry> cached, List<FileEntry> fresh)
        {
            bool same = fresh.Count == cached.Count;
            for (int i = 0; same && i < fresh.Count; i++) same = ReferenceEquals(fresh[i], cached[i]);
            if (!same) _log.LogError(string.Format("Var data cache MISMATCH for {0}: cached {1}, fresh {2}", what, cached.Count, fresh.Count));
        }
    }
}
