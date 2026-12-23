using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using AssetBundles;
using BepInEx.Configuration;
using UnityEngine;

namespace VamPerf.Stability
{
    /// <summary>
    /// PreloadAtomAssets (v0.5, the user's "option 1", off by default): as soon as VaM's asset manager is ready after the
    /// start, the asset bundles of the atom types listed in Types (default: Person) are requested through VaM's own
    /// AssetBundleManager, at Unity's high background-loading priority, so that they are in memory when the first scene
    /// asks for them. Our extra reference on a bundle is given back as soon as VaM holds its own (its prefab table has the
    /// entry), or at exit.
    /// Why only at the start: measured, the first Person of a session waits 1.9-2.5 s for this bundle (real
    /// waiting over 170-226 frames, not main-thread work); asking for it at the START OF A LOAD only moved the time
    /// (v0.4). VaM's own start scene has a Person, so after the start the bundle is there anyway.
    /// </summary>
    internal sealed class AtomPreload
    {
        private readonly string[] _types;
        private readonly FieldInfo _assetByType, _cached;
        private readonly Dictionary<string, AssetBundleLoadAssetOperation> _ops = new Dictionary<string, AssetBundleLoadAssetOperation>();
        private readonly Dictionary<string, string> _keys = new Dictionary<string, string>(); // bundle -> key of VaM's prefab table
        private readonly Stopwatch _sw = new Stopwatch();
        private bool _started, _raised, _told;
        private ThreadPriority _old;

        public AtomPreload(ConfigFile cfg)
        {
            _types = cfg.Bind("PreloadAtomAssets", "Types", "Person", "Atom types (comma list) whose asset bundles are loaded right after VaM's start.").Value.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            const BindingFlags f = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            _assetByType = typeof(SuperController).GetField("atomAssetByType", f);
            _cached = typeof(SuperController).GetField("assetBundleAssetNameToPrefab", f);
            if (_assetByType == null || _cached == null) throw new Exception("VaM's atom tables are not as expected");
        }

        public void Update(SuperController sc, bool loading)
        {
            if (!_started)
            {
                if (!sc.assetManagerReady) return;
                _started = true;
                var assets = _assetByType.GetValue(sc) as Dictionary<string, SuperController.AtomAsset>;
                var cached = _cached.GetValue(sc) as Dictionary<string, GameObject>;
                if (assets == null) return;
                var asked = new List<string>();
                foreach (string raw in _types)
                {
                    string type = raw.Trim();
                    SuperController.AtomAsset aa;
                    if (!assets.TryGetValue(type, out aa) || aa == null || string.IsNullOrEmpty(aa.assetBundleName)) continue;
                    string key = aa.assetBundleName + ":" + aa.assetName;
                    if ((cached != null && cached.ContainsKey(key)) || _ops.ContainsKey(aa.assetBundleName)) continue;
                    AssetBundleLoadAssetOperation op = AssetBundleManager.LoadAssetAsync(aa.assetBundleName, aa.assetName, typeof(GameObject));
                    if (op == null) continue;
                    _ops[aa.assetBundleName] = op; _keys[aa.assetBundleName] = key;
                    asked.Add(type);
                }
                if (asked.Count == 0) return;
                _sw.Start();
                _old = Application.backgroundLoadingPriority;
                Application.backgroundLoadingPriority = ThreadPriority.High;
                _raised = true;
                StabilityPlugin.Log.LogInfo("atom preload " + StabilityPlugin.Stamp() + ": asset bundles asked for ahead: " + string.Join(", ", asked.ToArray())
                    + " (" + Time.realtimeSinceStartup.ToString("F1", CultureInfo.InvariantCulture) + " s after VaM started)");
                return;
            }
            if (_ops.Count == 0) return;
            bool allLoaded = true;
            foreach (var op in _ops.Values) if (op != null && !op.IsDone()) { allLoaded = false; break; }
            if (allLoaded && !_told)
            {
                _told = true;
                StabilityPlugin.Log.LogInfo("atom preload " + StabilityPlugin.Stamp() + ": in memory after " + _sw.Elapsed.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture) + " s");
            }
            // the priority goes back when our requests are through; during a scene load FasterLoad (or VaM's default) rules
            if (_raised && allLoaded && !loading) { Application.backgroundLoadingPriority = _old; _raised = false; }
            if (!allLoaded) return;
            // our reference goes back once VaM holds its own
            var table = _cached.GetValue(sc) as Dictionary<string, GameObject>;
            if (table == null) return;
            List<string> done = null;
            foreach (var kv in _keys) if (table.ContainsKey(kv.Value)) (done ?? (done = new List<string>())).Add(kv.Key);
            if (done == null) return;
            foreach (string bundle in done) Release(bundle);
        }

        private void Release(string bundle)
        {
            _ops.Remove(bundle); _keys.Remove(bundle);
            try { AssetBundleManager.UnloadAssetBundle(bundle); } catch (Exception e) { StabilityPlugin.Log.LogWarning("atom preload: " + bundle + ": " + e.Message); }
        }

        public void Close()
        {
            if (_raised) { Application.backgroundLoadingPriority = _old; _raised = false; }
            foreach (string bundle in new List<string>(_ops.Keys)) Release(bundle);
        }
    }
}
