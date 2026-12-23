using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace VamPerf.PackageIndex
{
    /// <summary>
    /// DAZClothingItem/DAZHairGroup.SetUserPrefsPath runs for every installed clothing/hair item of every Person
    /// (~12k per Person here) and costs two regexes each: userPrefsPath = RemovePackageFromPath(path) with .vam -> .prefs.
    /// For package items that is a pure function of dynamicRuntimeLoadPath, so the result is remembered per path
    /// (never stale: it doesn't depend on the package index). Built-in items (no path) run VaM's code as before.
    /// </summary>
    internal static class UserPrefsPathMemo
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, string> Memo = new Dictionary<string, string>();
        private static AccessTools.FieldRef<DAZDynamicItem, string> _userPrefsPath;
        private static bool _verify;
        private static int _hits, _misses, _mismatches;
        private static ManualLogSource _log;

        public static void Apply(Harmony harmony, ManualLogSource log, bool verify)
        {
            _log = log;
            _verify = verify;
            var field = AccessTools.Field(typeof(DAZDynamicItem), "userPrefsPath");
            var pathField = AccessTools.Field(typeof(DAZDynamicItem), "dynamicRuntimeLoadPath");
            if (field == null || field.FieldType != typeof(string) || pathField == null || pathField.FieldType != typeof(string))
            {
                log.LogWarning("UserPrefsPathMemo disabled: DAZDynamicItem fields not as expected.");
                return;
            }
            _userPrefsPath = AccessTools.FieldRefAccess<DAZDynamicItem, string>("userPrefsPath");
            int n = 0;
            // same body in both overrides (verified in the decompiled 1.22.0.13 code)
            foreach (var t in new[] { typeof(DAZClothingItem), typeof(DAZHairGroup) })
            {
                var m = Compat.Find(log, t, "SetUserPrefsPath", typeof(void));
                if (m == null) continue;
                harmony.Patch(m,
                    new HarmonyMethod(typeof(UserPrefsPathMemo).GetMethod(nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic)),
                    new HarmonyMethod(typeof(UserPrefsPathMemo).GetMethod(nameof(Postfix), BindingFlags.Static | BindingFlags.NonPublic)));
                n++;
            }
            log.LogInfo("UserPrefsPathMemo on (" + n + " methods)" + (verify ? ", Verify" : ""));
        }

        private static bool Prefix(DAZDynamicItem __instance)
        {
            string key = __instance.dynamicRuntimeLoadPath;
            if (string.IsNullOrEmpty(key)) return true; // built-in item: VaM's own branch
            string hit;
            lock (Gate)
            {
                if (Memo.TryGetValue(key, out hit)) _hits++; else _misses++;
            }
            if (hit == null || _verify) return true; // miss, or Verify: run VaM's code and compare in Postfix
            _userPrefsPath(__instance) = hit;
            return false;
        }

        private static void Postfix(DAZDynamicItem __instance)
        {
            string key = __instance.dynamicRuntimeLoadPath;
            if (string.IsNullOrEmpty(key)) return;
            string value = _userPrefsPath(__instance);
            lock (Gate)
            {
                if (!Memo.TryGetValue(key, out var known)) { Memo[key] = value; return; }
                if (_verify && known != value)
                {
                    _mismatches++;
                    _log.LogError("UserPrefsPathMemo MISMATCH for " + key + ": cached '" + known + "', fresh '" + value + "'");
                }
            }
        }

        public static string Stats()
        {
            lock (Gate) return string.Format("UserPrefsPathMemo: {0} hits, {1} misses, {2} entries{3}", _hits, _misses, Memo.Count,
                _verify ? ", " + _mismatches + " verify mismatches" : "");
        }
    }
}
