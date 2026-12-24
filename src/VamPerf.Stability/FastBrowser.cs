using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using MVR.FileManagement;
using UnityEngine;
using uFileBrowser;
using VamPerf.PackageIndex;

namespace VamPerf.Stability
{
    /// <summary>
    /// Faster file browser (scene browser and every other uFileBrowser list). VaM (1.22.0.13, FileBrowser.UpdateFileList)
    /// builds one button object for EVERY file of a list whenever the list changes (folder, shortcut, "all scenes"), and
    /// then shows one page of them (500 by default). Here only the buttons of the page that is shown are built:
    /// - CreateFileButton hands out one shared, switched-off stand-in per list instead of a real button;
    /// - before VaM lays a page out (SyncDisplayed) the entries of that page get their real button, made by VaM's own
    ///   CreateFileButton with the same arguments VaM uses. Which entries are on the page is decided by the same tests as
    ///   VaM's (hidden / favourites / templates / search / page).
    /// VaM's own code does the rest unchanged (it also destroys the stand-in with the list). Any exception switches this
    /// part off for the session: VaM then builds every button itself again from the next list on.
    /// </summary>
    internal static class FastBrowser
    {
        private sealed class State { public int Gen, StandInGen = -1, Cursor; public FileButton StandIn; public FileBrowser Fb; public List<FileBrowser.FileAndDirInfo> Pending; }
        private static readonly Dictionary<FileBrowser, State> States = new Dictionary<FileBrowser, State>();
        private static ManualLogSource _log;
        private static bool _on, _bypass, _checked, _looked;
        private static string _id;
        private static MethodInfo[] _patched;
        private static MethodInfo _create;
        private static FieldInfo _sorted, _page, _limit, _showHidden, _onlyFav, _onlyTpl, _search, _dirty;
        private static bool _repair;
        public static int Real, StandIns; // counters for the log

        public static bool Apply(Harmony harmony, ManualLogSource log)
        {
            _log = log;
            Type t = typeof(FileBrowser);
            const BindingFlags f = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            _create = Compat.Find(log, t, "CreateFileButton", typeof(FileButton), typeof(string), typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool));
            MethodInfo update = Compat.Find(log, t, "UpdateFileList", typeof(void));
            MethodInfo sync = Compat.Find(log, t, "SyncDisplayed", typeof(void));
            _sorted = t.GetField("sortedFilesAndDirs", f); _page = t.GetField("_page", f); _limit = t.GetField("_limitXMultiple", f);
            _showHidden = t.GetField("_showHidden", f); _onlyFav = t.GetField("_onlyFavorites", f); _onlyTpl = t.GetField("_onlyTemplates", f); _search = t.GetField("searchLower", f);
            if (_create == null || update == null || sync == null || _sorted == null || _page == null || _limit == null || _showHidden == null || _onlyFav == null || _onlyTpl == null || _search == null
                || _sorted.FieldType != typeof(List<FileBrowser.FileAndDirInfo>))
            {
                log.LogWarning("fast browser: VaM's file browser is not as expected: part off");
                return false;
            }
            Type me = typeof(FastBrowser);
            const BindingFlags s = BindingFlags.Static | BindingFlags.NonPublic;
            _dirty = t.GetField("cacheDirty", f);
            _id = harmony.Id; _patched = new[] { update, _create, sync };
            harmony.Patch(update, new HarmonyMethod(me.GetMethod(nameof(UpdatePrefix), s)));
            harmony.Patch(_create, new HarmonyMethod(me.GetMethod(nameof(CreatePrefix), s)));
            harmony.Patch(sync, new HarmonyMethod(me.GetMethod(nameof(SyncPrefix), s)));
            _on = true;
            return true;
        }

        private static string OtherOwner()
        {
            foreach (MethodInfo m in _patched)
            {
                var info = Harmony.GetPatchInfo(m);
                if (info == null) continue;
                foreach (string o in info.Owners) if (o != _id && !o.StartsWith("dev.vamperf.", StringComparison.Ordinal)) return o; // our own modules only time these methods
            }
            return null;
        }

        // another plugin that changes the same methods (a file-browser speed-up of its own) wins
        private static bool StandsDown()
        {
            string other = OtherOwner();
            if (other == null) return false;
            _on = false;
            _log.LogWarning("fast browser: '" + other + "' already changes VaM's file browser: this part stays off");
            StabilityPlugin.Report("FastBrowser", VamPerf.Shared.ModuleStatus.StoodDown, "'" + other + "' already changes VaM's file browser: left to it.");
            return true;
        }

        private static State Of(FileBrowser fb)
        {
            State st;
            if (!States.TryGetValue(fb, out st)) States[fb] = st = new State { Fb = fb };
            return st;
        }

        private static void Fail(Exception e)
        {
            _on = false;
            _repair = true; // lists that still hold stand-ins are rebuilt by VaM itself in the next frame (Tick)
            _log.LogError("fast browser stopped for this session (VaM builds every button itself again): " + e);
            StabilityPlugin.Report("FastBrowser", VamPerf.Shared.ModuleStatus.Failed, "Stopped for this session after an error; VaM builds its lists itself.");
        }

        // After a failure: every list that was built with stand-ins is built again by VaM's own UpdateFileList, now with the
        // part off, so no entry keeps a stand-in for a button.
        private static void Repair()
        {
            _repair = false;
            var all = new List<State>(States.Values);
            States.Clear();
            foreach (State st in all)
            {
                if (st.Fb == null || st.StandIn == null) continue;
                try
                {
                    if (_dirty != null) _dirty.SetValue(st.Fb, true);
                    _patched[0].Invoke(st.Fb, null);
                }
                catch (Exception e) { _log.LogWarning("fast browser: a list could not be rebuilt (it is rebuilt when its folder is opened again): " + (e.InnerException ?? e).Message); }
            }
        }

        // a new list may be built in this call: its entries get a new stand-in
        private static void UpdatePrefix(FileBrowser __instance)
        {
            if (!_on) return;
            try
            {
                if (!_checked) { _checked = true; if (StandsDown()) return; } // again at the first list: a plugin may have set its patches late
                Of(__instance).Gen++;
            }
            catch (Exception e) { Fail(e); }
        }

        private static bool CreatePrefix(FileBrowser __instance, ref FileButton __result)
        {
            if (!_on || _bypass) return true;
            try
            {
                State st = Of(__instance);
                if (st.StandInGen != st.Gen || st.StandIn == null)
                {
                    var go = new GameObject("VamPerfFileButtonStandIn", typeof(RectTransform));
                    go.SetActive(false);
                    st.StandIn = go.AddComponent<FileButton>();
                    st.StandInGen = st.Gen;
                }
                StandIns++;
                __result = st.StandIn;
                return false;
            }
            catch (Exception e) { Fail(e); return true; }
        }

        // the entries of the page that is about to be laid out get their real buttons
        private static void SyncPrefix(FileBrowser __instance)
        {
            if (!_on) return;
            try
            {
                FileBrowser fb = __instance;
                State st = Of(fb);
                if (st.StandIn == null) return;
                if (TestFailAtSync > 0 && ++_syncs == TestFailAtSync) throw new Exception("test failure (Test.BrowserFailAtSync)");
                var list = _sorted.GetValue(fb) as List<FileBrowser.FileAndDirInfo>;
                if (list == null) return;
                int page = (int)_page.GetValue(fb), per = (int)_limit.GetValue(fb);
                bool showHidden = (bool)_showHidden.GetValue(fb), onlyFav = (bool)_onlyFav.GetValue(fb), onlyTpl = (bool)_onlyTpl.GetValue(fb);
                string search = _search.GetValue(fb) as string;
                bool searching = !string.IsNullOrEmpty(search);
                int first = (page - 1) * per + 1, last = page * per, n = 0;
                foreach (FileBrowser.FileAndDirInfo info in list)
                {
                    if (info.button == null) continue;
                    FileEntry fe = info.FileEntry;
                    DirectoryEntry de = info.DirectoryEntry;
                    if (fe != null)
                    {
                        if (!showHidden && fe.IsHidden()) continue;
                        if (onlyFav && !info.isFavorite) continue;
                        if (onlyTpl && !info.isTemplate) continue;
                        if (searching && !fe.UidLowerInvariant.Contains(search))
                        {
                            var v = fe as VarFileEntry;
                            if (v == null || !v.Package.UidLowerInvariant.Contains(search)) continue;
                        }
                    }
                    else if (de != null)
                    {
                        if (!showHidden && de.IsHidden()) continue;
                        if (searching && !de.UidLowerInvariant.Contains(search))
                        {
                            var v = de as VarDirectoryEntry;
                            if (v == null || !v.Package.UidLowerInvariant.Contains(search)) continue;
                        }
                    }
                    n++;
                    if (n < first) continue;
                    if (n > last) break;
                    if (!ReferenceEquals(info.button, st.StandIn)) continue; // has its real button already
                    Realize(fb, info);
                }
                // the rest of the list gets its buttons a few per frame while the browser is open (Tick)
                st.Fb = fb; st.Pending = list; st.Cursor = 0;
            }
            catch (Exception e) { Fail(e.InnerException ?? e); }
        }

        private static void Realize(FileBrowser fb, FileBrowser.FileAndDirInfo info)
        {
            bool file = info.FileEntry != null;
            FileButton real;
            _bypass = true;
            try
            {
                // the arguments of VaM's own two calls in UpdateFileList (files / folders)
                real = (FileButton)_create.Invoke(fb, new object[] { info.Name, info.FullName, !file, info.isWriteable, info.isHidden, info.isHiddenModifiable,
                    file && info.isFavorite, file && info.isTemplate, file && info.isTemplateModifiable });
            }
            finally { _bypass = false; }
            real.gameObject.SetActive(false);
            if (fb.manageContentTransform) real.transform.SetParent(fb.fileContent, false);
            info.button = real;
            Real++;
        }

        private static readonly System.Diagnostics.Stopwatch Budget = new System.Diagnostics.Stopwatch();

        /// <summary>
        /// Every frame: while a browser is open, the entries that still have the stand-in get their real buttons, as many
        /// as fit into BudgetMs. After that the list is exactly what VaM would have built at once (paging and searching
        /// find every button ready); the cost is spread over frames instead of one long pause.
        /// </summary>
        public static void Tick()
        {
            if (_repair) { try { Repair(); } catch (Exception e) { _log.LogWarning("fast browser: " + e.Message); } return; }
            // the first frame VaM runs, every plugin is loaded: the status file is right also when no browser is ever opened
            if (_on && !_looked) { _looked = true; try { if (StandsDown()) return; } catch (Exception e) { Fail(e); return; } }
            if (!_on || States.Count == 0) return;
            try
            {
                Budget.Reset(); Budget.Start();
                foreach (State st in States.Values)
                {
                    if (st.Pending == null) continue;
                    if (st.Fb == null || st.StandIn == null) { st.Pending = null; continue; }
                    if (st.Fb.IsHidden()) continue;
                    var list = st.Pending;
                    while (st.Cursor < list.Count)
                    {
                        FileBrowser.FileAndDirInfo info = list[st.Cursor];
                        if (info.button == null) { st.Pending = null; break; }  // that list is gone (VaM built a new one)
                        if (ReferenceEquals(info.button, st.StandIn))
                        {
                            if (BudgetMs <= 0f || Budget.Elapsed.TotalMilliseconds >= BudgetMs) return;
                            Realize(st.Fb, info);
                        }
                        st.Cursor++;
                    }
                    if (st.Pending != null && st.Cursor >= list.Count) st.Pending = null;
                }
            }
            catch (Exception e) { Fail(e.InnerException ?? e); }
        }

        public static float BudgetMs = 3f;
        public static int TestFailAtSync = -1;
        private static int _syncs;
    }
}
