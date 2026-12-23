using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using BepInEx.Configuration;
using UnityEngine;

namespace VamPerf.Stability
{
    /// <summary>
    /// Memory numbers. VaM itself (1.22.0.13) runs its memory pass at the START of every scene load when the user
    /// preference "optimize memory on scene load" is on (default): every Person unloads the characters / clothing / hair /
    /// morph data it does not use, then Resources.UnloadUnusedAssets + GC.Collect; textures are reference-counted and
    /// destroyed with their last user.
    /// This part only reports: the numbers after every load (log + BepInEx\VamPerf\memory_*.csv), right after the load and
    /// once VaM's image loader has finished. It changes nothing.
    /// Measured and dropped:
    /// - VaM's own pass (MemoryOptimizer.OptimizeMemoryUsage) once more right after each load (Scene A -> Scene B -> Scene A,
    ///   ): a 1.7-2.0 s pause, the same memory once the textures are in (9.19 / 13.40 GB in use / committed against
    ///   8.91 / 13.71 without), and the next loads slower (8.4 / 11.8 s against 6.3 / 10.7 s).
    /// - "Clear the atom pool": VaM's pool was empty in that session, nothing to measure.
    /// - Dropping the thumbnail cache (ImageLoaderThreaded.PurgeAllThumbnailTextures) when no file browser is open: 270
    ///   thumbnails = 50 MB, and the same cache also feeds the clothing / hair item lists and the Hub
    ///   browser, which would go blank while open.
    /// </summary>
    internal sealed class MemoryReport
    {
        private readonly float _delay;
        private string _csv; // the file; every write opens, appends and closes it (no handle held: a long-lived one went invalid once)
        private int _load;
        private float _sampleAt = -1f, _lateAt = -1f, _endedAt;
        private string _scene = "";
        private FieldInfo _poolField, _thumbField, _texField, _immField, _queueField;


        public MemoryReport(ConfigFile cfg)
        {
            _delay = cfg.Bind("MemoryReport", "DelaySeconds", 0.2f, new ConfigDescription("Seconds after the end of a load before the first numbers are taken.", new AcceptableValueRange<float>(0f, 30f))).Value;
            const BindingFlags f = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            _poolField = typeof(SuperController).GetField("typeToAtomPool", f);
            _thumbField = typeof(ImageLoaderThreaded).GetField("thumbnailCache", f);
            _texField = typeof(ImageLoaderThreaded).GetField("textureCache", f);
            _immField = typeof(ImageLoaderThreaded).GetField("immediateTextureCache", f);
            _queueField = typeof(ImageLoaderThreaded).GetField("numRealQueuedImages", f);
            if (_poolField == null) StabilityPlugin.Log.LogWarning("memory: SuperController.typeToAtomPool not found: pooled atoms are not counted");
            _csv = Path.Combine(StabilityPlugin.OutDir, "memory_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
            StabilityPlugin.Append(_csv, "time,load,scene,when,working_set_gb,commit_gb,mono_heap_gb,unity_allocated_gb,unity_reserved_gb,pooled_atoms,pooled_persons,textures,texture_gb_est,thumbnails,thumbnail_gb_est,action,peak_commit_gb");
        }

        private struct Sample { public float Ws, Commit, PeakCommit, Mono, UnityAlloc, UnityRes, TexGb, ThumbGb; public int Pooled, PooledPersons, Tex, Thumbs; }

        private static void Count(FieldInfo field, out int n, out float gb)
        {
            n = 0; gb = 0f;
            var il = ImageLoaderThreaded.singleton;
            if (field == null || il == null) return;
            var d = field.GetValue(il) as Dictionary<string, Texture2D>;
            if (d == null) return;
            long bytes = 0;
            foreach (var t in d.Values)
            {
                if (t == null) continue;
                n++;
                bytes += (long)(t.width * (double)t.height * BytesPerPixel(t.format) * (t.mipmapCount > 1 ? 1.333 : 1.0)); // estimate from size and format
            }
            gb = bytes / 1073741824f;
        }

        private static double BytesPerPixel(TextureFormat f)
        {
            switch (f)
            {
                case TextureFormat.DXT1: case TextureFormat.DXT1Crunched: return 0.5;
                case TextureFormat.DXT5: case TextureFormat.DXT5Crunched: case TextureFormat.BC7: return 1.0;
                case TextureFormat.Alpha8: case TextureFormat.R8: return 1.0;
                case TextureFormat.RGB24: return 3.0;
                default: return 4.0;
            }
        }

        private Sample Take(SuperController sc)
        {
            var s = new Sample();
            var mo = MemoryOptimizer.singleton;
            if (mo != null) { s.Ws = mo.WorkingSetSizeInGB; s.Commit = mo.PageFileUsageInGB; s.PeakCommit = mo.PeakPageFileUsageInGB; }
            s.Mono = GC.GetTotalMemory(false) / 1073741824f;
            s.UnityAlloc = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1073741824f;
            s.UnityRes = UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1073741824f;
            var pool = _poolField != null ? _poolField.GetValue(sc) as Dictionary<string, List<Atom>> : null;
            if (pool != null)
                foreach (var kv in pool)
                    foreach (Atom a in kv.Value)
                        if (a != null && a.inPool) { s.Pooled++; if (kv.Key == "Person") s.PooledPersons++; }
            int n; float gb;
            Count(_texField, out n, out gb); s.Tex = n; s.TexGb = gb;
            Count(_immField, out n, out gb); s.Tex += n; s.TexGb += gb;
            Count(_thumbField, out n, out gb); s.Thumbs = n; s.ThumbGb = gb;
            return s;
        }

        private void Write(string when, Sample s, string action)
        {
            StabilityPlugin.Log.LogInfo(string.Format(CultureInfo.InvariantCulture,
                "memory {0} load {1} ({2}): process {3:F2} GB in use / {4:F2} GB committed (peak since VaM's start {15:F2} GB), Mono heap {5:F2} GB, Unity {6:F2} / {7:F2} GB, pooled atoms {8} ({9} Persons), textures {10} (~{11:F2} GB), thumbnails {12} (~{13:F2} GB){14}",
                when, _load, _scene, s.Ws, s.Commit, s.Mono, s.UnityAlloc, s.UnityRes, s.Pooled, s.PooledPersons, s.Tex, s.TexGb, s.Thumbs, s.ThumbGb, action.Length > 0 ? " -> " + action : "", s.PeakCommit));
            StabilityPlugin.Append(_csv,
                string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3},{4:F3},{5:F3},{6:F3},{7:F3},{8:F3},{9},{10},{11},{12:F3},{13},{14:F3},{15},{16:F3}",
                    StabilityPlugin.Stamp(), _load, _scene.Replace(',', ';'), when, s.Ws, s.Commit, s.Mono, s.UnityAlloc, s.UnityRes, s.Pooled, s.PooledPersons, s.Tex, s.TexGb, s.Thumbs, s.ThumbGb, action, s.PeakCommit));
        }

        public void OnLoadEnd(SuperController sc, float now)
        {
            _load++;
            _scene = sc.LoadedSceneName ?? "";
            _sampleAt = now + _delay;
            _lateAt = -1f; _endedAt = now;
        }

        public void Update(SuperController sc, bool loading, float now)
        {
            if (loading) { _sampleAt = _lateAt = -1f; return; }
            if (_sampleAt >= 0f && now >= _sampleAt)
            {
                _sampleAt = -1f;
                _lateAt = now + 1f;
                Write("after", Take(sc), "");
            }
            // the honest end state: once VaM's image loader has nothing left (textures keep arriving for seconds after a load)
            if (_lateAt >= 0f && now >= _lateAt)
            {
                var il = ImageLoaderThreaded.singleton;
                object qv = il != null && _queueField != null ? _queueField.GetValue(il) : null;
                int q = qv is int ? (int)qv : 0;
                if (q > 0 && now - _endedAt < 30f) { _lateAt = now + 1f; return; }
                _lateAt = -1f;
                Write("textures in", Take(sc), "");
            }
        }
    }
}
