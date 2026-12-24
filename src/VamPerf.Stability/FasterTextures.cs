using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using BepInEx.Configuration;
using HarmonyLib;
using VamPerf.PackageIndex;

namespace VamPerf.Stability
{
    /// <summary>
    /// FasterTextures (v0.5, off by default). VaM's image loader (ImageLoaderThreaded) has ONE worker thread that reads or
    /// decodes one image at a time, and its main-thread side takes one finished image per frame. Measured (Scene A,
    /// disk cache warm): per texture 27-36 ms on the worker, 15-19 ms waiting for the next frame, 10-11 ms on the main
    /// thread; a browser thumbnail 0.7 ms + 0.1 ms of work and 10.6 ms of waiting for its frame.
    /// Two things, both through VaM's own code (nothing of it is copied):
    /// 1. Ahead: a few worker threads of ours call VaM's own QueuedImage.Process for images further down VaM's queue, so that
    ///    VaM's worker and main thread find them ready. A lock around Process (prefix + finalizer) makes sure VaM's worker
    ///    and ours never work on the same image. Left to VaM alone: the first image of the queue, images VaM will answer
    ///    from its in-memory cache, web images, thumbnails, and an image whose texture cache file one still in flight may write
    ///    (reading that file at that moment fails, and the texture would stay missing).
    /// 2. More than one finished image per frame: after VaM's own Update of the loader, the same Update is run again while
    ///    the first image of the queue is ready and a time budget lasts (thumbnails: always; textures: only while a scene
    ///    loads, so that a running scene gets no longer frames than VaM gives it).
    /// Any exception switches the part off for the session; VaM's loader then works alone as before.
    /// </summary>
    internal sealed class FasterTextures
    {
        private static FasterTextures _self;
        private readonly int _workers, _maxAhead;
        private readonly float _thumbBudgetMs, _loadBudgetMs;
        private bool _on = true, _reenter;
        private readonly FieldInfo _queueF, _taskF, _texCacheF, _workingF;
        private readonly MethodInfo _update, _process;
        private readonly FieldInfo _qProcessed, _qCancel, _qPath, _qThumb, _qSkipCache, _qFinished, _qError;
        private readonly PropertyInfo _qSig;
        private readonly Queue<object> _work = new Queue<object>();
        private readonly HashSet<object> _taken = new HashSet<object>();
        private readonly HashSet<string> _keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // TextureKey of everything in _taken
        private readonly List<object> _prune = new List<object>();
        private Thread[] _pool;
        private volatile bool _stop;
        private long _ahead, _extra;          // counters for the log
        private float _nextLog;
        public bool Loading;                  // set by the plugin every frame

        public FasterTextures(ConfigFile cfg, Harmony harmony)
        {
            _workers = cfg.Bind("FasterTextures", "Workers", 4, new ConfigDescription("Worker threads that read / decode images ahead of VaM's own single worker.", new AcceptableValueRange<int>(1, 12))).Value;
            _maxAhead = cfg.Bind("FasterTextures", "MaxAhead", 6, new ConfigDescription("At most this many images are prepared ahead and wait for VaM's main thread (each holds its decoded data: up to 64 MB for a 4096 x 4096 texture).", new AcceptableValueRange<int>(1, 32))).Value;
            _thumbBudgetMs = cfg.Bind("FasterTextures", "ThumbnailMsPerFrame", 3f, new ConfigDescription("Browser thumbnails: after VaM's own one per frame, more ready ones are taken while this many milliseconds last. 0 = VaM's one per frame.", new AcceptableValueRange<float>(0f, 20f))).Value;
            _loadBudgetMs = cfg.Bind("FasterTextures", "TextureMsPerFrameWhileLoading", 25f, new ConfigDescription("Textures while a scene loads: more than VaM's one per frame while this many milliseconds last. 0 = VaM's one per frame. In a running scene it is always one per frame, as in VaM.", new AcceptableValueRange<float>(0f, 100f))).Value;
            const BindingFlags f = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            Type il = typeof(ImageLoaderThreaded), q = typeof(ImageLoaderThreaded.QueuedImage);
            _queueF = il.GetField("queuedImages", f); _taskF = il.GetField("imageLoaderTask", f); _texCacheF = il.GetField("textureCache", f);
            _update = Compat.Find(StabilityPlugin.Log, il, "Update", typeof(void));
            _process = Compat.Find(StabilityPlugin.Log, q, "Process", typeof(void));
            _workingF = _taskF != null ? _taskF.FieldType.GetField("working", f) : null;
            _qProcessed = q.GetField("processed", f); _qCancel = q.GetField("cancel", f); _qPath = q.GetField("imgPath", f); _qThumb = q.GetField("isThumbnail", f);
            _qSkipCache = q.GetField("skipCache", f); _qFinished = q.GetField("finished", f); _qError = q.GetField("hadError", f);
            _qSig = q.GetProperty("cacheSignature", f);
            if (_queueF == null || _taskF == null || _texCacheF == null || _update == null || _process == null || _workingF == null || _qProcessed == null || _qCancel == null
                || _qPath == null || _qThumb == null || _qSkipCache == null || _qFinished == null || _qError == null || _qSig == null
                || _queueF.FieldType != typeof(LinkedList<ImageLoaderThreaded.QueuedImage>))
                throw new Exception("VaM's image loader is not as expected");
            const BindingFlags s = BindingFlags.Static | BindingFlags.NonPublic;
            Type me = typeof(FasterTextures);
            _self = this;
            harmony.Patch(_process, prefix: new HarmonyMethod(me.GetMethod(nameof(ProcessPre), s)), finalizer: new HarmonyMethod(me.GetMethod(nameof(ProcessFinal), s)));
            harmony.Patch(_update, postfix: new HarmonyMethod(me.GetMethod(nameof(UpdatePost), s)));
            var finish = Compat.Find(StabilityPlugin.Log, q, "Finish", typeof(void));
            if (finish != null) harmony.Patch(finish, postfix: new HarmonyMethod(me.GetMethod(nameof(FinishPost), s)));
            _pool = new Thread[_workers];
            for (int i = 0; i < _workers; i++)
            {
                _pool[i] = new Thread(Work) { IsBackground = true, Name = "VamPerf image worker " + (i + 1), Priority = ThreadPriority.BelowNormal };
                _pool[i].Start();
            }
        }

        // One image is never worked on by two threads (VaM's worker and one of ours): both go through this lock.
        private static void ProcessPre(object __instance, out bool __state)
        {
            __state = false;
            // also after the part has stopped: one of our workers may still be inside Process for this image
            if (_self == null) return;
            Monitor.Enter(__instance);
            __state = true;
        }
        private static Exception ProcessFinal(object __instance, bool __state, Exception __exception)
        {
            if (__state) Monitor.Exit(__instance);
            return __exception;
        }

        // VaM keeps an image's decoded bytes (raw: 64 MB for a 4096 x 4096 texture, a normal map's preprocessing makes it twice that)
        // on the queued image after Finish has put them into the texture; nothing in VaM reads raw afterwards (only Process and Finish
        // do), so it goes now instead of living on as long as anything holds the queued image: less garbage held between GCs.
        private static void FinishPost(ImageLoaderThreaded.QueuedImage __instance)
        {
            if (__instance != null && (__instance.finished || __instance.hadError)) __instance.raw = null;
        }

        private void Fail(Exception e)
        {
            _on = false; _stop = true;
            lock (_work) { _work.Clear(); Monitor.PulseAll(_work); }
            StabilityPlugin.Log.LogError("faster textures stopped for this session (VaM's own loader works alone again): " + e);
            StabilityPlugin.Report("FasterTextures", VamPerf.Shared.ModuleStatus.Failed, "Stopped for this session after an error; VaM's own loader works alone.");
        }

        private void Work()
        {
            while (!_stop)
            {
                object qi;
                lock (_work)
                {
                    while (_work.Count == 0 && !_stop) Monitor.Wait(_work, 500);
                    if (_stop) return;
                    qi = _work.Dequeue();
                }
                // VaM's own method (through the lock above). An image it cannot do stays unprocessed: VaM's worker takes it later.
                // (the lock is taken here too, so "already processed" is read under it; the prefix takes it again: same thread)
                try { lock (qi) { if (!(bool)_qCancel.GetValue(qi) && !(bool)_qProcessed.GetValue(qi)) _process.Invoke(qi, null); } } catch { }
            }
        }

        /// <summary>Main thread, every frame: hands images further down VaM's queue to our workers.</summary>
        public void Update(float now)
        {
            if (!_on) return;
            try
            {
                var il = ImageLoaderThreaded.singleton;
                if (il == null) return;
                var queue = _queueF.GetValue(il) as LinkedList<ImageLoaderThreaded.QueuedImage>;
                var cache = _texCacheF.GetValue(il) as IDictionary;
                if (queue == null || queue.Count == 0) { if (_taken.Count > 0) { _taken.Clear(); _keys.Clear(); } return; }
                // what we took and VaM has finished, cancelled or dropped since
                _prune.Clear();
                // (every 30th frame also what is no longer in VaM's queue at all: VaM can drop an image without marking it)
                bool gone = UnityEngine.Time.frameCount % 30 == 0;
                foreach (object t in _taken)
                    if ((bool)_qFinished.GetValue(t) || (bool)_qCancel.GetValue(t) || (bool)_qError.GetValue(t) || (gone && !queue.Contains((ImageLoaderThreaded.QueuedImage)t))) _prune.Add(t);
                foreach (object t in _prune) { _taken.Remove(t); _keys.Remove(Key((ImageLoaderThreaded.QueuedImage)t)); }
                if (queue.Count < 2) return;   // only VaM's own head image is left
                int waiting = _taken.Count, seen = 0;
                // the first one belongs to VaM's own worker: never taken, and a later request for the SAME image waits for it (also when it
                // is read already: VaM writes its texture cache file when it finishes it)
                string headKey = Key(queue.First.Value);
                var node = queue.First.Next;
                while (node != null && waiting < _maxAhead && seen < 64)
                {
                    ImageLoaderThreaded.QueuedImage qi = node.Value;
                    node = node.Next; seen++;
                    if (qi == null || qi.processed || qi.cancel || qi.isThumbnail || _taken.Contains(qi)) continue;
                    string path = qi.imgPath;
                    if (string.IsNullOrEmpty(path) || path == "NULL" || path.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!qi.skipCache && cache != null && cache.Contains(qi.cacheSignature)) continue;  // VaM answers it from its memory cache
                    string key = Key(qi);
                    if (string.Equals(key, headKey, StringComparison.OrdinalIgnoreCase) || !_keys.Add(key)) continue; // the same image is already on its way
                    _taken.Add(qi); waiting++; _ahead++;
                    lock (_work) { _work.Enqueue(qi); Monitor.Pulse(_work); }
                }
                if (now >= _nextLog && (_ahead > 0 || _extra > 0))
                {
                    _nextLog = now + 10f;
                    StabilityPlugin.Log.LogInfo("faster textures: " + _ahead + " images prepared ahead, " + _extra + " taken beyond VaM's one per frame (since the last line)");
                    _ahead = 0; _extra = 0;
                }
            }
            catch (Exception e) { Fail(e); }
        }

        private static string Key(ImageLoaderThreaded.QueuedImage qi) { return qi == null || qi.imgPath == null ? "" : TextureKey.Of(qi.imgPath, qi.cacheSignature); }

        // After VaM's own Update of its loader: run it again while the first image is ready and the budget lasts.
        private static void UpdatePost(ImageLoaderThreaded __instance)
        {
            FasterTextures me = _self;
            if (me == null || !me._on || me._reenter) return;
            try
            {
                var queue = me._queueF.GetValue(__instance) as LinkedList<ImageLoaderThreaded.QueuedImage>;
                if (queue == null || queue.Count == 0) return;
                object task = me._taskF.GetValue(__instance);
                if (task == null) return;
                long start = Stopwatch.GetTimestamp();
                while (queue.Count > 0)
                {
                    ImageLoaderThreaded.QueuedImage first = queue.First.Value;
                    if (first == null) break;
                    float budget = first.isThumbnail ? me._thumbBudgetMs : (me.Loading ? me._loadBudgetMs : 0f);
                    if (budget <= 0f || (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency >= budget) break;
                    // Only images that are ready or will be within a moment: a thumbnail (VaM's worker has just been woken for it
                    // and needs under a millisecond) or one of ours. A texture VaM's worker has to read itself is left to the next frame.
                    if (!first.processed && !first.isThumbnail) break;   // not ready (also one of ours that is still being read): next frame, no waiting
                    if (first.isThumbnail) while ((bool)me._workingF.GetValue(task) && (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency < budget) Thread.Sleep(0);
                    if ((bool)me._workingF.GetValue(task) || !first.processed) break;
                    me._reenter = true;
                    try { me._update.Invoke(__instance, null); } finally { me._reenter = false; }
                    me._extra++;
                }
            }
            catch (Exception e) { me.Fail(e.InnerException ?? e); }
        }

        public void Close()
        {
            _on = false; _stop = true;
            lock (_work) { _work.Clear(); Monitor.PulseAll(_work); }
        }
    }
}
