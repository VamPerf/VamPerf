using UnityEngine;

namespace VamPerf.Stability
{
    /// <summary>
    /// FasterLoad. VaM (1.22.0.13) never sets Application.backgroundLoadingPriority, so Unity keeps its default
    /// (BelowNormal): what is loaded in the background (asset bundles of atoms and of CustomUnityAssets) is handed to the
    /// main thread for at most 4 ms per frame. During a scene load nobody needs smooth frames: High (50 ms per frame)
    /// from the start of a load to its end, then the value that was set before comes back.
    /// Measured (Scene A, first load, desktop capped 90, VamScanCache off): 20.6-20.8 s -> 18.4 s; the wait for
    /// the scene's CustomUnityAsset bundle 3.0 -> 1.3 s.
    /// Tried and dropped the same day: requesting the asset bundles of every atom type of the scene at the start of the
    /// load (AssetBundleManager.LoadAssetAsync ahead of SuperController.LoadCo): 20.3 s alone, 18.8 s together with the
    /// priority (18.4 s without it): the time only moves to other steps, the Person prefab is main-thread work either way.
    /// </summary>
    internal sealed class LoadBoost
    {
        private bool _raised;

        /// <summary>The start of SuperController.LoadCo (prefix), or the first frame of a load when the hook is missing.</summary>
        public void OnLoadStart()
        {
            if (_raised) return;
            LoadPriority.Raise();
            _raised = true;
        }

        public void OnLoadEnd()
        {
            if (!_raised) return;
            LoadPriority.Release();
            _raised = false;
        }
    }

    /// <summary>The one owner of Unity's background loading priority: High while FasterLoad or PreloadAtomAssets wants it, and the value from
    /// before when the last of them lets go (each once saved the other's High as "before": it then stayed for the session).</summary>
    internal static class LoadPriority
    {
        private static int _users;
        private static ThreadPriority _before;

        public static void Raise()
        {
            if (_users++ > 0) return;
            _before = Application.backgroundLoadingPriority;
            Application.backgroundLoadingPriority = ThreadPriority.High;
        }

        public static void Release() { if (--_users == 0) Application.backgroundLoadingPriority = _before; }
    }
}
