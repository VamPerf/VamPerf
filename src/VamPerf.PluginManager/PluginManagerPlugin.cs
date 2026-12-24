using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using MeshVR;
using SimpleJSON;
using UnityEngine;
using VamPerf.PackageIndex;
using VamPerf.Shared;

namespace VamPerf.PluginManager
{
    /// <summary>
    /// PluginManager (v0.5, off by default). In the settings window (F10 / F1, BepInEx Configuration Manager):
    /// - every plugin of the scene per atom, with its cost (ms per frame of its own Update / FixedUpdate / LateUpdate);
    /// - Pause: its Update / FixedUpdate / LateUpdate are skipped (Harmony prefix), the plugin and its settings stay (also for
    ///   plugins whose own on/off does nothing); its coroutines and UI callbacks still run;
    /// - kits = VaM's OWN plugin presets (Custom/Atom/Person/Plugins/*.vap): save the selected Person's plugins as a kit (VaM
    ///   stores it), add a kit to the selected Person or to every Person (VaM's merge load: existing plugins stay);
    /// - auto-apply rules at every scene load ("female = Kit", "first male = Embody", "all = Kit");
    /// - copy / paste a Person's plugin setup to another Person (in this session; VaM's merge load from a temporary preset);
    /// - installed plugins: search, favourites, newest version, duplicates; known clashes are listed at the top.
    /// Any error: that action is skipped and logged; a failing timing hook leaves the plugin untimed.
    /// </summary>
    [BepInPlugin(Guid, "VamPerf PluginManager", "1.0.0")]
    public partial class PluginManagerPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.pluginmanager";
        private sealed class Stat { public string Atom, Name; public long Ticks; public bool Paused; public double Ms; }
        private static readonly Dictionary<MVRScript, Stat> _stats = new Dictionary<MVRScript, Stat>();
        private static readonly HashSet<Type> _patched = new HashSet<Type>();
        private static readonly HashSet<MethodInfo> _patchedMethods = new HashSet<MethodInfo>();
        private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;
        private static FieldInfo _pmField, _pluginsField; // PresetManagerControl.pm, MVRPluginManager.plugins (protected in VaM)
        private Harmony _harmony;
        private ConfigEntry<string> _rules, _physics, _favourites;
        private ConfigEntry<bool> _useNewest;
        private float _nextScan;
        private int _frames;
        private bool _wasLoading = true;
        private List<string> _clashes = new List<string>();
        private List<CatalogEntry> _catalog;
        private string _search = "", _kitName = "", _status = "";
        private Vector2 _scroll;
        private string _clipboard; // a copied plugin setup: path of a temporary VaM preset

        private VamPerf.Shared.ModuleStatus _modStatus;
        private bool _statusOn;
        // end of start-up (after every Awake): running unless a failure was reported
        private void Start() { if (_statusOn && _modStatus.State == VamPerf.Shared.ModuleStatus.Off) _modStatus.Set(VamPerf.Shared.ModuleStatus.Running); }

        private void Awake()
        {
            _modStatus = new VamPerf.Shared.ModuleStatus("PluginManager", Info.Metadata.Version.ToString());
            if (!Config.Bind("General", "Enabled", false, "Plugin manager in the settings window (off by default): the scene's plugins with their cost, pause, kits, rules, search.").Value)
            { Logger.LogInfo("PluginManager disabled in config."); _modStatus.Set(VamPerf.Shared.ModuleStatus.Off, "Switched off in its settings."); return; }
            _statusOn = true;
            Config.Bind("Scene", "Plugins in this scene", "", new ConfigDescription("Every plugin per atom with its cost (ms per frame); Pause skips its per-frame code, nothing is removed.", null,
                new ConfigurationManagerAttributes { CustomDrawer = DrawScene, HideDefaultButton = true, Order = 3 }));
            Config.Bind("Kits", "Kits", "", new ConfigDescription("Kits are VaM's own plugin presets (Custom/Atom/Person/Plugins). Save the selected Person's plugins, add a kit to the selected Person or to every Person, copy / paste a setup.", null,
                new ConfigurationManagerAttributes { CustomDrawer = DrawKits, HideDefaultButton = true, Order = 2 }));
            _useNewest = Config.Bind("Kits", "UseNewestVersion", true, "A kit you save points its plugins at the newest installed version of each package (VaM's own '.latest'), so it never loads an old copy. Off = the versions the Person used.");
            _rules = Config.Bind("Kits", "AutoApplyRules", "", "At every scene load, one per line or ';': 'female = KitName', 'first male = KitName', 'all = KitName' (KitName = a preset in Custom/Atom/Person/Plugins, without .vap). Empty = none.");
            Config.Bind("Installed", "Installed plugins", "", new ConfigDescription("Search the installed plugins (packages and Custom/Scripts); * = favourite; newest version and duplicates shown.", null,
                new ConfigurationManagerAttributes { CustomDrawer = DrawInstalled, HideDefaultButton = true, Order = 1 }));
            _favourites = Config.Bind("Installed", "Favourites", "", "Favourite plugins (keys, '|' between them); set with the * buttons.");
            _physics = Config.Bind("Clashes", "PhysicsPlugins", "TittyMagic,Naturalis", "Name parts of plugins that drive the same physics: two of them on one Person are flagged.");
            foreach (var s in Config.Bind("Test", "Steps", "", "Test only: actions at seconds after a load, ';' between: 20:list, 22:pause Person plugin#0, 26:resume Person plugin#0, 28:savekit Person KitName, 32:addkit Person#2 KitName (or 'all'), 36:copy Person, 38:paste Person#2, 40:rules, 42:catalog.").Value.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int c = s.IndexOf(':');
                if (c > 0 && float.TryParse(s.Substring(0, c).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float tt)) _steps.Add(new KeyValuePair<float, string>(tt, s.Substring(c + 1).Trim()));
            }
            Compat.Check(Logger);
            _pmField = AccessTools.Field(typeof(PresetManagerControl), "pm");
            _pluginsField = AccessTools.Field(typeof(MVRPluginManager), "plugins");
            if (_pluginsField == null || _pluginsField.FieldType != typeof(List<MVRPlugin>)) { _pluginsField = null; Logger.LogWarning("PluginManager: VaM's plugin lists not readable on this build: no plugin list or cost, kits add every plugin (also ones a Person already runs), no version clash check"); }
            _harmony = new Harmony(Guid);
            ReadScanRequest();
            StudioInit();
            Logger.LogInfo("PluginManager on (settings window): " + (_rules.Value.Trim().Length > 0 ? "auto-apply rules set" : "no auto-apply rules"));
        }

        private void Update()
        {
            if (_harmony == null) return;
            var sc = SuperController.singleton;
            if (sc == null) return;
            if (sc.isLoading)
            {
                _wasLoading = _sawLoading = true;
                if (_waiting.Count > 0) { Logger.LogInfo("PluginManager: a scene load started: " + _waiting.Count + " setting(s) for plugins that never ran dropped"); _waiting.Clear(); }
                return;
            }
            float now = Time.realtimeSinceStartup;
            if (_wasLoading) { _wasLoading = false; _sharedPms = AtomScripts.SceneAndSession(); _nextScan = now + 1f; ApplyRulesLater(now + 2f); _loadedAt = now; _stepNext = 0; ParamsAfterLoad(now); StudioAfterLoad(); }
            ParamsTick(now);
            _waiting.Tick(now);
            StudioTick(now);
            if (_rulesAt > 0f && now >= _rulesAt) { _rulesAt = -1f; ApplyRules(); }
            while (_stepNext < _steps.Count && now - _loadedAt >= _steps[_stepNext].Key) TestStep(_steps[_stepNext++].Value);
            _frames++;
            HookSome(now);
            if (now >= _nextScan) { _nextScan = now + 2f; Scan(now); }
        }

        private List<MVRPluginManager> _sharedPms = new List<MVRPluginManager>(); // scene + session managers, looked up again after a load

        // ---- timing + pause: the plugin's own per-frame methods ----
        private void Scan(float now)
        {
            var byAtom = new Dictionary<string, List<string>>();
            var managers = AtomScripts.Managers(_sharedPms); // not a search over every object: that is a hitch every 2 s
            foreach (var s in AtomScripts.Running(managers))
            {
                if (s == null) continue;
                if (!_patched.Contains(s.GetType())) _unhooked = true;
                var st = StatOf(s);
                List<string> l;
                if (!byAtom.TryGetValue(st.Atom, out l)) byAtom[st.Atom] = l = new List<string>();
                l.Add(s.storeId ?? s.GetType().FullName);
            }
            // ms per frame over the last window
            float span = Math.Max(1, _frames);
            foreach (var kv in _stats) { kv.Value.Ms = kv.Value.Ticks * TickMs / span; kv.Value.Ticks = 0; }
            _frames = 0;
            var dead = new List<MVRScript>(); foreach (var k in _stats.Keys) if (k == null) dead.Add(k);
            foreach (var k in dead) _stats.Remove(k);
            var physics = new List<string>(); foreach (var p in _physics.Value.Split(',')) if (p.Trim().Length > 0) physics.Add(p.Trim());
            var c = Clashes.Check(byAtom, physics);
            c.AddRange(Clashes.Versions(PluginUrlsByAtom(managers)));
            if (string.Join("|", c.ToArray()) != string.Join("|", _clashes.ToArray())) foreach (var w in c) Logger.LogWarning("PluginManager: " + w);
            _clashes = c;
        }

        // Hooks cost ~1.4 ms per method and every load brings new plugin types: only while someone looks at the list, and a second
        // method in one frame only if the first took under 1 ms (all at once froze a plugin-heavy scene after its load)
        private float _panelAt = -10f;
        private bool _unhooked;
        private void HookSome(float now)
        {
            if (!_unhooked || (now - _panelAt > 1f && _steps.Count == 0)) return;
            long until = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 1000;
            foreach (var s in _stats.Keys) if (s != null && !Hook(s.GetType(), until)) return;
            _unhooked = false;
            foreach (var st in _stats.Values) st.Ticks = 0; // the costs count from here: on the list in half a second
            _frames = 0; _nextScan = now + 0.5f;
        }

        // the plugin type's own per-frame methods; false = no time left in this frame
        private bool Hook(Type type, long until)
        {
            if (_patched.Contains(type)) return true;
            foreach (string name in new[] { "Update", "FixedUpdate", "LateUpdate" })
            {
                // the most derived one in the plugin's own class chain (a plugin whose per-frame code sits in a base
                // class showed 0.000 ms and "paused" while it kept running); VaM's MVRScript itself is never patched
                MethodInfo m = null;
                for (var t = type; t != null && t != typeof(MVRScript) && m == null; t = t.BaseType)
                    m = t.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (m == null || _patchedMethods.Contains(m)) continue; // a base method shared by several plugins: patched once
                if (Stopwatch.GetTimestamp() >= until) return false;
                _patchedMethods.Add(m);
                try
                {
                    _harmony.Patch(m, new HarmonyMethod(typeof(PluginManagerPlugin).GetMethod(nameof(Pre), BindingFlags.Static | BindingFlags.NonPublic)),
                        finalizer: new HarmonyMethod(typeof(PluginManagerPlugin).GetMethod(nameof(Fin), BindingFlags.Static | BindingFlags.NonPublic)));
                }
                catch (Exception e) { Logger.LogWarning("PluginManager: cannot time " + type.FullName + "." + name + ": " + e.Message); }
            }
            _patched.Add(type);
            return true;
        }

        private void SetPaused(MVRScript s, Stat st, bool on)
        {
            if (on) Hook(s.GetType(), long.MaxValue); // a pause works at once
            st.Paused = on;
            Logger.LogInfo("PluginManager: " + st.Name + " on " + st.Atom + (on ? " paused" : " running again"));
        }

        // the plugin urls each atom's plugin managers hold (session plugins: "(session)")
        private static Dictionary<string, List<string>> PluginUrlsByAtom(List<MVRPluginManager> managers)
        {
            var d = new Dictionary<string, List<string>>();
            if (_pluginsField == null) return d;
            foreach (var pm in managers)
            {
                if (!pm.gameObject.activeInHierarchy) continue;
                string atom = pm.containingAtom != null ? pm.containingAtom.uid : "(session)";
                List<string> l;
                if (!d.TryGetValue(atom, out l)) d[atom] = l = new List<string>();
                l.AddRange(Urls(pm));
            }
            return d;
        }

        private static List<string> Urls(MVRPluginManager pm)
        {
            var l = new List<string>();
            var plugins = pm != null && _pluginsField != null ? _pluginsField.GetValue(pm) as List<MVRPlugin> : null;
            if (plugins != null)
                foreach (var p in plugins)
                    if (p != null && p.pluginURLJSON != null && !string.IsNullOrEmpty(p.pluginURLJSON.val)) l.Add(p.pluginURLJSON.val);
            return l;
        }

        private static List<string> AtomPluginUrls(Atom atom)
        {
            var l = new List<string>();
            if (atom != null) foreach (var pm in atom.GetComponentsInChildren<MVRPluginManager>(true)) if (pm.containingAtom == atom) l.AddRange(Urls(pm));
            return l;
        }

        private static Stat StatOf(MVRScript s)
        {
            Stat st;
            if (!_stats.TryGetValue(s, out st))
            {
                var atom = s.containingAtom;
                _stats[s] = st = new Stat { Atom = atom != null ? atom.uid : "(session)", Name = s.storeId ?? s.GetType().Name };
            }
            return st;
        }

        private static bool Pre(MVRScript __instance, out long __state)
        {
            Stat st;
            if (__instance != null && _stats.TryGetValue(__instance, out st) && st.Paused) { __state = -1; return false; } // paused: skipped
            __state = Stopwatch.GetTimestamp();
            return true;
        }

        private static Exception Fin(MVRScript __instance, long __state, Exception __exception)
        {
            Stat st;
            if (__state >= 0 && __instance != null && _stats.TryGetValue(__instance, out st)) st.Ticks += Stopwatch.GetTimestamp() - __state;
            return __exception;
        }

        // ---- kits: VaM's own plugin presets ----
        // a Person's plugin presets ("Plugins" folder); for CoreControl (the scene's plugins) the preset manager whose store
        // folder is a plugin-preset folder (Custom/PluginPresets: found at runtime, see SurveyPresets)
        private static PresetManagerControl PluginPresets(Atom atom)
        {
            if (atom == null || atom.presetManagerControls == null || _pmField == null) return null;
            foreach (var c in atom.presetManagerControls)
            {
                var pm = c != null ? _pmField.GetValue(c) as PresetManager : null;
                if (pm == null) continue;
                if (pm.storeFolderName == "Plugins") return c;
                string path = "";
                try { path = pm.GetStoreFolderPath(false) ?? ""; } catch (Exception) { }
                if (path.Replace('\\', '/').IndexOf("PluginPresets", StringComparison.OrdinalIgnoreCase) >= 0) return c;
            }
            return null;
        }

        private static string StoreFolder(PresetManagerControl c)
        {
            var pm = c != null && _pmField != null ? _pmField.GetValue(c) as PresetManager : null;
            try { return pm != null ? (pm.GetStoreFolderPath(false) ?? "").Replace('\\', '/').TrimEnd('/') : null; } catch (Exception) { return null; }
        }

        // Debug: every preset manager of CoreControl and the Persons (where VaM keeps scene / Person plugin presets)
        private void SurveyPresets()
        {
            var sb = new System.Text.StringBuilder("PluginManager preset survey:");
            foreach (var a in SuperController.singleton.GetAtoms())
            {
                if (a == null || (a.type != "Person" && a.uid != "CoreControl") || a.presetManagerControls == null) continue;
                foreach (var c in a.presetManagerControls)
                {
                    var pm = c != null ? _pmField.GetValue(c) as PresetManager : null;
                    if (pm == null) continue;
                    string path = ""; try { path = pm.GetStoreFolderPath(false); } catch (Exception) { }
                    sb.Append(' ').Append(a.uid).Append('/').Append(c.storeId).Append(" folder '").Append(pm.storeFolderName).Append("' path '").Append(path).Append("';");
                }
            }
            Logger.LogInfo(sb.ToString());
        }

        private const string KitRel = "Custom/Atom/Person/Plugins";
        private static string KitFolder() { return Path.Combine(Directory.GetCurrentDirectory(), KitRel.Replace('/', '\\')); }

        /// <summary>The kits as VaM names them (relative to VaM's folder, '/'), the way its own preset browser does.</summary>
        // the kit lists, read from disk at most every 2 s (the window asked on every IMGUI event)
        private static float _kitsAt = -1f;
        private static List<string> _kitsCache = new List<string>(), _sceneKitsCache = new List<string>();
        private static bool KitsFresh() { return _kitsAt >= 0f && Time.realtimeSinceStartup - _kitsAt < 2f; }

        private static List<string> Kits() { if (!KitsFresh()) RefreshKits(); return _kitsCache; }
        private static List<string> SceneKits() { if (!KitsFresh()) RefreshKits(); return _sceneKitsCache; }
        private static void RefreshKits() { _kitsCache = ReadKits(); _sceneKitsCache = ReadSceneKits(); _kitsAt = Time.realtimeSinceStartup; }

        private static List<string> ReadKits()
        {
            var l = new List<string>();
            try
            {
                string root = KitFolder();
                if (Directory.Exists(root))
                    foreach (var f in Directory.GetFiles(root, "*.vap", SearchOption.AllDirectories)) l.Add(KitRel + "/" + f.Substring(root.Length).TrimStart('\\').Replace('\\', '/'));
            }
            catch (Exception) { }
            l.Sort(StringComparer.OrdinalIgnoreCase);
            return l;
        }

        private bool AddKit(Atom atom, string vapPath)
        {
            var c = PluginPresets(atom);
            if (c == null) { Logger.LogWarning("PluginManager: " + (atom != null ? atom.uid : "?") + " has no plugin presets (Persons only)"); return false; }
            string kit = KitFiles.DisplayName(Path.GetFileName(vapPath));
            bool local = vapPath.IndexOf(":/", StringComparison.Ordinal) < 0;
            string full = local ? Path.Combine(Directory.GetCurrentDirectory(), vapPath.Replace('/', '\\')) : null;
            if (local && !File.Exists(full)) { Logger.LogWarning("PluginManager: kit '" + kit + "' not found (" + vapPath + ")"); return false; }
            string temp = null, note = "";
            try
            {
                var a = c.GetPresetFilePathAction("MergeLoadPresetWithPath");
                if (a == null || a.actionCallback == null) { Logger.LogWarning("PluginManager: VaM's merge load not found"); return false; }
                // VaM's merge load ADDS: plugins the atom already runs (any version) would run twice -> a copy of the kit without them
                if (local && _pluginsField != null)
                {
                    string text = File.ReadAllText(full), changed = null;
                    var plugins = KitFiles.Plugins(text);
                    var skip = KitFiles.AlreadyThere(plugins, AtomPluginUrls(atom));
                    if (plugins.Count > 0 && skip.Count == plugins.Count) { Logger.LogInfo("PluginManager: " + atom.uid + " already runs every plugin of kit " + kit + ": nothing added"); return true; }
                    if (skip.Count > 0)
                    {
                        changed = WithoutPlugins(text, skip);
                        note = " (" + skip.Count + " plugin(s) it already runs left out: " + string.Join(", ", skip.ToArray()) + ")";
                    }
                    // kits name the plugin list "PluginManager" (a Person's); VaM's merge load matches storables by id, so another
                    // atom's plugin manager (CoreControl's scene plugins: nothing loaded) gets the kit under its own id
                    string mid = ManagerId(atom);
                    if (mid != null && mid != "PluginManager") changed = WithManagerId(changed ?? text, mid);
                    if (changed != null)
                    {
                        temp = Path.Combine(Path.GetDirectoryName(full), KitFiles.Prefix + "VamPerf_kit_filtered.vap");
                        File.WriteAllText(temp, changed);
                        vapPath = vapPath.Substring(0, vapPath.LastIndexOf('/') + 1) + Path.GetFileName(temp);
                    }
                }
                int before = _pluginsField != null ? AtomPluginUrls(atom).Count : -1;
                a.actionCallback(vapPath.Replace('\\', '/')); // VaM's own merge load (reads the file in this call): the kit's plugins are added, the Person's stay
                // VaM puts the plugin urls in during this call; no new one = VaM did not take the kit (e.g. a path
                // outside this atom's own preset folder is refused silently)
                if (before >= 0 && AtomPluginUrls(atom).Count <= before) { Logger.LogWarning("PluginManager: VaM added nothing from kit " + kit + " to " + atom.uid + " (its plugin manager: " + (ManagerId(atom) ?? "none or several") + ")"); return false; }
                Logger.LogInfo("PluginManager: kit " + kit + " added to " + atom.uid + note);
                return true;
            }
            catch (Exception e) { Logger.LogWarning("PluginManager: kit not added to " + atom.uid + ": " + e.Message); return false; }
            finally { if (temp != null) try { File.Delete(temp); } catch (Exception) { } }
        }

        // storeId of the atom's own plugin manager; null when it has none or several
        private static string ManagerId(Atom atom)
        {
            string id = null;
            if (atom != null) foreach (var pm in atom.GetComponentsInChildren<MVRPluginManager>(true))
                    if (pm.containingAtom == atom) { if (id != null) return null; id = pm.storeId; }
            return id;
        }

        private static string WithManagerId(string vapJson, string id)
        {
            var root = JSON.Parse(vapJson).AsObject;
            var storables = root["storables"].AsArray;
            for (int i = 0; i < storables.Count; i++) { var s = storables[i] as JSONClass; if (s != null && s["id"].Value == "PluginManager") s["id"] = id; }
            return root.ToString();
        }

        // the kit without the given plugin ids: their entry in the plugin list and their own settings ("plugin#N_Class")
        private static string WithoutPlugins(string vapJson, List<string> ids)
        {
            var root = JSON.Parse(vapJson).AsObject;
            var storables = root["storables"].AsArray;
            for (int i = storables.Count - 1; i >= 0; i--)
            {
                var s = storables[i] as JSONClass;
                if (s == null) continue;
                var list = s["plugins"] as JSONClass;
                if (list != null) foreach (var id in ids) list.Remove(id);
                string sid = s["id"].Value;
                foreach (var id in ids) if (sid.StartsWith(id + "_", StringComparison.Ordinal)) { storables.Remove(i); break; }
            }
            return root.ToString();
        }

        // true only when VaM really wrote the preset file (a failed or misplaced save used to count as done)
        private bool SaveKit(Atom atom, string name, bool newest = true)
        {
            var c = PluginPresets(atom);
            if (c == null || name.Trim().Length == 0) { _status = "select a Person and give the kit a name"; return false; }
            string file = Path.Combine(KitFolder(), KitFiles.FileName(name).Replace('/', '\\'));
            try
            {
                var s = c.GetStringJSONParam("StorePresetWithName");
                if (s == null) { _status = "VaM's preset store not found"; return false; }
                DateTime before = DateTime.Now.AddSeconds(-2);
                s.val = name.Trim(); // VaM stores the Person's plugins + settings as Custom/Atom/Person/Plugins/Preset_<name>.vap
                if (!File.Exists(file) || File.GetLastWriteTime(file) < before) { _status = "not saved: VaM wrote no kit file for " + atom.uid; Logger.LogWarning("PluginManager: " + _status); return false; }
                _status = "kit '" + name.Trim() + "' saved from " + atom.uid;
                if (newest && _useNewest.Value) _status += PointAtNewest(file);
                Logger.LogInfo("PluginManager: " + _status);
                _kitsAt = -1f; // the kit list changed
                return true;
            }
            catch (Exception e) { _status = "not saved: " + e.Message; return false; }
        }

        // the saved kit's plugin list -> each package's ".latest" (VaM resolves it to the newest enabled version)
        private string PointAtNewest(string file)
        {
            try
            {
                if (!File.Exists(file)) return " (file not found, versions kept)";
                int n;
                string text = KitFiles.UseNewest(File.ReadAllText(file), out n);
                if (n == 0) return "";
                string tmp = file + ".tmp", bak = file + ".bak";
                File.WriteAllText(tmp, text);
                File.Replace(tmp, file, bak);
                File.Delete(bak);
                return ", " + n + " plugin(s) set to the newest version";
            }
            catch (Exception e) { return " (versions kept: " + e.Message + ")"; }
        }

        // copy = VaM stores the Person's plugins as a temporary preset; paste = merge-load it on another Person
        private const string ClipboardKit = "VamPerf_clipboard";
        private static string ClipboardFile() { return Path.Combine(KitFolder(), KitFiles.FileName(ClipboardKit)); }

        // copy = VaM stores the Person's plugins as a temporary preset (the versions it uses, not .latest); paste = merge-load it
        // on another Person. The old clipboard goes first, so a failed copy can never paste an older one; the
        // file is removed at quit (it would show in VaM's preset list for good).
        private void Copy(Atom atom)
        {
            _clipboard = null;
            try { if (File.Exists(ClipboardFile())) File.Delete(ClipboardFile()); } catch (Exception) { }
            if (SaveKit(atom, ClipboardKit, false)) _clipboard = KitRel + "/" + KitFiles.FileName(ClipboardKit);
            _status = _clipboard != null ? "copied the plugins of " + atom.uid : "copy failed (" + _status + ")";
        }

        private float _rulesAt = -1f;
        private void ApplyRulesLater(float at) { if (_rules.Value.Trim().Length > 0 || ProfileRules().Count > 0) _rulesAt = at; }

        // ---- the hub's launch profile (BepInEx\VamPerf\launch_profile.json, format 1; written by the hub while VaM is closed) ----
        private static string ProfilePath { get { return Path.Combine(Path.Combine(Paths.BepInExRootPath, "VamPerf"), "launch_profile.json"); } }
        private DateTime _profileTime = DateTime.MinValue;
        private string _profileName = "";
        private List<AutoRule> _profileRules = new List<AutoRule>();
        private readonly HashSet<string> _sessionDone = new HashSet<string>(); // session kits: once per VaM run

        /// <summary>The profile's rules for this run; the file is read again only when its time changes. No file = none.</summary>
        private List<AutoRule> ProfileRules()
        {
            try
            {
                var fi = new FileInfo(ProfilePath);
                if (!fi.Exists) { if (_profileRules.Count > 0) Logger.LogInfo("PluginManager: launch profile removed"); _profileRules = new List<AutoRule>(); _profileTime = DateTime.MinValue; return _profileRules; }
                if (fi.LastWriteTimeUtc == _profileTime) return _profileRules;
                _profileTime = fi.LastWriteTimeUtc;
                var json = JSON.Parse(File.ReadAllText(fi.FullName));
                if (json == null || json["format"].AsInt != 1) { Logger.LogWarning("PluginManager: launch profile is not format 1: ignored"); _profileRules = new List<AutoRule>(); return _profileRules; }
                _profileName = json["profile"].Value;
                var entries = new List<ProfileEntry>();
                _kitSettings.Clear();
                foreach (JSONNode n in json["entries"].AsArray)
                {
                    if (n["kit"].Value.Length > 0 && HasSettings(n)) _kitSettings[n["kit"].Value] = n;
                    entries.Add(new ProfileEntry { Id = n["id"].Value, Package = n["package"].Value, Kit = n["kit"].Value, Target = n["target"].Value, Mode = n["mode"].Value.Length > 0 ? n["mode"].Value : "both" });
                }
                bool vr = UnityEngine.XR.XRDevice.isPresent;
                var notes = new List<string>();
                _profileRules = LaunchProfile.ToRules(entries, vr, PackageInstalled, notes);
                Logger.LogInfo("PluginManager: launch profile '" + _profileName + "' (" + (vr ? "VR" : "desktop") + "): " + _profileRules.Count + " of " + entries.Count + " entries apply" + (notes.Count > 0 ? "; skipped: " + string.Join("; ", notes.ToArray()) : ""));
            }
            catch (Exception e) { Logger.LogWarning("PluginManager: launch profile not readable: " + e.Message); _profileRules = new List<AutoRule>(); }
            return _profileRules;
        }

        private static bool PackageInstalled(string group)
        {
            try { var g = MVR.FileManagement.FileManager.GetPackageGroup(group); return g != null && g.NewestEnabledPackage != null; }
            catch (Exception) { return false; }
        }

        // the session's plugins: VaM's own session plugin presets (SuperController.sessionPresetManagerControl, the folder VaM loads its
        // session defaults from at start)
        /// <summary>
        /// Debug / hub data: every parameter each plugin in the scene registered with VaM (its storable: names, type, value, default,
        /// min / max, chooser values), read through VaM's own storable API, no plugin code read -> BepInEx\VamPerf\plugin_params.json.
        /// </summary>
        private bool AddSessionKit(string name)
        {
            if (_sessionDone.Contains(name)) return true;
            var c = SuperController.singleton != null ? SuperController.singleton.sessionPresetManagerControl : null;
            string folder = StoreFolder(c);
            if (c == null || string.IsNullOrEmpty(folder)) { Logger.LogWarning("PluginManager: no session plugin presets found"); return false; }
            string vap = folder + "/" + KitFiles.FileName(name);
            if (!File.Exists(Path.Combine(Directory.GetCurrentDirectory(), vap.Replace('/', '\\')))) { Logger.LogWarning("PluginManager: session kit '" + name + "' not found (" + vap + ")"); return false; }
            if (!AddDirect("SessionPluginManager", vap, "session kit " + name)) return false;
            _sessionDone.Add(name);
            return true;
        }

        // Scene / session kits: VaM's preset merge on those managers adds nothing (scene "added nothing", session "added" but
        // no script ran), so their plugins go in as the Plugins tab adds them: CreatePlugin, then the url.
        // shortcut: the kit's per-plugin settings (plugin#N_Class storables) are not applied for scene / session kits; add them
        // when the hub writes settings for those targets.
        private static MVRPluginManager ManagerNamed(string managerName)
        {
            foreach (var m in Resources.FindObjectsOfTypeAll<MVRPluginManager>())
                if (m != null && m.gameObject.scene.IsValid() && m.name == managerName) return m;
            return null;
        }

        // scene / session kits live in VaM's plugin preset folder (Custom/PluginPresets)
        private static string PresetsFile(string kit) { return Path.Combine(Directory.GetCurrentDirectory(), ("Custom/PluginPresets/" + KitFiles.FileName(kit)).Replace('/', '\\')); }

        private bool AddDirect(string managerName, string vapRel, string what)
        {
            var pm = ManagerNamed(managerName);
            if (pm == null) { Logger.LogWarning("PluginManager: " + what + ": VaM's " + managerName + " not found"); return false; }
            var have = Urls(pm);
            int added = 0; var skipped = new List<string>();
            foreach (var p in KitFiles.Plugins(File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), vapRel.Replace('/', '\\')))))
            {
                string url = ResolveLatest(p.Value);
                if (KitFiles.AlreadyThere(new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>(p.Key, url) }, have).Count > 0) { skipped.Add(p.Key); continue; }
                var plugin = pm.CreatePlugin();
                plugin.pluginURLJSON.val = url;
                added++;
            }
            Logger.LogInfo("PluginManager: " + what + ": " + added + " plugin(s) added to " + managerName + (skipped.Count > 0 ? " (already running: " + string.Join(", ", skipped.ToArray()) + ")" : ""));
            return true;
        }

        // "Author.Name.latest:/path" -> the newest enabled version, as VaM's file browser gives it to the Plugins tab
        private static string ResolveLatest(string url)
        {
            int i = url.IndexOf(".latest:/", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return url;
            try
            {
                var g = MVR.FileManagement.FileManager.GetPackageGroup(url.Substring(0, i));
                if (g != null && g.NewestEnabledPackage != null) return g.NewestEnabledPackage.Uid + url.Substring(i + ".latest".Length);
            }
            catch (Exception) { }
            return url;
        }

        private void ApplyRules()
        {
            var errors = new List<string>();
            var rules = AutoRules.Parse(_rules.Value, errors);
            rules.AddRange(ProfileRules());
            foreach (var e in errors) Logger.LogWarning("PluginManager rules: " + e);
            var persons = new List<KeyValuePair<string, string>>();
            var sc = SuperController.singleton;
            foreach (var a in sc.GetAtoms())
            {
                if (a == null || a.type != "Person" || !a.on) continue;
                var sel = a.GetComponentInChildren<DAZCharacterSelector>(true);
                persons.Add(new KeyValuePair<string, string>(a.uid, sel != null && sel.gender == DAZCharacterSelector.Gender.Male ? "male" : "female"));
            }
            foreach (var t in AutoRules.Targets(rules, persons))
            {
                if (t.Key == AutoRules.SceneTarget) { if (AddSceneKit(t.Value)) QueueSettings(t.Value, PresetsFile(t.Value), new[] { ManagerNamed("ScenePluginManager") }); continue; }
                if (t.Key == AutoRules.SessionTarget) { if (AddSessionKit(t.Value)) QueueSettings(t.Value, PresetsFile(t.Value), new[] { ManagerNamed("SessionPluginManager") }); continue; }
                string vap = KitRel + "/" + KitFiles.FileName(t.Value);
                if (!File.Exists(Path.Combine(KitFolder(), KitFiles.FileName(t.Value).Replace('/', '\\')))) { Logger.LogWarning("PluginManager rules: kit '" + t.Value + "' not found (" + vap + ")"); continue; }
                var atom = sc.GetAtomByUid(t.Key);
                if (AddKit(atom, vap) && atom != null)
                {
                    var mine = new List<MVRPluginManager>(); foreach (var m in atom.GetComponentsInChildren<MVRPluginManager>(true)) if (m.containingAtom == atom) mine.Add(m);
                    QueueSettings(t.Value, Path.Combine(KitFolder(), KitFiles.FileName(t.Value).Replace('/', '\\')), mine.ToArray());
                }
            }
        }

        // the scene's plugins live on CoreControl; its plugin presets in VaM's own folder for them (found at runtime)
        private bool AddSceneKit(string name)
        {
            var core = SuperController.singleton != null ? SuperController.singleton.GetAtomByUid("CoreControl") : null;
            var c = PluginPresets(core);
            string folder = StoreFolder(c);
            if (c == null || string.IsNullOrEmpty(folder)) { Logger.LogWarning("PluginManager: no plugin presets for the scene found (CoreControl)"); return false; }
            string vap = folder + "/" + KitFiles.FileName(name);
            if (!File.Exists(Path.Combine(Directory.GetCurrentDirectory(), vap.Replace('/', '\\')))) { Logger.LogWarning("PluginManager: scene kit '" + name + "' not found (" + vap + ")"); return false; }
            return AddDirect("ScenePluginManager", vap, "scene kit " + name);
        }

        private static List<string> ReadSceneKits()
        {
            var l = new List<string>();
            var core = SuperController.singleton != null ? SuperController.singleton.GetAtomByUid("CoreControl") : null;
            string folder = StoreFolder(PluginPresets(core));
            if (string.IsNullOrEmpty(folder)) return l;
            try
            {
                string root = Path.Combine(Directory.GetCurrentDirectory(), folder.Replace('/', '\\'));
                if (Directory.Exists(root)) foreach (var f in Directory.GetFiles(root, "*.vap", SearchOption.TopDirectoryOnly)) l.Add(KitFiles.DisplayName(Path.GetFileName(f)));
            }
            catch (Exception) { }
            return l;
        }
        // ---- the settings window (IMGUI, drawn by the Configuration Manager) ----
        // The Configuration Manager gives a custom drawer a column of ~340 px (at 1920 x 1080): every row here
        // stays within ColW, long names wrap instead of pushing the buttons out of the window.
        private const float ColW = 320f;
        private GUIStyle _wrap;
        private GUIStyle Wrap { get { if (_wrap == null) _wrap = new GUIStyle(GUI.skin.label) { wordWrap = true }; return _wrap; } }
        private static string Short(string storeId) { int u = storeId.IndexOf('_'); return storeId.StartsWith("plugin#", StringComparison.Ordinal) && u > 0 ? storeId.Substring(u + 1) : storeId; }

        private void DrawScene(ConfigEntryBase entry)
        {
            _panelAt = Time.realtimeSinceStartup;
            GUILayout.BeginVertical(GUILayout.Width(ColW));
            foreach (var w in _clashes) GUILayout.Label("! " + w, Wrap, GUILayout.Width(ColW));
            var rows = new List<KeyValuePair<MVRScript, Stat>>(_stats);
            rows.Sort((a, b) => string.CompareOrdinal(a.Value.Atom + a.Value.Name, b.Value.Atom + b.Value.Name));
            string atom = null;
            foreach (var kv in rows)
            {
                if (kv.Key == null) continue;
                if (kv.Value.Atom != atom) { atom = kv.Value.Atom; GUILayout.Label(atom, GUILayout.Width(ColW)); }
                GUILayout.BeginHorizontal(GUILayout.Width(ColW));
                GUILayout.Label("  " + Short(kv.Value.Name), Wrap, GUILayout.Width(ColW - 140));
                GUILayout.Label(_patched.Contains(kv.Key.GetType()) ? kv.Value.Ms.ToString("0.000", CultureInfo.InvariantCulture) + " ms" : "...", GUILayout.Width(66));
                bool p = GUILayout.Toggle(kv.Value.Paused, "Pause", GUILayout.Width(66));
                if (p != kv.Value.Paused) SetPaused(kv.Key, kv.Value, p);
                GUILayout.EndHorizontal();
            }
            if (rows.Count == 0) GUILayout.Label("no plugins in this scene (or not scanned yet)", Wrap, GUILayout.Width(ColW));
            GUILayout.EndVertical();
        }

        private void DrawKits(ConfigEntryBase entry)
        {
            var sc = SuperController.singleton;
            var sel = sc != null ? sc.GetSelectedAtom() : null;
            GUILayout.BeginVertical(GUILayout.Width(ColW));
            GUILayout.Label("Selected: " + (sel != null ? sel.uid + " (" + sel.type + ")" : "nothing (select a Person in VaM)"), Wrap, GUILayout.Width(ColW));
            GUILayout.BeginHorizontal(GUILayout.Width(ColW));
            _kitName = GUILayout.TextField(_kitName, GUILayout.Width(ColW - 110));
            if (GUILayout.Button("Save as kit", GUILayout.Width(104)) && sel != null) SaveKit(sel, _kitName);
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal(GUILayout.Width(ColW));
            if (GUILayout.Button("Copy its plugins", GUILayout.Width(ColW / 2 - 3)) && sel != null) Copy(sel);
            if (GUILayout.Button("Paste onto it", GUILayout.Width(ColW / 2 - 3)) && sel != null && _clipboard != null) _status = AddKit(sel, _clipboard) ? "pasted onto " + sel.uid : "paste failed";
            GUILayout.EndHorizontal();
            foreach (var k in Kits())
            {
                string n = KitFiles.DisplayName(k.Substring(KitRel.Length + 1));
                if (n == "VamPerf_clipboard") continue;
                GUILayout.BeginHorizontal(GUILayout.Width(ColW));
                GUILayout.Label(n, Wrap, GUILayout.Width(ColW - 170));
                if (GUILayout.Button("To selected", GUILayout.Width(86)) && sel != null) AddKit(sel, k);
                if (GUILayout.Button("To all", GUILayout.Width(76)) && sc != null)
                    foreach (var a in sc.GetAtoms()) if (a != null && a.type == "Person" && a.on) AddKit(a, k);
                GUILayout.EndHorizontal();
            }
            foreach (var n in SceneKits())
            {
                GUILayout.BeginHorizontal(GUILayout.Width(ColW));
                GUILayout.Label(n + " (scene plugins)", Wrap, GUILayout.Width(ColW - 110));
                if (GUILayout.Button("To the scene", GUILayout.Width(104))) AddSceneKit(n);
                GUILayout.EndHorizontal();
            }
            if (_status.Length > 0) GUILayout.Label(_status, Wrap, GUILayout.Width(ColW));
            GUILayout.EndVertical();
        }

        private void DrawInstalled(ConfigEntryBase entry)
        {
            if (_catalog == null) _catalog = BuildCatalog();
            var fav = new List<string>(_favourites.Value.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries));
            GUILayout.BeginVertical(GUILayout.Width(ColW));
            GUILayout.BeginHorizontal(GUILayout.Width(ColW));
            GUILayout.Label("Search", GUILayout.Width(50)); _search = GUILayout.TextField(_search, GUILayout.Width(ColW - 130));
            if (GUILayout.Button("Rescan", GUILayout.Width(66))) _catalog = BuildCatalog();
            GUILayout.EndHorizontal();
            _scroll = GUILayout.BeginScrollView(_scroll, false, true, GUILayout.Width(ColW), GUILayout.Height(220));
            int shown = 0;
            foreach (bool favPass in new[] { true, false })
                foreach (var e in _catalog)
                {
                    bool isFav = fav.Contains(e.Key);
                    if (isFav != favPass || (_search.Length > 0 && e.Key.IndexOf(_search, StringComparison.OrdinalIgnoreCase) < 0)) continue;
                    if (++shown > 200) break;
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(isFav ? "*" : "-", GUILayout.Width(24)))
                    {
                        if (isFav) fav.Remove(e.Key); else fav.Add(e.Key);
                        _favourites.Value = string.Join("|", fav.ToArray());
                    }
                    GUILayout.Label(e.Name + "  " + (e.Key.StartsWith(":/", StringComparison.Ordinal) ? "(Custom/Scripts)" : e.Key.Substring(0, e.Key.IndexOf(":/", StringComparison.Ordinal))) +
                        (e.Versions.Count > 1 ? "\nversions " + string.Join(", ", Array.ConvertAll(e.Versions.ToArray(), v => v.ToString(CultureInfo.InvariantCulture))) + " (newest used)" : "") +
                        (e.Duplicate ? "\nsame file also in " + e.Copies + " other place" + (e.Copies > 1 ? "s" : "") : ""), Wrap, GUILayout.Width(ColW - 80)); // the list's own vertical bar takes ~20 px
                    GUILayout.EndHorizontal();
                }
            GUILayout.EndScrollView();
            GUILayout.Label(_catalog.Count + " plugins installed", GUILayout.Width(ColW));
            GUILayout.EndVertical();
        }

        private List<CatalogEntry> BuildCatalog()
        {
            var urls = new List<string>();
            try
            {
                string own = Path.Combine(Directory.GetCurrentDirectory(), "Custom\\Scripts");
                if (Directory.Exists(own))
                    foreach (var f in Directory.GetFiles(own, "*.*", SearchOption.AllDirectories))
                    {
                        string rel = "Custom/Scripts/" + f.Substring(own.Length).TrimStart('\\').Replace('\\', '/');
                        if (PluginCatalog.IsPluginFile(rel)) urls.Add(rel);
                    }
                foreach (var vp in MVR.FileManagement.FileManager.GetPackages())
                {
                    if (vp == null || !vp.Enabled || vp.FileEntries == null) continue;
                    foreach (var fe in vp.FileEntries) if (fe != null && PluginCatalog.IsPluginFile(fe.InternalSlashPath)) urls.Add(fe.Uid);
                }
            }
            catch (Exception e) { Logger.LogWarning("PluginManager: plugin scan stopped: " + e.Message); }
            var c = PluginCatalog.Build(urls);
            Logger.LogInfo("PluginManager: " + c.Count + " installed plugins (" + urls.Count + " files)");
            return c;
        }

        // ---- Test.Steps: the window's actions without clicks (desktop checks) ----
        private readonly List<KeyValuePair<float, string>> _steps = new List<KeyValuePair<float, string>>();
        private int _stepNext;
        private float _loadedAt;

        private void TestStep(string step)
        {
            Logger.LogInfo("PluginManager test step: " + step);
            var w = step.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var sc = SuperController.singleton;
            Atom atom = w.Length > 1 && w[1] != "all" ? sc.GetAtomByUid(w[1]) : null;
            try
            {
                switch (w[0])
                {
                    case "list":
                        Scan(Time.realtimeSinceStartup);
                        var sb = new System.Text.StringBuilder("PluginManager list:");
                        foreach (var kv in _stats) if (kv.Key != null) sb.Append(' ').Append(kv.Value.Atom).Append('/').Append(kv.Value.Name).Append(' ').Append(kv.Value.Ms.ToString("0.000", CultureInfo.InvariantCulture)).Append(" ms").Append(kv.Value.Paused ? " PAUSED" : "").Append(';');
                        foreach (var c in _clashes) sb.Append(" CLASH ").Append(c).Append(';');
                        Logger.LogInfo(sb.ToString());
                        break;
                    case "pause": case "resume":
                        foreach (var kv in _stats) if (kv.Key != null && kv.Value.Atom == w[1] && w.Length > 2 && kv.Value.Name.StartsWith(w[2], StringComparison.Ordinal)) SetPaused(kv.Key, kv.Value, w[0] == "pause");
                        break;
                    case "savekit": if (atom != null && w.Length > 2) SaveKit(atom, w[2]); Logger.LogInfo("PluginManager test: " + _status); break;
                    case "addkit":
                        if (w.Length > 2) { string vap = KitRel + "/" + KitFiles.FileName(w[2]); if (w[1] == "all") { foreach (var a in sc.GetAtoms()) if (a != null && a.type == "Person" && a.on) AddKit(a, vap); } else AddKit(atom, vap); }
                        break;
                    case "copy": if (atom != null) Copy(atom); Logger.LogInfo("PluginManager test: " + _status); break;
                    case "paste": if (atom != null && _clipboard != null) AddKit(atom, _clipboard); break;
                    case "rules": ApplyRules(); break;
                    case "survey": SurveyPresets(); break;
                    case "params": DumpParams(); break;
                    case "scenekit": if (w.Length > 1) AddSceneKit(w[1]); break;
                    case "catalog":
                        _catalog = BuildCatalog();
                        int dup = 0, multi = 0; foreach (var e in _catalog) { if (e.Duplicate) dup++; if (e.Versions.Count > 1) multi++; }
                        Logger.LogInfo("PluginManager test: catalog " + _catalog.Count + " plugins, " + multi + " with several versions installed, " + dup + " installed more than once (same file from another package or loose)");
                        break;
                }
            }
            catch (Exception e) { Logger.LogWarning("PluginManager test step '" + step + "' failed: " + e); }
        }

        private void OnDestroy()
        {
            foreach (var s in _stats.Values) s.Paused = false;
            try { if (_clipboard != null && File.Exists(ClipboardFile())) File.Delete(ClipboardFile()); } catch (Exception) { } // not left in VaM's preset list
            if (_harmony != null) _harmony.UnpatchSelf();
        }
    }

    /// <summary>Read by the BepInEx Configuration Manager (F10) by name, if it is installed; our own class, no reference.</summary>
    internal sealed class ConfigurationManagerAttributes
    {
        public Action<ConfigEntryBase> CustomDrawer;
        public bool? HideDefaultButton;
        public int? Order;
    }
}
