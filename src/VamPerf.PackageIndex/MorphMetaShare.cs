using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using SimpleJSON;

namespace VamPerf.PackageIndex
{
    /// <summary>
    /// DAZMorph.LoadMetaFromJSON parses the same morph .vmi JSON for every Person (~15k morphs each, 0.6 s per Scene A
    /// load, Enum.Parse per formula). The JSONNode comes from VarPackage.GetJSONCache, i.e. the same object for every
    /// Person, so the parsed result is remembered per JSONNode and copied onto the next DAZMorph. Data only: each
    /// DAZMorph gets its own new DAZMorphFormula objects. Dropped on every package-index change. Loose morph files are parsed
    /// into a new node every time, so they could never hit and are not kept.
    /// </summary>
    internal static class MorphMetaShare
    {
        private sealed class Meta
        {
            public string MorphName, DisplayName, OverrideName, Group, Region, OverrideRegion;
            public bool HasMin, HasMax, HasNumDeltas, HasPose, HasFormulas;
            public float Min, Max;
            public int NumDeltas;
            public bool IsPoseControl;
            public DAZMorphFormula[] Formulas; // template, never handed out
        }

        private sealed class RefEq : IEqualityComparer<JSONNode>
        {
            public bool Equals(JSONNode a, JSONNode b) => ReferenceEquals(a, b);
            public int GetHashCode(JSONNode o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
        }

        private static readonly object Gate = new object();
        private static readonly Dictionary<JSONNode, Meta> Cache = new Dictionary<JSONNode, Meta>(new RefEq());
        [ThreadStatic] private static JSONNode _fromPackage;
        private static bool _verify;
        private static int _hits, _misses, _mismatches;
        private static ManualLogSource _log;

        public static void Apply(Harmony harmony, ManualLogSource log, bool verify)
        {
            _log = log;
            _verify = verify;
            var load = Compat.Find(log, typeof(DAZMorph), "LoadMetaFromJSON", typeof(void), typeof(JSONNode));
            var fm = typeof(MVR.FileManagement.FileManager);
            var refresh = Compat.Find(log, fm, "Refresh", typeof(void));
            var clearAll = Compat.Find(log, fm, "ClearAll", typeof(void));
            var cached = Compat.Find(log, typeof(MVR.FileManagement.VarPackage), "GetJSONCache", typeof(JSONNode), typeof(string));
            if (load == null || refresh == null || clearAll == null || cached == null) { log.LogWarning("MorphMetaShare disabled."); return; }
            var inv = new HarmonyMethod(typeof(MorphMetaShare).GetMethod(nameof(Invalidate), BindingFlags.Static | BindingFlags.NonPublic));
            harmony.Patch(refresh, inv, inv);
            harmony.Patch(clearAll, inv);
            harmony.Patch(cached, null, new HarmonyMethod(typeof(MorphMetaShare).GetMethod(nameof(PackageNode), BindingFlags.Static | BindingFlags.NonPublic)));
            harmony.Patch(load,
                new HarmonyMethod(typeof(MorphMetaShare).GetMethod(nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic)),
                new HarmonyMethod(typeof(MorphMetaShare).GetMethod(nameof(Postfix), BindingFlags.Static | BindingFlags.NonPublic)));
            log.LogInfo("MorphMetaShare on" + (verify ? ", Verify" : ""));
        }

        private static void Invalidate()
        {
            lock (Gate)
            {
                if (_hits + _misses > 0)
                    _log.LogInfo(string.Format("MorphMetaShare since last index change: {0} hits, {1} misses{2}", _hits, _misses,
                        _verify ? ", " + _mismatches + " verify mismatches" : ""));
                Cache.Clear();
                _hits = _misses = 0;
            }
        }

        private static void PackageNode(JSONNode __result) { _fromPackage = __result; }

        private static bool Prefix(DAZMorph __instance, JSONNode metan, out Meta __state)
        {
            __state = null;
            if (metan == null) return true;
            Meta m;
            lock (Gate) { if (Cache.TryGetValue(metan, out m)) _hits++; else _misses++; }
            if (m == null) return true;          // miss: VaM parses, Postfix remembers
            if (_verify) { __state = m; return true; } // Verify: VaM parses anyway, Postfix compares
            Apply(m, __instance);
            return false;
        }

        private static void Postfix(DAZMorph __instance, JSONNode metan, Meta __state)
        {
            if (metan == null) return;
            if (__state != null) { Compare(__state, __instance); return; }
            if (!ReferenceEquals(metan, _fromPackage)) return;
            var m = Snapshot(metan, __instance);
            lock (Gate) if (!Cache.ContainsKey(metan)) Cache[metan] = m;
        }

        // Which optional fields VaM set comes from the JSON itself, exactly like LoadMetaFromJSON's null checks.
        private static Meta Snapshot(JSONNode metan, DAZMorph d) => new Meta
        {
            MorphName = d.morphName, DisplayName = d.displayName, OverrideName = d.overrideName,
            Group = d.group, Region = d.region, OverrideRegion = d.overrideRegion,
            HasMin = metan["min"] != null, Min = d.min,
            HasMax = metan["max"] != null, Max = d.max,
            HasNumDeltas = metan["numDeltas"] != null, NumDeltas = d.numDeltas,
            HasPose = metan["isPoseControl"] != null, IsPoseControl = d.isPoseControl,
            HasFormulas = metan["formulas"] != null, Formulas = Copy(d.formulas),
        };

        private static void Apply(Meta m, DAZMorph d)
        {
            d.morphName = m.MorphName; d.displayName = m.DisplayName; d.overrideName = m.OverrideName;
            d.group = m.Group; d.region = m.Region; d.overrideRegion = m.OverrideRegion;
            if (m.HasMin) d.min = m.Min;
            if (m.HasMax) d.max = m.Max;
            if (m.HasNumDeltas) d.numDeltas = m.NumDeltas;
            if (m.HasPose) d.isPoseControl = m.IsPoseControl;
            if (m.HasFormulas) d.formulas = Copy(m.Formulas); // own objects per DAZMorph
        }

        private static DAZMorphFormula[] Copy(DAZMorphFormula[] src)
        {
            if (src == null) return null;
            var dst = new DAZMorphFormula[src.Length];
            for (int i = 0; i < src.Length; i++)
                dst[i] = src[i] == null ? null : new DAZMorphFormula { targetType = src[i].targetType, target = src[i].target, multiplier = src[i].multiplier };
            return dst;
        }

        private static void Compare(Meta m, DAZMorph d)
        {
            var copy = new DAZMorph();
            Apply(m, copy);
            string diff = null;
            if (copy.morphName != d.morphName || copy.displayName != d.displayName || copy.overrideName != d.overrideName ||
                copy.group != d.group || copy.region != d.region || copy.overrideRegion != d.overrideRegion) diff = "names";
            else if (copy.min != d.min || copy.max != d.max || copy.numDeltas != d.numDeltas || copy.isPoseControl != d.isPoseControl) diff = "values";
            else if ((copy.formulas == null) != (d.formulas == null) || copy.formulas != null && copy.formulas.Length != d.formulas.Length) diff = "formula count";
            else if (copy.formulas != null)
                for (int i = 0; i < d.formulas.Length && diff == null; i++)
                {
                    var a = copy.formulas[i]; var b = d.formulas[i];
                    if ((a == null) != (b == null) || a != null && (a.targetType != b.targetType || a.target != b.target || a.multiplier != b.multiplier)) diff = "formula " + i;
                }
            if (diff == null) return;
            lock (Gate) _mismatches++;
            _log.LogError("MorphMetaShare MISMATCH (" + diff + ") for morph " + d.morphName);
        }

        public static string Stats()
        {
            lock (Gate) return string.Format("MorphMetaShare: {0} hits, {1} misses, {2} cached{3}", _hits, _misses, Cache.Count,
                _verify ? ", " + _mismatches + " verify mismatches" : "");
        }
    }
}
