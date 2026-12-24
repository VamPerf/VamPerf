using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using SimpleJSON;
using UnityEngine;
using VamPerf.Shared;

namespace VamPerf.PluginManager
{
    /// <summary>
    /// Plugin parameters for the hub's generic settings screens: BepInEx\VamPerf\plugin_params.json,
    /// format 2 = { format, written, plugins: [ { package, version, url, class, storeId, atom, target, custom_ui, params, actions } ],
    /// skipped_untrusted, failed }. Entries are merged by package + class (loose plugins: url + class): a newer dump replaces
    /// them, the rest stays. Written 20 s after every scene load (the plugins that run) and by the background scan the hub asks
    /// for in scan_params.txt (every installed plugin VaM trusts, added one at a time to the start scene and removed again).
    /// The launch profile's "settings" / "actions" of an entry are set on its kit's plugins after they start.
    /// </summary>
    public partial class PluginManagerPlugin
    {
        private static string VamPerfDir { get { return Path.Combine(Paths.BepInExRootPath, "VamPerf"); } }
        private static string ParamsPath { get { return Path.Combine(VamPerfDir, "plugin_params.json"); } }
        private ScanRequest _scan;
        private bool _scanStarted;
        private float _dumpAt = -1f;
        private readonly Dictionary<string, JSONNode> _kitSettings = new Dictionary<string, JSONNode>(StringComparer.OrdinalIgnoreCase);

        private void ReadScanRequest()
        {
            string f = Path.Combine(VamPerfDir, "scan_params.txt");
            try
            {
                if (!File.Exists(f)) return;
                string text = File.ReadAllText(f);
                File.Delete(f); // read once: a scan that crashes VaM must not start again at the next start
                long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                _scan = ScanRequest.Parse(text, now);
                Logger.LogInfo("PluginManager: parameter scan request " + (_scan != null ? "taken (quit " + _scan.Quit + ")" : "ignored (not a scan request or older than 10 min)"));
            }
            catch (Exception e) { Logger.LogWarning("PluginManager: scan request not readable: " + e.Message); }
        }

        // called from Update when a load has ended
        // the scan waits for VaM's start scene: the first frame without a load comes before that load begins ("no Person")
        private bool _sawLoading;

        private ConfigEntry<bool> _paramsAfterLoad;
        private void ParamsAfterLoad(float now)
        {
            _dumpAt = _paramsAfterLoad != null && _paramsAfterLoad.Value ? now + 20f : -1f; // off unless the hub asks
            if (_scan != null && !_scanStarted && _sawLoading) { _scanStarted = true; _dumpAt = -1f; StartCoroutine(ScanAll(_scan)); }
        }

        private void ParamsTick(float now)
        {
            if (_scan != null && !_scanStarted && now > 90f) { _scanStarted = true; StartCoroutine(ScanAll(_scan)); } // no start scene at all
            if (_dumpAt > 0f && now >= _dumpAt) { _dumpAt = -1f; try { DumpParams(); } catch (Exception e) { Logger.LogWarning("PluginManager: parameters not written: " + e.Message); } }
        }

        // ---- entries ----
        private sealed class Origin { public string Url = "", Target = ""; }

        // every running script with the url of its plugin and where it sits (person / scene / session / the atom's type)
        private Dictionary<MVRScript, Origin> Origins()
        {
            var d = new Dictionary<MVRScript, Origin>();
            if (_pluginsField == null) return d;
            foreach (var pm in Resources.FindObjectsOfTypeAll<MVRPluginManager>())
            {
                if (pm == null || !pm.gameObject.scene.IsValid()) continue;
                string target = pm.name == "SessionPluginManager" ? "session" : pm.name == "ScenePluginManager" ? "scene"
                    : pm.containingAtom != null ? pm.containingAtom.type.ToLowerInvariant() : "session";
                var plugins = _pluginsField.GetValue(pm) as List<MVRPlugin>;
                if (plugins == null) continue;
                foreach (var p in plugins)
                    if (p != null && p.scriptControllers != null)
                        foreach (var c in p.scriptControllers)
                            if (c != null && c.script != null) d[c.script] = new Origin { Url = p.pluginURLJSON != null ? p.pluginURLJSON.val ?? "" : "", Target = target };
            }
            return d;
        }

        private static JSONClass Entry(MVRScript s, Origin o)
        {
            var r = PluginRef.Parse(o.Url) ?? new PluginRef();
            var e = new JSONClass();
            e["package"] = r.Package;
            if (r.Version >= 0 && r.Version != PluginRef.Latest) e["version"].AsInt = r.Version;
            e["url"] = o.Url; e["class"] = s.GetType().FullName; e["storeId"] = s.storeId ?? "";
            e["atom"] = s.containingAtom != null ? s.containingAtom.uid : "(session)"; e["target"] = o.Target;
            var prm = new JSONArray();
            foreach (var n in s.GetBoolParamNames()) { var j = s.GetBoolJSONParam(n); var x = P(n, "bool"); x["value"] = j.val.ToString(); x["default"] = j.defaultVal.ToString(); prm.Add(x); }
            foreach (var n in s.GetFloatParamNames()) { var j = s.GetFloatJSONParam(n); var x = P(n, "float"); x["value"].AsFloat = j.val; x["default"].AsFloat = j.defaultVal; x["min"].AsFloat = j.min; x["max"].AsFloat = j.max; prm.Add(x); }
            foreach (var n in s.GetStringChooserParamNames()) { var j = s.GetStringChooserJSONParam(n); var x = P(n, "chooser"); x["value"] = j.val ?? ""; x["default"] = j.defaultVal ?? ""; var c = new JSONArray(); if (j.choices != null) foreach (var v in j.choices) c.Add(v); x["choices"] = c; prm.Add(x); }
            foreach (var n in s.GetStringParamNames()) { var j = s.GetStringJSONParam(n); var x = P(n, "string"); x["value"] = j.val ?? ""; x["default"] = j.defaultVal ?? ""; prm.Add(x); }
            foreach (var n in s.GetColorParamNames()) { var j = s.GetColorJSONParam(n); var x = P(n, "color"); x["value"] = Hsv(j.val); x["default"] = Hsv(j.defaultVal); prm.Add(x); }
            foreach (var n in s.GetUrlParamNames()) { var j = s.GetUrlJSONParam(n); var x = P(n, "url"); x["value"] = j.val ?? ""; prm.Add(x); }
            var act = new JSONArray();
            foreach (var n in s.GetActionNames()) if (!BaseActions.Contains(n)) { var x = P(n, "action"); act.Add(x); }
            e["params"] = prm; e["actions"] = act;
            // shortcut: a guess; a plugin that registers nothing of its own (besides VaM's "enabled" / "pluginLabel") builds its own UI.
            // Upgrade if the hub sees misses.
            e["custom_ui"].AsBool = prm.Count - 2 + act.Count < 1;
            return e;
        }

        // every storable has these (VaM's JSONStorable): not the plugin's own actions (15 on every script)
        private static readonly HashSet<string> BaseActions = new HashSet<string> { "SaveToStore1", "SaveToStore2", "SaveToStore3", "RestoreAllFromStore1",
            "RestorePhysicsFromStore1", "RestoreAppearanceFromStore1", "RestoreAllFromStore2", "RestorePhysicsFromStore2", "RestoreAppearanceFromStore2",
            "RestoreAllFromStore3", "RestorePhysicsFromStore3", "RestoreAppearanceFromStore3", "RestoreAllFromDefaults", "RestorePhysicalFromDefaults",
            "RestoreAppearanceFromDefaults" };

        private static JSONClass P(string name, string type) { var x = new JSONClass(); x["name"] = name; x["type"] = type; return x; }
        private static string Hsv(HSVColor c) { return c.H.ToString("F3", CultureInfoInv) + "," + c.S.ToString("F3", CultureInfoInv) + "," + c.V.ToString("F3", CultureInfoInv); }
        private static readonly System.Globalization.CultureInfo CultureInfoInv = System.Globalization.CultureInfo.InvariantCulture;
        private static string KeyOf(JSONNode e) { string p = e["package"].Value; return (p.Length > 0 ? p : e["url"].Value) + "|" + e["class"].Value; }

        /// <summary>The running plugins' entries, merged into the file.</summary>
        private void DumpParams()
        {
            var fresh = new List<JSONClass>();
            foreach (var kv in Origins()) fresh.Add(Entry(kv.Key, kv.Value));
            if (fresh.Count > 0) WriteParams(fresh, null, null);
        }

        private void WriteParams(List<JSONClass> fresh, List<string> skipped, List<string> failed)
        {
            var root = new JSONClass();
            JSONNode old = null;
            try { if (File.Exists(ParamsPath)) old = JSON.Parse(File.ReadAllText(ParamsPath)); } catch (Exception) { old = null; }
            var keys = new HashSet<string>(); var once = new List<JSONClass>();
            foreach (var e in fresh) if (keys.Add(KeyOf(e))) once.Add(e); // one entry per plugin script (Timeline on two Persons = one)
            var list = new JSONArray();
            if (old != null && old["format"].AsInt == 2) foreach (JSONNode e in old["plugins"].AsArray) if (!keys.Contains(KeyOf(e))) list.Add(e);
            foreach (var e in once) list.Add(e);
            root["format"].AsInt = 2;
            root["written"] = DateTime.Now.ToString("s");
            root["plugins"] = list;
            root["skipped_untrusted"] = skipped != null ? Arr(skipped) : old != null && old["format"].AsInt == 2 ? old["skipped_untrusted"] : new JSONArray();
            root["failed"] = failed != null ? Arr(failed) : old != null && old["format"].AsInt == 2 ? old["failed"] : new JSONArray();
            Directory.CreateDirectory(VamPerfDir);
            string tmp = ParamsPath + ".tmp";
            File.WriteAllText(tmp, root.ToString(""));
            if (File.Exists(ParamsPath)) File.Delete(ParamsPath);
            File.Move(tmp, ParamsPath);
            Logger.LogInfo("PluginManager: parameters of " + fresh.Count + " plugin script(s) written (" + list.Count + " in the file): " + ParamsPath);
        }

        private static JSONArray Arr(List<string> l) { var a = new JSONArray(); foreach (var s in l) a.Add(s); return a; }

        // ---- the background scan ----
        private IEnumerator ScanAll(ScanRequest req)
        {
            yield return new WaitForSeconds(3f);
            var urls = new List<string>(); foreach (var e in BuildCatalog()) urls.Add(e.Newest);
            var skipped = new List<string>(); var failed = new List<string>();
            // shortcut: trust= packages are not loaded yet (VaM would ask; answering its prompt from here is not built): they are
            // listed in skipped_untrusted like any untrusted package. The hub sets pluginsAlwaysEnabled for switched-on packages.
            var plan = ScanPlan.Pick(urls, AlwaysEnabled, null, skipped);
            Atom person = null;
            foreach (var a in SuperController.singleton.GetAtoms()) if (a != null && a.type == "Person" && a.on) { person = a; break; }
            MVRPluginManager personPm = null, scenePm = null, sessionPm = null;
            foreach (var m in Resources.FindObjectsOfTypeAll<MVRPluginManager>())
            {
                if (m == null || !m.gameObject.scene.IsValid()) continue;
                if (m.name == "ScenePluginManager") scenePm = m; else if (m.name == "SessionPluginManager") sessionPm = m;
                else if (person != null && m.containingAtom == person) personPm = m;
            }
            Logger.LogInfo("PluginManager: parameter scan of " + plan.Count + " plugin(s) (" + skipped.Count + " left out: package not trusted)" + (person == null ? ", no Person in the start scene: Person plugins go on the scene" : ""));
            var fresh = new List<JSONClass>();
            int done = 0;
            foreach (var url in plan)
            {
                // a scene load destroys the atoms / managers the scan adds to: stop, write nothing (the hub asks again)
                var scNow = SuperController.singleton;
                if (scNow == null || scNow.isLoading)
                {
                    Logger.LogWarning("PluginManager: parameter scan stopped after " + done + " plugin(s): a scene load started; nothing written");
                    if (req.Quit) { Logger.LogInfo("PluginManager: quitting VaM as the scan request asked"); Application.Quit(); } // the hub waits for VaM to end
                    yield break;
                }
                string target = ScanPlan.Target(url);
                var pm = target == "session" ? sessionPm : personPm ?? scenePm;
                if (pm == null) { failed.Add(url); continue; }
                if (pm == scenePm && target == "person") target = "scene";
                MVRPlugin plugin = null;
                try { plugin = pm.CreatePlugin(); plugin.pluginURLJSON.val = url; }
                catch (Exception e) { failed.Add(url); Logger.LogWarning("PluginManager scan: " + url + ": " + e.Message); continue; }
                float until = Time.realtimeSinceStartup + 5f;
                while (Time.realtimeSinceStartup < until && (plugin.scriptControllers == null || plugin.scriptControllers.Count == 0)) yield return null;
                for (int i = 0; i < 5; i++) yield return null; // the scripts' Init / Start register their parameters
                int n = 0;
                try
                {
                    if (plugin.scriptControllers != null)
                        foreach (var c in plugin.scriptControllers) if (c != null && c.script != null) { fresh.Add(Entry(c.script, new Origin { Url = url, Target = target })); n++; }
                }
                catch (Exception e) { Logger.LogWarning("PluginManager scan: " + url + ": " + e.Message); }
                if (n == 0) failed.Add(url);
                try { pm.RemovePluginWithUID(plugin.uid); } catch (Exception e) { Logger.LogWarning("PluginManager scan: " + url + " not removed: " + e.Message); }
                yield return null;
                if (++done % 50 == 0) Logger.LogInfo("PluginManager: parameter scan " + done + " / " + plan.Count);
            }
            try { WriteParams(fresh, skipped, failed); } catch (Exception e) { Logger.LogWarning("PluginManager: scan result not written: " + e.Message); }
            Logger.LogInfo("PluginManager: parameter scan done: " + fresh.Count + " script(s) from " + done + " plugin(s), " + failed.Count + " without a script, " + skipped.Count + " untrusted");
            if (req.Quit) { Logger.LogInfo("PluginManager: quitting VaM as the scan request asked"); Application.Quit(); }
        }

        private static bool AlwaysEnabled(string group)
        {
            try { var g = MVR.FileManagement.FileManager.GetPackageGroup(group); return g != null && g.NewestEnabledPackage != null && g.NewestEnabledPackage.PluginsAlwaysEnabled; }
            catch (Exception) { return false; }
        }

        // ---- the launch profile's settings / actions ----
        private static bool HasSettings(JSONNode entry) { return entry["settings"] is JSONClass || entry["class_settings"] is JSONClass || entry["actions"] is JSONArray; }

        private static Dictionary<string, string> Strings(JSONNode n)
        {
            var d = new Dictionary<string, string>();
            if (n is JSONClass) foreach (KeyValuePair<string, JSONNode> kv in (JSONClass)n) d[kv.Key] = kv.Value.Value;
            return d;
        }

        // each plugin of the kit gets its settings / actions once its scripts run: VaM may still be asking the user about its package
        private void QueueSettings(string kit, string kitFile, MVRPluginManager[] managers, JSONNode entry = null)
        {
            if (entry == null && !_kitSettings.TryGetValue(kit, out entry)) return;
            if (managers == null || managers.Length == 0 || !HasSettings(entry)) return;
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try { foreach (var p in KitFiles.Plugins(File.ReadAllText(kitFile))) { var r = PluginRef.Parse(p.Value); if (r != null) keys.Add(r.Key); } }
            catch (Exception e) { Logger.LogWarning("PluginManager: settings of kit " + kit + " not applied: " + e.Message); return; }
            Dictionary<string, Dictionary<string, string>> byClass = null;
            if (entry["class_settings"] is JSONClass)
            {
                byClass = new Dictionary<string, Dictionary<string, string>>();
                foreach (KeyValuePair<string, JSONNode> kv in (JSONClass)entry["class_settings"]) byClass[kv.Key] = Strings(kv.Value);
            }
            var settings = new KitSettings(Strings(entry["settings"]), byClass);
            var mine = new List<KeyValuePair<MVRPluginManager, MVRPlugin>>();
            foreach (var pm in managers)
            {
                var plugins = AtomScripts.Plugins(pm);
                if (plugins == null) continue;
                foreach (var p in plugins)
                {
                    var r = p != null && p.pluginURLJSON != null ? PluginRef.Parse(p.pluginURLJSON.val) : null;
                    if (r != null && keys.Contains(r.Key)) mine.Add(new KeyValuePair<MVRPluginManager, MVRPlugin>(pm, p));
                }
            }
            if (mine.Count == 0) { Logger.LogWarning("PluginManager: settings of kit " + kit + " not applied: none of its plugins is there"); return; }
            int open = mine.Count, scripts = 0, calls = 0; var never = new List<string>();
            foreach (var kv in mine)
            {
                var p = kv.Value;
                Wait(kv.Key, p, why =>
                {
                    if (why != null) never.Add(p.pluginURLJSON.val + " (" + why + ")");
                    else
                    {
                        var running = new List<MVRScript>(); foreach (var c in p.scriptControllers) if (c != null && c.script != null) running.Add(c.script);
                        scripts += running.Count;
                        foreach (var s in running) settings.Apply(s.GetType().FullName, (name, value) => SetParam(s, name, value));
                        foreach (JSONNode a in entry["actions"].AsArray)
                            foreach (var s in running)
                                if (s != null && s.GetActionNames().Contains(a.Value)) { try { s.CallAction(a.Value); calls++; } catch (Exception e) { Logger.LogWarning("PluginManager: action " + a.Value + ": " + e.Message); } }
                    }
                    if (--open > 0) return;
                    Logger.LogInfo("PluginManager: kit " + kit + ": " + settings.Set + " setting(s) set, " + calls + " action(s) run on " + scripts + " script(s)" + (settings.Missing.Count > 0 ? "; not found / not valid: " + string.Join(", ", settings.Missing.ToArray()) : "") + (never.Count > 0 ? "; not started: " + string.Join(", ", never.ToArray()) : ""));
                });
            }
        }

        // ---- plugins whose scripts do not run yet ----
        private readonly WaitingPlugins<MVRPlugin> _waiting = new WaitingPlugins<MVRPlugin>();
        private static readonly System.Reflection.FieldInfo RequestsField = HarmonyLib.AccessTools.Field(typeof(MVRPlugin), "requestedPackages"); // packages VaM still asks the user about

        private void Wait(MVRPluginManager pm, MVRPlugin p, Action<string> work) { _waiting.Add(p, Time.realtimeSinceStartup, () => StateOf(pm, p), work); }

        private static PluginState StateOf(MVRPluginManager pm, MVRPlugin p)
        {
            var plugins = AtomScripts.Plugins(pm);
            if (plugins == null || !plugins.Contains(p)) return PluginState.Gone;
            if (p.scriptControllers != null) foreach (var c in p.scriptControllers) if (c != null && c.script != null) return PluginState.Runs;
            var asked = RequestsField != null ? RequestsField.GetValue(p) as HashSet<MVR.FileManagement.VarPackage> : null;
            return asked != null && asked.Count > 0 ? PluginState.Asking : PluginState.None;
        }

        private static bool SetParam(JSONStorable s, string name, string value)
        {
            try
            {
                bool b; float f; float[] hsv;
                if (s.GetBoolParamNames().Contains(name)) { if (!ParamText.Bool(value, out b)) return false; s.GetBoolJSONParam(name).val = b; return true; }
                if (s.GetFloatParamNames().Contains(name)) { if (!ParamText.Float(value, out f)) return false; s.GetFloatJSONParam(name).val = f; return true; }
                if (s.GetStringChooserParamNames().Contains(name)) { s.GetStringChooserJSONParam(name).val = value; return true; }
                if (s.GetStringParamNames().Contains(name)) { s.GetStringJSONParam(name).val = value; return true; }
                if (s.GetColorParamNames().Contains(name)) { if (!ParamText.Hsv(value, out hsv)) return false; s.GetColorJSONParam(name).val = new HSVColor { H = hsv[0], S = hsv[1], V = hsv[2] }; return true; }
                if (s.GetUrlParamNames().Contains(name)) { s.GetUrlJSONParam(name).val = value; return true; }
            }
            catch (Exception) { }
            return false;
        }
    }
}
