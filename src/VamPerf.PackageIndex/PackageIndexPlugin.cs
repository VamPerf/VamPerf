using BepInEx;
using HarmonyLib;

namespace VamPerf.PackageIndex
{
    /// <summary>
    /// Per-Person work that walks every installed package (clothing/hair lists, morph import, FileExists) is computed
    /// once per package-index change and reused. Data only, never shared GameObjects. Off by default until verified.
    /// </summary>
    [BepInPlugin(Guid, "VamPerf PackageIndex", "1.0.0")]
    public class PackageIndexPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.packageindex";

        private void Awake()
        {
            if (!Config.Bind("General", "Enabled", false, "Turn PackageIndex on/off (off until verified).").Value)
            {
                Logger.LogInfo("PackageIndex disabled in config.");
                return;
            }
            bool findCache = Config.Bind("Parts", "VarFileSearchCache", true,
                "Remember FileManager.FindVarFilesRegex results (clothing/hair lists, scene browser) until the package index changes.").Value;
            bool dirCache = Config.Bind("Parts", "VarFolderFilesCache", true,
                "Remember package-folder file lists (morph import) until the package index changes.").Value;
            bool existsCache = Config.Bind("Parts", "FileExistsCache", true,
                "Remember FileExists answers during a scene load (.fav/.hide checks per morph and item).").Value;
            _prefsMemo = Config.Bind("Parts", "UserPrefsPathMemo", false,
                "Remember each clothing/hair item's user-prefs path (2 regexes per item per Person). Off until verified.").Value;
            _morphShare = Config.Bind("Parts", "MorphMetaShare", false,
                "Parse each morph's metadata once and copy it to the next Person's morph (data only). Off until verified.").Value;
            _anatomy = Config.Bind("Parts", "SyncAnatomyOnce", false,
                "While VaM resets a Person's clothing or hair it checks the anatomy once per installed item (about 1 s per Person with many packages): do that check once per reset instead. Off until checked.").Value;
            bool verify = Config.Bind("Debug", "Verify", false,
                "On every cache hit also run VaM's own code and log any difference. Slower; for testing only.").Value;

            Compat.Check(Logger);
            var harmony = new Harmony(Guid);
            if (findCache || dirCache) VarFindCache.Apply(harmony, Logger, findCache, dirCache, verify);
            if (existsCache) FileExistsCache.Apply(harmony, Logger, verify);
            if (_prefsMemo) UserPrefsPathMemo.Apply(harmony, Logger, verify);
            if (_morphShare) MorphMetaShare.Apply(harmony, Logger, verify);
            if (_anatomy) AnatomyOnce.Apply(harmony, Logger, verify);
        }

        private bool _prefsMemo, _morphShare, _anatomy, _wasLoading;

        // Stats when a scene load ends (BepInEx can lose the last log lines at quit).
        private void Update()
        {
            var sc = SuperController.singleton;
            bool loading = sc != null && sc.isLoading;
            if (_wasLoading && !loading)
            {
                if (_prefsMemo) Logger.LogInfo(UserPrefsPathMemo.Stats());
                if (_morphShare) Logger.LogInfo(MorphMetaShare.Stats());
                if (_anatomy) { Logger.LogInfo(AnatomyOnce.Stats()); AnatomyOnce.Prune(); }
            }
            _wasLoading = loading;
        }
    }
}
