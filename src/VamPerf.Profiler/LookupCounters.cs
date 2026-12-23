using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using BepInEx.Logging;
using HarmonyLib;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Call count + inclusive time of file/package lookups during one scene load (LoadCo start -> onSceneLoaded).
    /// Diagnostic only: adds per-call overhead, so it's off by default and not for baseline numbers.
    /// Names verified with ilspycmd against VaM 1.22. Thread-safe: some run on VaM worker threads.
    /// </summary>
    internal static class LookupCounters
    {
        private static readonly string[][] Targets =
        {
            // package-wide linear scans
            new[] { "MVR.FileManagement.FileManager", "FindVarFilesRegex" },
            new[] { "MVR.FileManagement.FileManager", "FindVarDirectories" },
            new[] { "MVR.FileManagement.FileManager", "FindRegularFilesRegex" },
            new[] { "MVR.FileManagement.FileManager", "GetShortCutsForDirectory" },
            // single lookups (dictionary + regex)
            new[] { "MVR.FileManagement.FileManager", "FileExists" },
            new[] { "MVR.FileManagement.FileManager", "GetFileEntry" },
            new[] { "MVR.FileManagement.FileManager", "GetVarFileEntry" },
            new[] { "MVR.FileManagement.FileManager", "GetPackage" },
            new[] { "MVR.FileManagement.FileManager", "GetPackageGroup" },
            new[] { "MVR.FileManagement.FileManager", "NormalizeLoadPath" },
            new[] { "MVR.FileManagement.FileManager", "CleanFilePath" },
            new[] { "MVR.FileManagement.FileManager", "ReadAllText" },
            new[] { "MVR.FileManagement.FileManager", "ReadAllBytes" },
            new[] { "MVR.FileManagement.VarPackage", "GetJSONCache" },
            // per-Person callers of the scans
            new[] { "DAZCharacterSelector", "SyncCustomItems" },
            new[] { "DAZCharacterSelector", "RefreshPackageMorphs" },
            new[] { "DAZMorphBank", "RefreshPackageMorphs" },
            new[] { "DAZMorphBank", "RuntimeImportFromDir" },
            // clothing/hair reset over every installed item (VamScanCache fix #3 targets SyncAnatomy)
            new[] { "DAZCharacterSelector", "RefreshDynamicClothes" },
            new[] { "DAZCharacterSelector", "RefreshDynamicHair" },
            new[] { "DAZCharacterSelector", "ResetClothing" },
            new[] { "DAZCharacterSelector", "ResetHair" },
            new[] { "DAZCharacterSelector", "SetActiveClothingItem" },
            new[] { "DAZCharacterSelector", "SetActiveHairItem" },
            new[] { "DAZCharacterSelector", "SyncAnatomy" },
            // inside the morph import / clothing refresh: which part is data (cacheable) vs per-person objects
            new[] { "DAZMorphBank", "RuntimeImportMorph" },
            new[] { "DAZMorph", "LoadMetaFromJSON" },
            new[] { "DAZMorphBank", "AddMorphUsingSubBanks" },
            new[] { "DAZMorphBank", "RebuildAllLookups" },
            new[] { "DAZMorphSubBank", "CompleteRuntimeMorphAdd" },
            new[] { "MVR.FileManagement.DirectoryEntry", "GetFiles" },
            new[] { "DAZCharacterSelector", "InitClothingItems" },
            new[] { "DAZCharacterSelector", "InitHairItems" },
            new[] { "GenerateDAZDynamicSelectorUI", "Resync" },
        };

        // Every Nth FileExists call records its caller, to attribute the ~100k calls per load.
        private const int CallerSampleEvery = 64;
        private static readonly Dictionary<string, int> FileExistsCallers = new Dictionary<string, int>();
        private static IntPtr _fileExists;
        private static long _fileExistsSeq;

        private class Counter { public string Name; public long Calls, Ticks, GcCalls, GcTicks; }
        private sealed class State { public long Start; public int Gc; }

        private static readonly Dictionary<IntPtr, Counter> Counters = new Dictionary<IntPtr, Counter>();
        private static StreamWriter _csv;
        private static ManualLogSource _log;

        /// <param name="only">"Type.Method, Type.Method" = count just these (light, for timing a few candidates);
        /// empty = the built-in diagnostic list above.</param>
        public static void Apply(Harmony harmony, ManualLogSource log, string only = "")
        {
            _log = log;
            var targets = new List<string[]>();
            foreach (var raw in (only ?? "").Split(','))
            {
                var s = raw.Trim();
                int dot = s.LastIndexOf('.');
                if (dot > 0) targets.Add(new[] { s.Substring(0, dot), s.Substring(dot + 1) });
            }
            if (targets.Count == 0) targets.AddRange(Targets);
            var prefix = new HarmonyMethod(typeof(LookupCounters).GetMethod(nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic));
            var postfix = new HarmonyMethod(typeof(LookupCounters).GetMethod(nameof(Postfix), BindingFlags.Static | BindingFlags.NonPublic));
            foreach (var t in targets)
            {
                var type = AccessTools.TypeByName(t[0]);
                if (type == null) { log.LogWarning("[Lookups] type not found: " + t[0]); continue; }
                int n = 0;
                foreach (var m in AccessTools.GetDeclaredMethods(type))
                {
                    if (m.Name != t[1] || m.IsAbstract || m.IsGenericMethodDefinition) continue;
                    // one counter per overload, created before patching so the dictionary is read-only at runtime
                    Counters[m.MethodHandle.Value] = new Counter { Name = LoadTimers.Describe(m) };
                    if (t[1] == "FileExists") _fileExists = m.MethodHandle.Value;
                    try { harmony.Patch(m, prefix, postfix); n++; }
                    catch (Exception e) { Counters.Remove(m.MethodHandle.Value); log.LogWarning("[Lookups] could not patch " + LoadTimers.Describe(m) + ": " + e.Message); }
                }
                if (n == 0) log.LogWarning("[Lookups] method not found: " + t[0] + "." + t[1]);
            }
            var file = Path.Combine(ProfilerPlugin.OutDir, "lookups_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
            _csv = new StreamWriter(file) { AutoFlush = true };
            _csv.WriteLine("scene_end,method,calls,total_ms,us_per_call,gc_calls,ms_in_gc_calls,ms_without_gc_calls");
            log.LogInfo("[Lookups] counting " + Counters.Count + " methods during scene loads -> " + file);
        }

        public static void Reset()
        {
            foreach (var c in Counters.Values) { c.Calls = c.Ticks = c.GcCalls = c.GcTicks = 0; }
            lock (FileExistsCallers) FileExistsCallers.Clear();
        }

        public static void Dump()
        {
            if (_csv == null) return;
            var list = new List<Counter>(Counters.Values);
            list.Sort((a, b) => b.Ticks.CompareTo(a.Ticks));
            foreach (var c in list)
            {
                if (c.Calls == 0) continue;
                double ms = c.Ticks * 1000.0 / Stopwatch.Frequency;
                double gcMs = c.GcTicks * 1000.0 / Stopwatch.Frequency;
                _csv.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "{0:HH:mm:ss.fff},{1},{2},{3:F1},{4:F1},{5},{6:F1},{7:F1}", DateTime.Now, c.Name.Replace(',', ';'), c.Calls, ms, ms * 1000.0 / c.Calls,
                    c.GcCalls, gcMs, ms - gcMs));
                if (ms > 50) _log?.LogInfo(string.Format("[Lookups] {0}: {1} calls, {2:F0} ms", c.Name, c.Calls, ms));
            }
            lock (FileExistsCallers)
                foreach (var kv in FileExistsCallers)
                    _csv.WriteLine(string.Format("{0:HH:mm:ss.fff},FileExists caller (sampled 1/{1}): {2},{3},,",
                        DateTime.Now, CallerSampleEvery, kv.Key.Replace(',', ';'), kv.Value * CallerSampleEvery));
        }

        // GC count before/after: a call during which a collection ran carries the GC pause in its time,
        // so those calls are summed separately (real cost vs GC noise).
        private static void Prefix(out State __state) { __state = new State { Gc = GC.CollectionCount(0), Start = Stopwatch.GetTimestamp() }; }

        private static void Postfix(State __state, MethodBase __originalMethod)
        {
            long dt = Stopwatch.GetTimestamp() - __state.Start;
            if (!Counters.TryGetValue(__originalMethod.MethodHandle.Value, out var c)) return;
            Interlocked.Increment(ref c.Calls);
            Interlocked.Add(ref c.Ticks, dt);
            if (GC.CollectionCount(0) != __state.Gc) { Interlocked.Increment(ref c.GcCalls); Interlocked.Add(ref c.GcTicks, dt); }
            if (__originalMethod.MethodHandle.Value == _fileExists && Interlocked.Increment(ref _fileExistsSeq) % CallerSampleEvery == 0)
                SampleCaller();
        }

        private static void SampleCaller()
        {
            // first frame outside the profiler and outside FileManager.FileExists (the patched copy keeps its name)
            var frames = new StackTrace(1, false).GetFrames();
            string caller = "?";
            if (frames != null)
                foreach (var f in frames)
                {
                    var m = f.GetMethod();
                    if (m == null || m.DeclaringType == typeof(LookupCounters) || m.Name.Contains("FileExists")) continue;
                    caller = (m.DeclaringType != null ? m.DeclaringType.Name : "") + "." + m.Name;
                    break;
                }
            lock (FileExistsCallers) { FileExistsCallers.TryGetValue(caller, out var n); FileExistsCallers[caller] = n + 1; }
        }
    }
}
