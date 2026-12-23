using System;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace VamPerf.Stability
{
    /// <summary>
    /// CpuBoost "hidden GC" (off by default): VaM's Mono heap is ~3.5-4 GB after a load, so a full garbage collection stops
    /// the game for ~0.45 s, and one often comes 10-25 s after a load. This part makes that collection
    /// happen while the loading screen is still up: after VaM's load, once its texture queue has been empty for 0.5 s (and our physics
    /// settle is done), it keeps VamPerf.Load.Active true for one more frame, runs GC.Collect() there and then lets the
    /// screen fade in (SmartLoading waits for Active = false). Clear-only loads ("new scene") are left alone: VaM's own
    /// memory pass at the load start already collects there. A collection at other moments (menu open) is not done: its
    /// cost follows the live heap, not the garbage, so every forced one is a full ~0.45 s freeze.
    /// </summary>
    internal sealed class HiddenGc
    {
        private const float MaxWaitSeconds = 20f; // = SmartLoading's MaxCoverSeconds: a stuck image queue never holds the screen
        private readonly FieldInfo _queued = typeof(ImageLoaderThreaded).GetField("numRealQueuedImages", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private bool _armed;
        private int _gcAtLoadEnd;
        private float _loadEnd = -1f, _emptySince = -1f;
        private const float EmptyForSeconds = 0.5f; // the queue is briefly empty right at VaM's load end and fills again

        /// <summary>true while this part holds the load open (the loading screen stays up).</summary>
        public bool Holding { get { return _armed && _loadEnd >= 0f; } }

        public void OnLoadStart(bool clearOnly) { _armed = !clearOnly; _loadEnd = -1f; _emptySince = -1f; }

        /// <summary>Every frame. settling = our physics settle still holds the scene.</summary>
        public void Update(bool loading, bool settling, float now)
        {
            if (!_armed) return;
            if (loading) { _loadEnd = -1f; return; }
            if (_loadEnd < 0f) { _loadEnd = now; _gcAtLoadEnd = GC.CollectionCount(0); }
            if (settling) return;
            object q = _queued != null && ImageLoaderThreaded.singleton != null ? _queued.GetValue(ImageLoaderThreaded.singleton) : null;
            bool empty = !(q is int) || (int)q <= 0;
            if (!empty) _emptySince = -1f; else if (_emptySince < 0f) _emptySince = now;
            bool texturesIn = empty && now - _emptySince >= EmptyForSeconds;
            if (!texturesIn && now - _loadEnd < MaxWaitSeconds) return;
            _armed = false;
            if (GC.CollectionCount(0) != _gcAtLoadEnd)
            {
                // VaM's own full collection often comes while the textures arrive; a second one then frees ~50 MB for 0.45 s
                StabilityPlugin.Log.LogInfo(string.Format(CultureInfo.InvariantCulture, "hidden GC: not needed, VaM already collected under the loading screen ({0:F1} s after its load ended)", now - _loadEnd));
                return;
            }
            long heap = GC.GetTotalMemory(false);
            var sw = Stopwatch.StartNew();
            GC.Collect();
            sw.Stop();
            StabilityPlugin.Log.LogInfo(string.Format(CultureInfo.InvariantCulture,
                "hidden GC: full collection {0:F0} ms, {1:F1} s after VaM's load ended{2}, Mono heap {3} -> {4} MB",
                sw.Elapsed.TotalMilliseconds, now - _loadEnd, texturesIn ? " (textures in)" : " (image queue still busy: waited the maximum)",
                heap >> 20, GC.GetTotalMemory(false) >> 20));
        }

        public void Close() { _armed = false; }
    }
}
