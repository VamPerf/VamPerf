using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using MVR.FileManagement;
using MVR.FileManagementSecure;
using UnityEngine;
using UnityEngine.UI;
using VamPerf.PackageIndex;

namespace VamPerf.PluginTrust
{
    /// <summary>
    /// PluginTrust (v0.4, off by default): VaM asks "Allow load of plugins from addon X?" once per package, one panel each,
    /// while the scene loads. With PluginTrust the requests of a load are collected into ONE panel in VaM's own confirm area
    /// (world space: monitor and headset, clickable while the loading screen is up): Allow All / Deny All, each This Time or
    /// Always (Always = VaM's own per-package pluginsAlwaysEnabled / pluginsAlwaysDisabled, set by VaM's own callbacks), or
    /// Choose Per Package (VaM's own panel for each). Settings window: "Trust all my installed packages" (+ undo of those and
    /// their newer versions). AutoAcceptAllPlugins (OFF by default) allows every plugin once without asking. Plugin network access is never
    /// touched (VaM's own User Preference). Any error: VaM's own prompt as usual.
    /// </summary>
    [BepInPlugin(Guid, "VamPerf PluginTrust", "1.0.0")]
    public class PluginTrustPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.plugintrust";
        private const string Channel = "VamPerf.PluginTrust.Pending"; // int: packages waiting for an answer (SmartLoading shows it)
        private const string ListChannel = "VamPerf.PluginTrust.PendingList"; // string[]: the list to show now (at most TrustQueue.MaxShown packages)
        private const string TokenChannel = "VamPerf.PluginTrust.ListToken";  // int: that list's token
        private const string AnswerChannel = "VamPerf.PluginTrust.Answer";    // string: an answer from SmartLoading's overlay, "AllowOnce@<token>"

        private sealed class Req
        {
            public string Prompt, Uid;
            public UserActionCallback Confirm, AutoConfirm, ConfirmSticky, Deny, AutoDeny, DenySticky;
            public MVRPlugin Plugin; // the plugin that asks (null = not found: never counted as removed)
        }

        private static PluginTrustPlugin _inst;
        private static bool _bypass;
        private static MethodInfo _userConfirm;
        private static FieldInfo _activePanels, _askedBy, _managerPlugins;

        private readonly TrustQueue<Req> _queue = new TrustQueue<Req>();
        private readonly List<KeyValuePair<Req, TrustAction>> _deferred = new List<KeyValuePair<Req, TrustAction>>();
        private ConfigEntry<bool> _autoAccept, _trustAllFile, _dryRun;
        private UserConfirmPanel _panel;
        private Text _panelText;
        private AsyncFlag _flag;
        private Harmony _harmony;
        private bool _wasLoading;
        private string _autoLog = "";
        private float _loadAt;
        private readonly List<KeyValuePair<float, TrustAction>> _testAnswers = new List<KeyValuePair<float, TrustAction>>();
        private int _testNext;
        private string _recordFile;
        private bool _off;
        private int _panelToken = -1, _publishedToken = -1, _publishedCount = -1, _newLoadFrame = -1;
        private readonly ShownList _shownList = new ShownList();
        private string _carryLog = "";

        private VamPerf.Shared.ModuleStatus _status;
        private bool _statusOn;
        // end of start-up (after every Awake): running unless a failure was reported
        private void Start() { if (_statusOn && _status.State == VamPerf.Shared.ModuleStatus.Off) _status.Set(VamPerf.Shared.ModuleStatus.Running); }

        private void Awake()
        {
            _status = new VamPerf.Shared.ModuleStatus("PluginTrust", Info.Metadata.Version.ToString());
            if (!Config.Bind("General", "Enabled", false, "One plugin permission list per scene load instead of one prompt per package (off by default).").Value)
            {
                Logger.LogInfo("PluginTrust disabled in config.");
                _status.Set(VamPerf.Shared.ModuleStatus.Off, "Switched off in its settings.");
                return;
            }
            _statusOn = true;
            _autoAccept = Config.Bind("Behaviour", "AutoAcceptAllPlugins", false,
                "WARNING: allows every plugin of every scene and package to run WITHOUT ASKING (each time once; nothing is remembered). " +
                "Plugins are code: a plugin from an untrusted package can do anything your user account can. Only for packages you all trust. " +
                "Plugin network access is NOT affected (VaM's own 'Allow Plugins Network Access' user preference decides).");
            _queue.AutoAcceptAll = _autoAccept.Value;
            _autoAccept.SettingChanged += (s, e) => { _queue.AutoAcceptAll = _autoAccept.Value; if (_autoAccept.Value) Logger.LogWarning("PluginTrust: AutoAcceptAllPlugins switched ON: plugins will run without asking"); };
            Config.Bind("Packages", "Trust all my installed packages", "", new ConfigDescription(
                "Sets VaM's own 'plugins always enabled' preference on every installed package that has plugins and that you have not set to 'always deny'. " +
                "Only for packages you trust. The packages changed are recorded; 'Undo' sets those and newer versions of them back.", null,
                new ConfigurationManagerAttributes { CustomDrawer = DrawTrustButtons, HideDefaultButton = true }));
            _trustAllFile = Config.Bind("Packages", "TrustAllAtNextStart", false, "For editing this file without the settings window: true = do 'Trust all my installed packages' once at the next start (then false again).");
            _dryRun = Config.Bind("Test", "TrustAllDryRun", false, "Test only: 'Trust all' only logs which packages it would change.");
            foreach (var s in Config.Bind("Test", "AnswerSeconds", "", "Test only: seconds after a load starts at which the waiting list is answered automatically, e.g. 20:AllowOnce " +
                "(AllowOnce, DenyOnce or ToVaM; never an 'Always' answer). Leave empty for normal use.").Value.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int c = s.IndexOf(':'); TrustAction a; int tok;
                if (c > 0 && float.TryParse(s.Substring(0, c).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float t) && TrustQueue<Req>.TryParseAnswer(s.Substring(c + 1).Trim() + "@0", out a, out tok))
                {
                    if (TrustQueue<Req>.AllowedForTestHook(a)) _testAnswers.Add(new KeyValuePair<float, TrustAction>(t, a));
                    else Logger.LogWarning("PluginTrust: [Test] AnswerSeconds '" + s + "' refused: a test hook never answers 'Always'");
                }
            }
            if (_testAnswers.Count > 0) Logger.LogWarning("PluginTrust: TEST hook [Test] AnswerSeconds is set: plugin lists are answered automatically (" + _testAnswers.Count + " answer(s) per load)");
            _recordFile = Path.Combine(Path.Combine(Paths.BepInExRootPath, "VamPerf"), "plugintrust_trusted_all.txt");

            Compat.Check(Logger);
            var cb = typeof(UserActionCallback);
            _userConfirm = Compat.Find(Logger, typeof(FileManager), "UserConfirm", typeof(void), typeof(string), cb, cb, cb, cb, cb, cb);
            _activePanels = AccessTools.Field(typeof(FileManager), "activeUserConfirmPanels");
            _askedBy = AccessTools.Field(typeof(MVRPlugin), "userConfirmDenyCompleteCallback"); _managerPlugins = AccessTools.Field(typeof(MVRPluginManager), "plugins");
            if (_userConfirm == null || _activePanels == null) { Logger.LogWarning("PluginTrust: VaM's prompt method not found as expected: VaM's own prompts stay"); return; }
            _harmony = new Harmony(Guid);
            _harmony.Patch(_userConfirm, new HarmonyMethod(typeof(PluginTrustPlugin).GetMethod(nameof(UserConfirmPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
            // every scene load starts a new decision at VaM's LoadCo (also when isLoading never fell in between)
            var loadCo = Compat.Find(Logger, typeof(SuperController), "LoadCo", typeof(IEnumerator), typeof(bool), typeof(bool));
            if (loadCo != null) _harmony.Patch(loadCo, new HarmonyMethod(typeof(PluginTrustPlugin).GetMethod(nameof(LoadCoPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
            else Logger.LogWarning("PluginTrust: VaM's LoadCo not found: a load is noticed by its loading flag only");
            _inst = this;
            Logger.LogInfo("PluginTrust on: one list per scene load" + (_autoAccept.Value ? "; AutoAcceptAllPlugins is ON (plugins run without asking)" : ""));
        }

        // VaM's FileManager.UserConfirm: plugin prompts go to our list, everything else (and any error) to VaM
        private static bool UserConfirmPrefix(string prompt, UserActionCallback confirmCallback, UserActionCallback autoConfirmCallback, UserActionCallback confirmStickyCallback,
            UserActionCallback denyCallback, UserActionCallback autoDenyCallback, UserActionCallback denyStickyCallback)
        {
            if (_bypass || _inst == null || _inst._off || !_inst.isActiveAndEnabled) return true;
            Req req = null;
            try
            {
                string uid = TrustQueue<Req>.UidFromPrompt(prompt);
                if (uid == null) return true;
                req = new Req { Prompt = prompt, Uid = uid, Confirm = confirmCallback, AutoConfirm = autoConfirmCallback, ConfirmSticky = confirmStickyCallback, Deny = denyCallback, AutoDeny = autoDenyCallback, DenySticky = denyStickyCallback, Plugin = PluginOf(confirmCallback) };
                var a = _inst._queue.OnRequest(uid, req, Time.realtimeSinceStartup);
                if (a == TrustAction.Ask)
                {
                    // a request waits in our list only while our list can be shown; else VaM's own prompt
                    if (!_inst.EnsurePanel()) { _inst._queue.Withdraw(req); _inst.GoOff("no place for the list in VaM's confirm area"); return true; }
                    _inst.RefreshPanel();
                }
                else
                {
                    // never inside VaM's call: it iterates the set our answer modifies (MVRPlugin.UserConfirm)
                    _inst._deferred.Add(new KeyValuePair<Req, TrustAction>(req, a));
                    if (_inst._autoAccept.Value && a == TrustAction.AllowOnce) _inst._autoLog += (_inst._autoLog.Length > 0 ? ", " : "") + uid;
                    else _inst._carryLog += (_inst._carryLog.Length > 0 ? ", " : "") + uid + " " + a;
                }
                return false;
            }
            catch (Exception e)
            {
                if (req != null) { _inst._queue.Withdraw(req); _inst._deferred.RemoveAll(kv => kv.Key == req); }
                _inst.GoOff(e.Message);
                return true; // this request: VaM's own prompt
            }
        }

        // any failure of our list: off for the session, every waiting request to VaM's own panel (never answered twice)
        private void GoOff(string why)
        {
            if (_off) return;
            _off = true;
            Logger.LogWarning("PluginTrust: " + why + ": off for this session, VaM's own prompts instead");
            _status.Set(VamPerf.Shared.ModuleStatus.Failed, "Stopped for this session (" + why + "); VaM's own plugin prompts are back.");
            try { ClosePanel(); } catch (Exception) { }
            foreach (var kv in _queue.HandAllToVaM()) _deferred.Add(kv);
        }

        private void Update()
        {
            if (_inst != this) return;
            var sc = SuperController.singleton;
            bool loading = sc != null && sc.isLoading;
            if (loading && !_wasLoading) { if (_newLoadFrame != Time.frameCount) _queue.NewLoad(Time.realtimeSinceStartup); _loadAt = Time.realtimeSinceStartup; _testNext = 0; }
            if (!loading && _wasLoading) _queue.LoadEnded(); // no decision outlives its load
            _wasLoading = loading;
            if (_trustAllFile.Value && !loading && PackagesKnown()) { _trustAllFile.Value = false; TrustAll(); }
            // another scene was loaded while they waited: their plugins are gone, the questions too
            int gone = _queue.Pending.RemoveAll(p => Gone(p.Value));
            if (gone > 0) Logger.LogInfo("PluginTrust: " + gone + " waiting request(s) dropped: their plugins were removed");
            while (_testNext < _testAnswers.Count && Time.realtimeSinceStartup - _loadAt >= _testAnswers[_testNext].Key)
            {
                var a = _testAnswers[_testNext++].Value;
                Logger.LogInfo("PluginTrust test: answering the list with " + a + " (" + _queue.Pending.Count + " waiting)");
                if (_queue.Pending.Count > 0) { string[] sh; Decide(a, _queue.Publish(out sh)); }
                StartCoroutine(LogScriptsLater(5f));
            }
            if (_deferred.Count > 0)
            {
                var run = new List<KeyValuePair<Req, TrustAction>>(_deferred);
                _deferred.Clear();
                foreach (var kv in run) Apply(kv.Key, kv.Value);
            }
            if (_carryLog.Length > 0) { Logger.LogInfo("PluginTrust: answered from this load's earlier decision, no prompt: " + _carryLog); _carryLog = ""; }
            if (_autoLog.Length > 0) { Logger.LogWarning("PluginTrust: AutoAcceptAllPlugins is ON: allowed plugins from " + _autoLog + " without asking"); _autoLog = ""; }
            // the list to show (panel + SmartLoading's loading screen) and its token; an answer must name the token
            string[] shown; int token = _queue.Publish(out shown);
            int waiting = _queue.PendingPackages.Count;
            if (token != _publishedToken || waiting != _publishedCount)
            {
                _publishedToken = token; _publishedCount = waiting;
                AppDomain.CurrentDomain.SetData(ListChannel, shown);
                AppDomain.CurrentDomain.SetData(TokenChannel, token);
                AppDomain.CurrentDomain.SetData(Channel, waiting);
                if (waiting > 0 && _panel != null) RefreshPanel();
            }
            if (waiting == 0 && _panel != null) ClosePanel();
            if (_panel != null) _shownList.Show(_panelToken, Time.frameCount, Time.realtimeSinceStartup); // counts its time on screen
            // an answer given in SmartLoading's loading screen (its own process: clickable while VaM is frozen): "AllowOnce@<token>"
            var answer = AppDomain.CurrentDomain.GetData(AnswerChannel) as string;
            if (answer != null)
            {
                AppDomain.CurrentDomain.SetData(AnswerChannel, null);
                TrustAction a; int t;
                if (!TrustQueue<Req>.TryParseAnswer(answer, out a, out t)) Logger.LogWarning("PluginTrust: answer '" + answer + "' ignored (not an action with its list's token)");
                else if (_queue.Pending.Count > 0) { Logger.LogInfo("PluginTrust: answer from the loading screen: " + a + " for list " + t); Decide(a, t); }
            }
        }

        private static bool PackagesKnown()
        {
            if (FileManager.singleton == null) return false;
            try { var p = FileManager.GetPackages(); return p != null && p.Count > 0; } catch (Exception) { return false; }
        }

        // test: which plugin scripts run after an answer (proof that allowed plugins loaded)
        private IEnumerator LogScriptsLater(float s)
        {
            yield return new WaitForSecondsRealtime(s);
            var n = new Dictionary<string, int>();
            foreach (var m in FindObjectsOfType<MVRScript>()) { string k = m.GetType().FullName; n[k] = n.TryGetValue(k, out int c) ? c + 1 : 1; }
            var sb = new System.Text.StringBuilder();
            foreach (var kv in n) sb.Append(kv.Key).Append(" x").Append(kv.Value).Append("; ");
            Logger.LogInfo("PluginTrust test: plugin scripts running " + s + " s after the answer: " + (sb.Length > 0 ? sb.ToString() : "none"));
        }

        private static void LoadCoPrefix()
        {
            if (_inst == null || _inst._off) return;
            try { _inst._queue.NewLoad(Time.realtimeSinceStartup); _inst._newLoadFrame = Time.frameCount; }
            catch (Exception) { } // never into VaM's load
        }

        // a button of our panel: it answers the list that has been on screen long enough; a list that changed
        // under the pointer (a request arrived during a frozen frame) is not answered by that click
        private void Click(TrustAction a)
        {
            int token = _shownList.ForClick(Time.frameCount, Time.realtimeSinceStartup);
            if (token < 0) { Logger.LogInfo("PluginTrust: click ignored, the list had just changed: click again"); return; }
            if (token != _panelToken) Logger.LogInfo("PluginTrust: the list changed just before the click: the answer goes to the list that was on screen (list " + token + ")");
            Decide(a, token);
        }

        // the answer to the list with this token: only its packages (the rest keeps waiting and is shown next)
        private void Decide(TrustAction a, int token)
        {
            var done = _queue.Decide(a, token);
            Logger.LogInfo("PluginTrust: " + a + " for " + done.Count + " plugin request(s) of list " + token + (_queue.Pending.Count > 0 ? ", " + _queue.Pending.Count + " still waiting" : ""));
            _queue.Fits = TrustQueue<Req>.MaxShown; // the next list is measured anew
            if (_queue.Pending.Count == 0) ClosePanel(); else RefreshPanel();
            foreach (var kv in done) Apply(kv.Key, kv.Value);
        }

        // VaM's own callbacks: This Time / Always (VaM writes its per-package preference) / its own panel
        private void Apply(Req r, TrustAction a)
        {
            if (Gone(r)) { Logger.LogInfo("PluginTrust: no answer for " + r.Uid + ": its plugin was removed meanwhile"); return; }
            // VaM's "auto confirm same prompt" walks this set; a failure here must not stop the answer itself
            try { if (_activePanels.GetValue(FileManager.singleton) == null) _activePanels.SetValue(FileManager.singleton, new HashSet<UserConfirmPanel>()); }
            catch (Exception e) { Logger.LogWarning("PluginTrust: VaM's confirm set not ready: " + e.Message); }
            try
            {
                switch (a)
                {
                    case TrustAction.AllowOnce: r.Confirm?.Invoke(); break;
                    case TrustAction.AllowAlways: r.ConfirmSticky?.Invoke(); break;
                    case TrustAction.DenyOnce: r.Deny?.Invoke(); break;
                    case TrustAction.DenyAlways: r.DenySticky?.Invoke(); break;
                    case TrustAction.ToVaM:
                        _bypass = true;
                        try { _userConfirm.Invoke(FileManager.singleton, new object[] { r.Prompt, r.Confirm, r.AutoConfirm, r.ConfirmSticky, r.Deny, r.AutoDeny, r.DenySticky }); }
                        finally { _bypass = false; }
                        break;
                }
            }
            catch (Exception e) { Logger.LogWarning("PluginTrust: answering '" + r.Prompt + "' failed (VaM's callback may have run in part, not repeated): " + e); return; }
            if (a == TrustAction.AllowAlways || a == TrustAction.DenyAlways)
                try
                {
                    var vp = FileManager.GetPackage(r.Uid);
                    if (vp != null) Logger.LogInfo("PluginTrust: VaM's preference for " + r.Uid + " now: plugins always enabled " + vp.PluginsAlwaysEnabled + ", always disabled " + vp.PluginsAlwaysDisabled);
                }
                catch (Exception) { }
        }

        // VaM's callback is a closure of MVRPlugin.UserConfirm: its only field of that type is the plugin that asks
        private static MVRPlugin PluginOf(UserActionCallback c)
        {
            object t = c?.Target;
            if (t != null)
                foreach (var f in t.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    if (f.FieldType == typeof(MVRPlugin)) return (MVRPlugin)f.GetValue(t);
            return null;
        }

        // removed from its manager, or the manager's atom is gone: VaM's callback does not check that and would still start the
        // plugin (CoreControl and reused Persons keep their manager in the next scene). Anything unknown = not gone
        private static bool Gone(Req r)
        {
            if (r.Plugin == null || _askedBy == null || _managerPlugins == null) return false;
            var m = (_askedBy.GetValue(r.Plugin) as Delegate)?.Target as MVRPluginManager;
            if (ReferenceEquals(m, null)) return false;
            var l = _managerPlugins.GetValue(m) as List<MVRPlugin>;
            return m == null || l != null && !l.Contains(r.Plugin);
        }

        // ---- the list: VaM's own confirm panel (its look, its world-space confirm canvas, clickable), relabelled ----
        // false = our list cannot be shown (the request then goes to VaM's own prompt)
        private bool EnsurePanel()
        {
            if (_panel != null) return true;
            var fm = FileManager.singleton;
            if (fm == null || fm.userConfirmContainer == null || fm.userConfirmPrefab == null) return false;
            Transform tr = null;
            try
            {
                tr = Instantiate(fm.userConfirmPrefab);
                tr.name = "VamPerfPluginTrustPanel";
                tr.SetParent(fm.userConfirmContainer, false);
                tr.SetAsFirstSibling();
                _panel = tr.GetComponent<UserConfirmPanel>();
                if (_panel == null) { Destroy(tr.gameObject); Logger.LogWarning("PluginTrust: VaM's confirm prefab has no UserConfirmPanel"); return false; }
                {
                    _panel.signature = "VamPerf.PluginTrust";
                    // each button answers exactly the list on the panel (its token, set with the text)
                    _panel.SetConfirmCallback(() => Click(TrustAction.AllowOnce));
                    _panel.SetConfirmStickyCallback(() => Click(TrustAction.AllowAlways));
                    _panel.SetDenyCallback(() => Click(TrustAction.DenyOnce));
                    _panel.SetDenyStickyCallback(() => Click(TrustAction.DenyAlways));
                    Label(_panel.confirmButton, "Allow All This Time"); Label(_panel.confirmStickyButton, "Allow All Always");
                    Label(_panel.denyButton, "Deny All This Time"); Label(_panel.denyStickyButton, "Deny All Always");
                    if (_panel.denyButton != null)
                    {
                        // a fifth button at the right edge of VaM's panel (positioned next to the other buttons it
                        // overlapped them, VaM's button container lays its children out itself): VaM's own panel per package
                        var panelRt = (RectTransform)_panel.transform;
                        var b = Instantiate(_panel.denyButton.gameObject, panelRt, false).GetComponent<Button>();
                        var rt = (RectTransform)b.transform; var dr = (RectTransform)_panel.denyButton.transform;
                        rt.anchorMin = rt.anchorMax = new Vector2(1f, 0.5f); rt.pivot = new Vector2(1f, 0.5f);
                        rt.sizeDelta = new Vector2(dr.rect.width, dr.rect.height);
                        rt.anchoredPosition = new Vector2(-dr.rect.width * 0.25f, -dr.rect.height * 0.9f);
                        b.onClick.RemoveAllListeners();
                        // a listener wired in VaM's prefab (not by code) would still call the original deny button's target
                        for (int i = 0; i < b.onClick.GetPersistentEventCount(); i++) b.onClick.SetPersistentListenerState(i, UnityEngine.Events.UnityEventCallState.Off);
                        b.onClick.AddListener(() => Click(TrustAction.ToVaM));
                        var img = b.GetComponent<Image>(); var ci = _panel.confirmButton != null ? _panel.confirmButton.GetComponent<Image>() : null;
                        if (img != null && ci != null) img.color = ci.color;
                        Label(b, "Choose Each");
                    }
                    _panelText = _panel.promptText;
                    if (_panelText == null) throw new Exception("VaM's confirm panel has no prompt text");
                }
                if (_flag == null && SuperController.singleton != null)
                {
                    _flag = new AsyncFlag("PluginTrust");
                    SuperController.singleton.SetLoadingIconFlag(_flag);
                    SuperController.singleton.PauseAutoSimulation(_flag); // as VaM does while its own prompts wait
                }
                return true;
            }
            catch (Exception e)
            {
                Logger.LogWarning("PluginTrust: building the list panel failed: " + e.Message);
                if (tr != null) Destroy(tr.gameObject);
                _panel = null; _panelText = null;
                return false;
            }
        }

        // the panel shows exactly the list of the current token (the names that fit, at most TrustQueue.MaxShown; the rest comes next)
        private void RefreshPanel()
        {
            if (_panelText == null) return;
            string[] shown; int was = _panelToken, more; string list;
            for (; ; _queue.Fits = shown.Length - 1) // a name the panel would cut off goes to the next list: nobody allows what he cannot read
            {
                _panelToken = _queue.Publish(out shown);
                more = _queue.PendingPackages.Count - shown.Length;
                list = string.Join(", ", shown);
                _panelText.text = "This scene wants to run plugins from " + shown.Length + (shown.Length == 1 ? " package" : " packages") + ":\n" + list +
                    (more > 0 ? "\n(" + more + " more package(s) asked next)" : "") +
                    "\nOnly allow if you trust their source. 'Always' is remembered per package (VaM's own setting); 'Choose Each' asks per package.";
                if (shown.Length <= 1 || !TextCut(shown.Length)) break;
            }
            _shownList.Show(_panelToken, Time.frameCount, Time.realtimeSinceStartup);
            if (_panelToken != was) Logger.LogInfo("PluginTrust: waiting for an answer (list " + _panelToken + "): " + list + (more > 0 ? " (+" + more + " next)" : ""));
        }

        // whether VaM's panel cuts its text off (after layout; an unknown size = no)
        private bool TextCut(int names)
        {
            try
            {
                var area = _panel.transform.parent as RectTransform;
                if (area != null) LayoutRebuilder.ForceRebuildLayoutImmediate(area);
                float has = _panelText.rectTransform.rect.height, needs = _panelText.preferredHeight;
                if (has <= 1f || needs <= has + 1f) return false;
                Logger.LogInfo("PluginTrust: " + names + " package names need a text height of " + needs.ToString("0") + ", VaM's panel has " + has.ToString("0") + ": one fewer in this list");
                return true;
            }
            catch (Exception) { return false; } // measuring never stops an answer
        }

        private static void Label(Button b, string text)
        {
            if (b == null) return;
            var t = b.GetComponentInChildren<Text>(true);
            if (t != null) t.text = text;
        }

        private void ClosePanel()
        {
            if (_panel != null) Destroy(_panel.gameObject);
            _panel = null; _panelText = null;
            _shownList.Clear();
            if (_flag != null) { _flag.Raise(); _flag = null; }
        }

        // ---- "Trust all my installed packages" (+ undo of those and their newer versions) ----
        private void DrawTrustButtons(ConfigEntryBase entry)
        {
            // a second click within 6 s confirms (one click wrote VaM's preference for every installed package)
            // decided on Layout only: Layout and Repaint must draw the same controls (a GUILayout mismatch otherwise)
            if (Event.current.type == EventType.Layout) _trustArmed = Time.realtimeSinceStartup < _trustConfirmUntil;
            bool armed = _trustArmed;
            GUILayout.BeginVertical();
            GUILayout.BeginHorizontal();
            if (!armed && GUILayout.Button("Trust all my installed packages")) _trustConfirmUntil = Time.realtimeSinceStartup + 6f;
            if (armed && GUILayout.Button("Yes, trust all")) { _trustConfirmUntil = 0f; TrustAll(); }
            if (armed && GUILayout.Button("Cancel")) _trustConfirmUntil = 0f;
            if (!armed && GUILayout.Button("Undo")) UndoTrustAll();
            GUILayout.EndHorizontal();
            if (armed) GUILayout.Label("Every installed package will run its plugins without asking (Undo takes it back).");
            GUILayout.EndVertical();
        }
        private float _trustConfirmUntil; private bool _trustArmed;

        // the record of what "Trust all" changes is written (flushed) BEFORE anything changes; undo keeps the lines
        // it could not undo (a package not installed right now)
        private void TrustAll()
        {
            try
            {
                if (FileManager.singleton == null) return;
                var changed = new List<string>(); var before = new List<string>(); var targets = new List<VarPackage>(); int deniedKept = 0, already = 0;
                foreach (var vp in FileManager.GetPackages())
                {
                    if (vp == null || !vp.HasMatchingDirectories("Custom/Scripts")) continue; // VaM's own "has plugins" test
                    if (vp.PluginsAlwaysDisabled) { deniedKept++; continue; }                // the user's explicit "always deny" stays
                    if (vp.PluginsAlwaysEnabled) { already++; before.Add("=" + vp.Uid); continue; }
                    targets.Add(vp); changed.Add(vp.Uid);
                }
                if (!_dryRun.Value && changed.Count > 0)
                {
                    var lines = new List<string>(ReadRecord());
                    if (lines.Count == 0) lines.AddRange(before); // not on a second "Trust all": what the first one trusted would count as trusted before
                    foreach (var u in changed) if (!lines.Contains(u)) lines.Add(u);
                    WriteRecord(lines);
                    foreach (var vp in targets) vp.PluginsAlwaysEnabled = true;                // VaM writes its own prefs file
                }
                Logger.LogInfo("PluginTrust: trust all " + (_dryRun.Value ? "(DRY RUN, nothing changed) " : "") + "-> " + changed.Count + " package(s) now always enabled" +
                    (changed.Count > 0 ? " (" + string.Join(", ", changed.Count > 20 ? changed.GetRange(0, 20).ToArray() : changed.ToArray()) + (changed.Count > 20 ? ", ..." : "") + ")" : "") +
                    ", " + already + " already, " + deniedKept + " set to always deny kept");
            }
            catch (Exception e) { Logger.LogWarning("PluginTrust: trust all failed: " + e.Message); }
        }

        private void UndoTrustAll()
        {
            try
            {
                if (!File.Exists(_recordFile) || FileManager.singleton == null) { Logger.LogInfo("PluginTrust: nothing to undo"); return; }
                int n = 0; var kept = new List<string>(); var record = ReadRecord();
                foreach (var vp in FileManager.GetPackages())
                    if (vp != null && vp.PluginsAlwaysEnabled && TrustRecord.Undoes(record, vp.Uid)) { vp.PluginsAlwaysEnabled = false; n++; }
                foreach (var line in record) if (line[0] != '=' && FileManager.GetPackage(line) == null) kept.Add(line); // not installed now: undone when it is back
                if (kept.Count > 0) { var lines = new List<string>(kept); foreach (var line in record) if (line[0] == '=') lines.Add(line); WriteRecord(lines); }
                else File.Delete(_recordFile);
                Logger.LogInfo("PluginTrust: undo trust all -> " + n + " package(s) back to asking" + (kept.Count > 0 ? ", " + kept.Count + " not installed now (kept in the record: " + string.Join(", ", kept.ToArray()) + ")" : ""));
            }
            catch (Exception e) { Logger.LogWarning("PluginTrust: undo trust all failed: " + e.Message); }
        }

        private string[] ReadRecord()
        {
            if (!File.Exists(_recordFile)) return new string[0];
            var l = new List<string>();
            foreach (var line in File.ReadAllLines(_recordFile)) { string u = line.Trim().Trim('\0'); if (u.Length > 0) l.Add(u); }
            return l.ToArray();
        }

        // tmp + flush to the disk + replace (a power cut mid-write: a half-written record must not replace a good one)
        private void WriteRecord(List<string> lines)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_recordFile));
            string tmp = _recordFile + ".tmp";
            var bytes = System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines.ToArray()) + "\n");
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length); fs.Flush();
                FlushFileBuffers(fs.Handle); // the raw handle: never FileStream.SafeFileHandle on VaM's old Mono
            }
            if (File.Exists(_recordFile)) { File.Replace(tmp, _recordFile, _recordFile + ".bak"); try { File.Delete(_recordFile + ".bak"); } catch (Exception) { } }
            else File.Move(tmp, _recordFile);
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FlushFileBuffers(IntPtr handle);

        private void OnDestroy()
        {
            if (_inst == this) _inst = null;
            try { ClosePanel(); } catch (Exception) { }
            // answers not yet given to VaM, then requests still waiting to VaM's own panels (never silently dropped)
            var run = new List<KeyValuePair<Req, TrustAction>>(_deferred); _deferred.Clear();
            run.AddRange(_queue.HandAllToVaM());
            foreach (var kv in run) Apply(kv.Key, kv.Value);
            if (_harmony != null) _harmony.UnpatchSelf();
            AppDomain.CurrentDomain.SetData(Channel, null); AppDomain.CurrentDomain.SetData(ListChannel, null); AppDomain.CurrentDomain.SetData(TokenChannel, null);
        }
    }

    /// <summary>Read by the BepInEx Configuration Manager (F10) by name, if it is installed; our own class, no reference.</summary>
    internal sealed class ConfigurationManagerAttributes
    {
        public Action<ConfigEntryBase> CustomDrawer;
        public bool? HideDefaultButton;
    }
}
