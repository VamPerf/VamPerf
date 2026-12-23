using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx.Logging;
using HarmonyLib;
using MVR.FileManagement;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Test tools for the Hub plugin compatibility series. Other people's plugins are used ONLY as a user
    /// would use them: nothing here opens, reads or decompiles a plugin's files.
    ///
    /// PluginSurvey: for packages whose name contains one of the given fragments, the plugin files VaM itself lists under
    /// Custom/Scripts (VaM's own package index = what its file browser shows when a user clicks "Add Plugin"; file NAMES
    /// only), plus every plugin manager VaM has (atom, scene, session). Written to plugin_survey.txt.
    ///
    /// PluginCompat: at a given time after the load a plugin is added to an atom exactly like the Plugins tab does it
    /// (MVRPluginManager.CreatePlugin, then the file's url into the new entry). VaM's own "Allow load of plugins from
    /// addon ..." question is answered with its "once" button (no preference is written). Then, for WatchSeconds: did
    /// scripts start, are they still there and enabled at the end, how many parameters they registered, every line VaM
    /// put into its error log and every exception Unity logged since the plugin was added. Times are seconds after the
    /// load, so a script can cut the profiler's frame rows into "before" and "with the plugin".
    /// LIMITS: a test runner should put VaM's prefs.json and the window values in the registry back;
    /// other things a plugin may write are not covered (its own files under Saves\PluginData or Custom\PluginData, other
    /// PlayerPrefs values). A setting that is "NOT back" after a control was moved is only reported, never repaired.
    /// </summary>
    internal static class PluginCompat
    {
        public static string Survey = "";     // '+' between package name fragments; "" = off
        public static string Entries = "";    // '+' between entries "seconds@target@url"; "" = off
        public static float WatchSeconds = 25f, GapSeconds = 6f;
        public static bool OpenUi = true, RemoveAfter = false;
        public static string ProbeClasses = "";   // script class names ('+' between them) whose controls are moved one by one
        public static float ProbeSeconds = 150f;
        public static string ProbeOnly = "";      // only controls whose name contains one of these ('+' between them); "" = all

        private static ManualLogSource _log;
        private static float _loadedAt;
        private static bool _started;
        private static readonly List<string> Errors = new List<string>();   // "t|kind|text" since the start of the test
        private static bool _capture;
        private static readonly System.Reflection.FieldInfo PanelsField = AccessTools.Field(typeof(FileManager), "activeUserConfirmPanels");

        public static bool On => Survey.Length > 0 || Entries.Length > 0;

        public static void Apply(Harmony harmony, ManualLogSource log)
        {
            _log = log;
            if (Entries.Length == 0) return;
            try
            {
                var m = AccessTools.Method(typeof(SuperController), "Error", new[] { typeof(string), typeof(bool), typeof(bool) });
                if (m != null) harmony.Patch(m, postfix: new HarmonyMethod(typeof(PluginCompat), nameof(ErrorPostfix)));
                else _log.LogWarning("[PluginCompat] SuperController.Error not found: VaM's error log is not counted");
            }
            catch (Exception e) { _log.LogWarning("[PluginCompat] error hook failed: " + e.Message); }
            Application.logMessageReceived += OnUnityLog;
        }

        private static void ErrorPostfix(string err) { if (_capture) Note("vam", err); }

        private static void OnUnityLog(string condition, string stack, LogType type)
        {
            if (!_capture || type != LogType.Exception) return;
            string first = stack == null ? "" : stack.Split('\n')[0];
            Note("exception", condition + " @ " + first);
        }

        private static void Note(string kind, string text)
        {
            if (Errors.Count >= 400) return;
            if (text == null) text = "";
            text = text.Replace('\r', ' ').Replace('\n', ' ');
            if (text.Length > 300) text = text.Substring(0, 300) + "...";
            Errors.Add((Time.realtimeSinceStartup - _loadedAt).ToString("F1", CultureInfo.InvariantCulture) + "|" + kind + "|" + text);
        }

        public static void OnSceneLoaded()
        {
            if (!On || _started || ProfilerPlugin.Instance == null) return;
            _started = true;
            _loadedAt = Time.realtimeSinceStartup;
            if (Survey.Length > 0) { try { WriteSurvey(); } catch (Exception e) { _log.LogError("[PluginSurvey] " + e); } }
            if (Entries.Length > 0) ProfilerPlugin.Instance.StartCoroutine(Run());
        }

        // ---------------------------------------------------------------- survey

        private static void WriteSurvey()
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine("Plugin survey " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", inv) + " (file names from VaM's own package index; nothing opened)");
            var frags = new List<string>();
            foreach (var f in Survey.Split('+')) if (f.Trim().Length > 0) frags.Add(f.Trim().ToLowerInvariant());
            int packages = 0;
            var older = new StringBuilder();
            foreach (VarPackage vp in FileManager.GetPackages())
            {
                string uid = vp.Uid ?? "";
                string low = uid.ToLowerInvariant();
                bool hit = false;
                foreach (var f in frags) if (low.Contains(f)) { hit = true; break; }
                if (!hit) continue;
                packages++;
                if (!vp.isNewestEnabledVersion) { older.Append(' ').Append(uid).Append(vp.Enabled ? "" : "(disabled)"); continue; }
                sb.AppendLine();
                sb.AppendLine(uid + (vp.Enabled ? "" : " DISABLED") + (vp.isNewestEnabledVersion ? " (newest enabled version)" : "")
                    + (vp.PluginsAlwaysEnabled ? " plugins-always-enabled" : "") + (vp.PluginsAlwaysDisabled ? " plugins-always-disabled" : ""));
                var lists = new List<string>(); var cs = new List<string>(); var dll = new List<string>();
                var listDirs = new HashSet<string>();
                if (vp.FileEntries != null)
                    foreach (VarFileEntry fe in vp.FileEntries)
                    {
                        string p = fe.InternalSlashPath ?? "";
                        if (!p.StartsWith("Custom/Scripts", StringComparison.OrdinalIgnoreCase)) continue;
                        string ext = Path.GetExtension(p).ToLowerInvariant();
                        if (ext == ".cslist") { lists.Add(p); listDirs.Add(Dir(p)); }
                        else if (ext == ".cs") cs.Add(p);
                        else if (ext == ".dll") dll.Add(p);
                    }
                lists.Sort(StringComparer.OrdinalIgnoreCase); cs.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (var p in lists) sb.AppendLine("   list  " + uid + ":/" + p);
                // single .cs files a user could pick: those in a folder that has no .cslist (the others are parts of a list)
                int shown = 0, parts = 0;
                foreach (var p in cs)
                {
                    bool underList = false;
                    foreach (var d in listDirs) if (p.StartsWith(d + "/", StringComparison.OrdinalIgnoreCase)) { underList = true; break; }
                    if (underList) { parts++; continue; }
                    if (shown++ < 40) sb.AppendLine("   cs    " + uid + ":/" + p);
                }
                if (shown > 40) sb.AppendLine("   ... " + (shown - 40) + " more .cs files");
                if (parts > 0) sb.AppendLine("   (" + parts + " .cs files below a folder with a .cslist: parts of those lists)");
                foreach (var p in dll) sb.AppendLine("   dll   " + uid + ":/" + p);
                if (lists.Count + cs.Count + dll.Count == 0) sb.AppendLine("   no plugin files under Custom/Scripts");
            }
            sb.AppendLine();
            sb.AppendLine("Other installed versions (not listed in detail):" + older);
            sb.AppendLine();
            sb.AppendLine("Plugin managers in the loaded scene:");
            foreach (var pm in Resources.FindObjectsOfTypeAll<MVRPluginManager>())
            {
                if (pm == null || pm.gameObject == null || !pm.gameObject.scene.IsValid()) continue;
                sb.AppendLine("   atom '" + (pm.containingAtom != null ? pm.containingAtom.uid : "-") + "' storable '" + pm.storeId + "' object '" + PathOf(pm.transform) + "'"
                    + (pm.gameObject.activeInHierarchy ? "" : " (inactive)"));
            }
            string file = Path.Combine(ProfilerPlugin.OutDir, "plugin_survey.txt");
            File.WriteAllText(file, sb.ToString());
            _log.LogInfo("[PluginSurvey] " + packages + " package(s) matched; written to " + file);
        }

        private static string Dir(string slashPath) { int i = slashPath.LastIndexOf('/'); return i < 0 ? "" : slashPath.Substring(0, i); }

        private static string PathOf(Transform t)
        {
            var parts = new List<string>();
            for (int i = 0; t != null && i < 6; i++, t = t.parent) parts.Add(t.name);
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        // ---------------------------------------------------------------- compatibility run

        private sealed class Entry { public float At; public string Target, Url; }

        private static IEnumerator Run()
        {
            var inv = CultureInfo.InvariantCulture;
            var list = new List<Entry>();
            foreach (var raw in Entries.Split('+'))
            {
                var p = raw.Trim().Split(new[] { '@' }, 3);
                float at;
                if (p.Length == 3 && float.TryParse(p[0], NumberStyles.Float, inv, out at)) list.Add(new Entry { At = at, Target = p[1].Trim(), Url = p[2].Trim() });
                else if (raw.Trim().Length > 0) _log.LogError("[PluginCompat] entry not understood (seconds@target@url): " + raw);
            }
            list.Sort((a, b) => a.At.CompareTo(b.At));
            _capture = true;
            foreach (var e in list)
            {
                while (Time.realtimeSinceStartup - _loadedAt < e.At) yield return null;
                yield return ProfilerPlugin.Instance.StartCoroutine(One(e));
            }
        }

        private static IEnumerator One(Entry e)
        {
            var inv = CultureInfo.InvariantCulture;
            var sc = SuperController.singleton;
            string url = ResolveLatest(e.Url);
            MVRPluginManager pm = null;
            string where = e.Target;

            if (e.Target.StartsWith("New:", StringComparison.OrdinalIgnoreCase))
            {
                string type = e.Target.Substring(4), uid = "VamPerfCompat_" + type;
                if (sc.GetAtomByUid(uid) == null) yield return sc.StartCoroutine(sc.AddAtomByType(type, uid));
                var a = sc.GetAtomByUid(uid);
                if (a != null) pm = a.GetStorableByID("PluginManager") as MVRPluginManager;
                where = "new " + type + " atom '" + uid + "'";
            }
            else
            {
                try { pm = FindManager(e.Target, out where); }
                catch (Exception ex) { _log.LogError("[PluginCompat] target " + e.Target + ": " + ex.Message); }
            }
            if (pm == null) { _log.LogError("[PluginCompat] RESULT url=" + url + " target=" + e.Target + " verdict=NO-TARGET (no plugin manager found)"); yield break; }

            Errors.Clear();   // per plugin: the list is capped, a noisy plugin must not use up the room of the next ones in a batch
            int errorsBefore = 0;
            var snapBefore = Snapshot();
            var existed = new HashSet<MVRScript>();   // scripts that were there before (a scene may already carry the same plugin)
            try { foreach (var s in UnityEngine.Object.FindObjectsOfType<MVRScript>()) existed.Add(s); } catch { }
            float t0 = Time.realtimeSinceStartup;
            float addedAt = t0 - _loadedAt;
            MVRPlugin plugin = null;
            try
            {
                plugin = pm.CreatePlugin();                 // the "Add Plugin" button
                plugin.pluginURLJSON.val = url;             // the file chosen in the browser
            }
            catch (Exception ex) { Note("exception", "adding the plugin: " + ex); }
            _log.LogInfo(string.Format(inv, "[PluginCompat] t={0:F1} s: added {1} to {2}", addedAt, url, where));

            float firstScripts = -1f, lastPrompt = -1f;
            bool uiOpened = false; int uiPanels = 0;
            int prompts = 0;
            string names = "";
            while (Time.realtimeSinceStartup - t0 < WatchSeconds)
            {
                // VaM's own permission question, answered like a user who allows it for this time only
                // (read from VaM's own set of open questions: a search of the whole scene every frame cost 12 ms per frame
                // in the first batch and spoiled its frame numbers)
                if (Time.realtimeSinceStartup - lastPrompt > 0.5f)
                {
                    List<UserConfirmPanel> panels = null;
                    try
                    {
                        var set = PanelsField != null && FileManager.singleton != null ? PanelsField.GetValue(FileManager.singleton) as HashSet<UserConfirmPanel> : null;
                        if (set != null && set.Count > 0) panels = new List<UserConfirmPanel>(set);
                    }
                    catch { }
                    if (panels != null)
                        foreach (var panel in panels)
                        {
                            string text = panel != null && panel.promptText != null ? panel.promptText.text : "";
                            if (panel == null || text == null || !text.StartsWith("Allow load of plugins from addon ", StringComparison.Ordinal) || panel.confirmButton == null) continue;
                            _log.LogInfo(string.Format(inv, "[PluginCompat] t={0:F1} s: VaM asks \"{1}\" -> clicked its 'once' button", Time.realtimeSinceStartup - _loadedAt, text.Length > 90 ? text.Substring(0, 90) + "..." : text));
                            prompts++; lastPrompt = Time.realtimeSinceStartup;
                            try { panel.confirmButton.onClick.Invoke(); } catch (Exception ex) { Note("exception", "confirm click: " + ex.Message); }
                            break;   // one per pass: VaM closes panels with the same question itself
                        }
                }
                if (firstScripts < 0 && plugin != null && plugin.scriptControllers != null && plugin.scriptControllers.Count > 0)
                {
                    firstScripts = Time.realtimeSinceStartup - t0;
                    names = Describe(plugin);
                    _log.LogInfo(string.Format(inv, "[PluginCompat] t={0:F1} s: scripts running {1:F2} s after the add: {2}", Time.realtimeSinceStartup - _loadedAt, firstScripts, names));
                }
                // a user's next click: "Open Custom UI" of each script, 3 s after it started (a plugin builds its panel then)
                if (OpenUi && !uiOpened && firstScripts >= 0 && Time.realtimeSinceStartup - t0 - firstScripts > 3f)
                {
                    uiOpened = true;
                    foreach (var c in plugin.scriptControllers)
                    {
                        if (c == null) continue;
                        try { c.OpenUI(); if (c.customUI != null) uiPanels++; } catch (Exception ex) { Note("exception", "open UI: " + ex.Message); }
                    }
                }
                yield return null;
            }
            float endAt = Time.realtimeSinceStartup - _loadedAt;
            var snapWith = Snapshot();
            string changed = Diff(snapBefore, snapWith);
            if (changed.Length > 0) _log.LogInfo("[PluginCompat] SETTINGS CHANGED while " + url + " ran: " + changed);
            if (uiOpened)
                foreach (var c in plugin.scriptControllers) { if (c == null) continue; try { c.CloseUI(); } catch (Exception ex) { Note("exception", "close UI: " + ex.Message); } }

            int alive = 0, enabled = 0, total = 0, parms = 0;
            if (plugin != null && plugin.scriptControllers != null)
                foreach (var c in plugin.scriptControllers)
                {
                    total++;
                    if (c == null || c.script == null) continue;
                    alive++;
                    if (c.script.isActiveAndEnabled) enabled++;
                    try { parms += c.script.GetAllParamAndActionNames().Count; } catch { }
                }
            if (alive > 0) names = Describe(plugin);
            int sameBefore = 0;   // instances of the same script classes that the scene already had
            foreach (var s in existed) if (s != null && ("," + names.Replace(" ", "") + ",").IndexOf("," + s.GetType().Name + ",", StringComparison.Ordinal) >= 0) sameBefore++;
            int vamErr = 0, exc = 0;
            var sb = new StringBuilder();
            for (int i = errorsBefore; i < Errors.Count; i++)
            {
                if (Errors[i].IndexOf("|vam|", StringComparison.Ordinal) >= 0) vamErr++; else exc++;
                sb.AppendLine("      " + Errors[i]);
            }
            string verdict = total == 0 ? "NOT-LOADED" : alive < total ? "SCRIPTS-GONE" : enabled < alive ? "LOADED-DISABLED" : (vamErr + exc) > 0 ? "LOADED-WITH-ERRORS" : "LOADED";
            string line = string.Format(inv, "[PluginCompat] RESULT url={0} target={1} verdict={2} same_before={16} added_s={3:F1} scripts_after_s={4:F2} scripts={5} alive={6} enabled={7} params={8} ui_panels={15} prompts={9} vam_errors={10} exceptions={11} watched_s={12:F0} end_s={13:F1} classes=[{14}]",
                url, e.Target, verdict, addedAt, firstScripts, total, alive, enabled, parms, prompts, vamErr, exc, WatchSeconds, endAt, names, uiPanels, sameBefore);
            _log.LogInfo(line);
            try
            {
                File.AppendAllText(Path.Combine(ProfilerPlugin.OutDir, "plugincompat_" + DateTime.Now.ToString("yyyyMMdd", inv) + ".txt"),
                    DateTime.Now.ToString("HH:mm:ss", inv) + " " + line + Environment.NewLine + sb);
            }
            catch (Exception ex) { _log.LogWarning("[PluginCompat] result file: " + ex.Message); }
            if (sb.Length > 0) _log.LogInfo("[PluginCompat] error lines since the add (seconds after load | source | text):\n" + sb);

            // controls moved one by one (only for the classes asked for)
            if (ProbeClasses.Length > 0 && plugin != null && alive > 0)
            {
                bool wanted = false;
                foreach (var pc in ProbeClasses.Split('+')) if (pc.Trim().Length > 0 && names.IndexOf(pc.Trim(), StringComparison.OrdinalIgnoreCase) >= 0) wanted = true;
                if (wanted) yield return ProfilerPlugin.Instance.StartCoroutine(Probe(plugin, url));
            }

            // the "Remove" button of the plugin's row, so the next plugin of a batch is tested alone
            if (RemoveAfter && plugin != null)
            {
                int before = Errors.Count;
                try { pm.RemovePluginWithUID(plugin.uid); } catch (Exception ex) { Note("exception", "removing the plugin: " + ex.Message); }
                float until = Time.realtimeSinceStartup + GapSeconds;
                while (Time.realtimeSinceStartup < until) yield return null;
                int left = 0;
                try { foreach (var s in UnityEngine.Object.FindObjectsOfType<MVRScript>()) if (s != null && !existed.Contains(s) && s.manager == pm) left++; } catch { }
                string notBack = Diff(snapBefore, Snapshot());
                if (changed.Length > 0 || notBack.Length > 0) _log.LogInfo("[PluginCompat] SETTINGS after the removal of " + url + ": " + (notBack.Length == 0 ? "all back" : "NOT back: " + notBack));
                var rb = new StringBuilder();
                for (int i = before; i < Errors.Count; i++) rb.AppendLine("      " + Errors[i]);
                _log.LogInfo(string.Format(inv, "[PluginCompat] REMOVED url={0} removed_s={1:F1} scripts_left={2} errors_on_removal={3}{4}", url, Time.realtimeSinceStartup - _loadedAt - GapSeconds, left, Errors.Count - before, rb.Length > 0 ? "\n" + rb : ""));
            }
        }

        // ---------------------------------------------------------------- settings snapshot
        // What a plugin changes in VaM's own settings while it runs (seen from outside): every public value of VaM's
        // UserPreferences plus Unity's quality / time / physics values, before the add, at the end of the watch and after
        // the removal. This is how "what does GiveMeFPS override" is answered without opening it.
        private static Dictionary<string, string> Snapshot()
        {
            var inv = CultureInfo.InvariantCulture;
            var d = new Dictionary<string, string>();
            try
            {
                var up = UserPreferences.singleton;
                if (up != null)
                    foreach (var p in typeof(UserPreferences).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly))
                    {
                        if (!p.CanRead || p.GetIndexParameters().Length > 0) continue;
                        var t = p.PropertyType;
                        if (!(t.IsPrimitive || t.IsEnum || t == typeof(string))) continue;
                        try { d["pref." + p.Name] = Convert.ToString(p.GetValue(up, null), inv); } catch { }
                    }
            }
            catch { }
            try
            {
                d["quality.pixelLightCount"] = QualitySettings.pixelLightCount.ToString(inv);
                d["quality.shadows"] = QualitySettings.shadows.ToString();
                d["quality.shadowResolution"] = QualitySettings.shadowResolution.ToString();
                d["quality.shadowDistance"] = QualitySettings.shadowDistance.ToString("F1", inv);
                d["quality.antiAliasing"] = QualitySettings.antiAliasing.ToString(inv);
                d["quality.lodBias"] = QualitySettings.lodBias.ToString("F2", inv);
                d["quality.vSyncCount"] = QualitySettings.vSyncCount.ToString(inv);
                d["quality.maximumLODLevel"] = QualitySettings.maximumLODLevel.ToString(inv);
                d["quality.anisotropicFiltering"] = QualitySettings.anisotropicFiltering.ToString();
                d["quality.softParticles"] = QualitySettings.softParticles.ToString();
                d["quality.level"] = QualitySettings.GetQualityLevel().ToString(inv);
                d["app.targetFrameRate"] = Application.targetFrameRate.ToString(inv);
                d["time.fixedDeltaTime"] = Time.fixedDeltaTime.ToString("F5", inv);
                d["time.maximumDeltaTime"] = Time.maximumDeltaTime.ToString("F4", inv);
                d["time.timeScale"] = Time.timeScale.ToString("F2", inv);
                d["physics.defaultSolverIterations"] = Physics.defaultSolverIterations.ToString(inv);
                d["xr.eyeTextureResolutionScale"] = UnityEngine.XR.XRSettings.eyeTextureResolutionScale.ToString("F2", inv);
                int lights = 0, shadowed = 0, pixel = 0;
                foreach (var l in UnityEngine.Object.FindObjectsOfType<Light>()) { if (!l.isActiveAndEnabled) continue; lights++; if (l.shadows != LightShadows.None) shadowed++; if (l.renderMode == LightRenderMode.ForcePixel) pixel++; }
                d["scene.lights"] = lights + " (" + shadowed + " shadowed, " + pixel + " forced per pixel)";
                int cams = 0, fx = 0;
                foreach (var c in Camera.allCameras) { cams++; foreach (var mb in c.GetComponents<MonoBehaviour>()) if (mb != null && mb.enabled) fx++; }
                d["scene.cameras"] = cams + " (" + fx + " enabled scripts on them)";
            }
            catch { }
            return d;
        }

        private static string Diff(Dictionary<string, string> a, Dictionary<string, string> b)
        {
            var sb = new StringBuilder();
            var keys = new List<string>(b.Keys); keys.Sort(StringComparer.Ordinal);
            foreach (var k in keys)
            {
                string old; a.TryGetValue(k, out old);
                if (old != b[k]) sb.Append(sb.Length > 0 ? "; " : "").Append(k).Append(": ").Append(old ?? "-").Append(" -> ").Append(b[k]);
            }
            return sb.ToString();
        }

        // ---------------------------------------------------------------- switches of a plugin, used like a user would
        // For plugins named in ProbeClasses: every on/off switch, slider and chooser the plugin registered with VaM (what
        // its panel and VaM's trigger lists show) is moved once and put back, with a deep snapshot around each move. The
        // log then says what each control changes in VaM / Unity. Used to see what an fps plugin overrides.
        private static Dictionary<string, string> DeepSnapshot()
        {
            var inv = CultureInfo.InvariantCulture;
            var d = Snapshot();
            try
            {
                var hist = new Dictionary<string, int>();
                foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb == null || !mb.isActiveAndEnabled || mb is MVRScript) continue;
                    string n = mb.GetType().FullName;
                    int c; hist.TryGetValue(n, out c); hist[n] = c + 1;
                }
                foreach (var kv in hist) d["enabled." + kv.Key] = kv.Value.ToString(inv);
                int rend = 0, casters = 0, receive = 0;
                foreach (var r in UnityEngine.Object.FindObjectsOfType<Renderer>())
                {
                    if (!r.enabled || !r.gameObject.activeInHierarchy) continue;
                    rend++; if (r.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.Off) casters++; if (r.receiveShadows) receive++;
                }
                d["scene.renderers"] = rend + " (" + casters + " cast shadows, " + receive + " receive)";
                int ps = 0; foreach (var p in UnityEngine.Object.FindObjectsOfType<ParticleSystem>()) if (p.isPlaying) ps++;
                d["scene.particleSystemsPlaying"] = ps.ToString(inv);
                int rp = 0; foreach (var p in UnityEngine.Object.FindObjectsOfType<ReflectionProbe>()) if (p.isActiveAndEnabled) rp++;
                d["scene.reflectionProbes"] = rp.ToString(inv);
                int rb = 0, kin = 0; long iter = 0;
                foreach (var r in UnityEngine.Object.FindObjectsOfType<Rigidbody>()) { rb++; if (r.isKinematic) kin++; iter += r.solverIterations; }
                d["scene.rigidbodies"] = rb + " (" + kin + " kinematic, solver iterations sum " + iter + ")";
                int col = 0; foreach (var c in UnityEngine.Object.FindObjectsOfType<Collider>()) if (c.enabled) col++;
                d["scene.collidersEnabled"] = col.ToString(inv);
                int atomsOn = 0, atoms = 0; foreach (var a in SuperController.singleton.GetAtoms()) { atoms++; if (a.on) atomsOn++; }
                d["scene.atoms"] = atoms + " (" + atomsOn + " on)";
                d["quality.masterTextureLimit"] = QualitySettings.masterTextureLimit.ToString(inv);
                d["quality.blendWeights"] = QualitySettings.blendWeights.ToString();
                d["quality.shadowCascades"] = QualitySettings.shadowCascades.ToString(inv);
                d["quality.realtimeReflectionProbes"] = QualitySettings.realtimeReflectionProbes.ToString();
                d["quality.particleRaycastBudget"] = QualitySettings.particleRaycastBudget.ToString(inv);
                d["shader.globalMaximumLOD"] = Shader.globalMaximumLOD.ToString(inv);
                d["physics.autoSimulation"] = Physics.autoSimulation.ToString();
                d["screen"] = Screen.width + "x" + Screen.height;
                // mirrors (VaM's MirrorReflection: runtime size and the saved setting) and simulated hair (GPUTools settings)
                var mirrorField = AccessTools.Field(typeof(MirrorReflection), "textureSizeJSON");
                foreach (var m in UnityEngine.Object.FindObjectsOfType<MirrorReflection>())
                {
                    if (m == null || !m.isActiveAndEnabled) continue;
                    var js = mirrorField != null ? mirrorField.GetValue(m) as JSONStorableStringChooser : null;
                    d["mirror." + (m.containingAtom != null ? m.containingAtom.uid : m.name) + "." + m.name] = "runtime " + m.textureSize + ", setting " + (js != null ? js.val : "?");
                }
                foreach (var hs in UnityEngine.Object.FindObjectsOfType<GPUTools.Hair.Scripts.HairSettings>())
                {
                    if (hs == null || !hs.isActiveAndEnabled || hs.LODSettings == null || hs.PhysicsSettings == null) continue;
                    var at = hs.GetComponentInParent<Atom>();
                    d["hair." + (at != null ? at.uid : "-") + "." + hs.name] = string.Format(inv, "strands {0}, curve {1}, width {2:G3}, iterations {3}, weight {4:G3}",
                        hs.LODSettings.FixedDetail, hs.LODSettings.FixedDensity, hs.LODSettings.FixedWidth, hs.PhysicsSettings.Iterations, hs.PhysicsSettings.Weight);
                }
                var cam = Camera.main;
                if (cam != null) d["camera.main"] = string.Format(inv, "hdr {0} msaa {1} far {2:F0} fov {3:F0} mask {4}", cam.allowHDR, cam.allowMSAA, cam.farClipPlane, cam.fieldOfView, cam.cullingMask);
            }
            catch (Exception e) { d["snapshot.error"] = e.Message; }
            return d;
        }

        private static bool Wanted(string control)
        {
            if (ProbeOnly.Length == 0) return true;
            foreach (var p in ProbeOnly.Split('+')) if (p.Trim().Length > 0 && control.IndexOf(p.Trim(), StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static IEnumerator Probe(MVRPlugin plugin, string url)
        {
            var inv = CultureInfo.InvariantCulture;
            float stopAt = Time.realtimeSinceStartup + ProbeSeconds;
            foreach (var c in plugin.scriptControllers)
            {
                var s = c != null ? c.script : null;
                if (s == null) continue;
                string cls = s.GetType().Name;
                List<string> bools = null, floats = null, choosers = null;
                try { bools = s.GetBoolParamNames(); floats = s.GetFloatParamNames(); choosers = s.GetStringChooserParamNames(); } catch { }
                var sb = new StringBuilder();
                if (bools != null) foreach (var n in bools) { var p = s.GetBoolJSONParam(n); if (p != null) sb.Append(" [switch '" + n + "' = " + p.val + "]"); }
                if (floats != null) foreach (var n in floats) { var p = s.GetFloatJSONParam(n); if (p != null) sb.AppendFormat(inv, " [slider '{0}' = {1:G4} ({2:G4}..{3:G4})]", n, p.val, p.min, p.max); }
                if (choosers != null) foreach (var n in choosers) { var p = s.GetStringChooserJSONParam(n); if (p != null) sb.Append(" [chooser '" + n + "' = '" + p.val + "' of " + (p.choices != null ? p.choices.Count : 0) + "]"); }
                _log.LogInfo("[PluginCompat] CONTROLS of " + cls + " (" + url + "):" + sb);

                if (bools != null)
                    foreach (var n in bools)
                    {
                        if (Time.realtimeSinceStartup > stopAt) { _log.LogInfo("[PluginCompat] PROBE stopped at the time limit before switch '" + n + "'"); yield break; }
                        var p = s.GetBoolJSONParam(n);
                        if (p == null || !Wanted(n)) continue;
                        bool was = p.val;
                        var a = DeepSnapshot();
                        try { p.val = !was; } catch (Exception e) { Note("exception", "switch '" + n + "': " + e.Message); }
                        float w = Time.realtimeSinceStartup + 1.5f; while (Time.realtimeSinceStartup < w) yield return null;
                        string diff = Diff(a, DeepSnapshot());
                        try { p.val = was; } catch (Exception e) { Note("exception", "switch '" + n + "' back: " + e.Message); }
                        w = Time.realtimeSinceStartup + 1.0f; while (Time.realtimeSinceStartup < w) yield return null;
                        string back = Diff(a, DeepSnapshot());
                        _log.LogInfo("[PluginCompat] SWITCH " + cls + " '" + n + "' " + was + " -> " + !was + ": " + (diff.Length == 0 ? "no change seen" : diff) + (back.Length == 0 ? "" : " | NOT back after switching back: " + back));
                    }
                if (floats != null)
                    foreach (var n in floats)
                    {
                        if (Time.realtimeSinceStartup > stopAt) { _log.LogInfo("[PluginCompat] PROBE stopped at the time limit before slider '" + n + "'"); yield break; }
                        var p = s.GetFloatJSONParam(n);
                        if (p == null || p.max <= p.min || !Wanted(n)) continue;
                        float was = p.val;
                        var a = DeepSnapshot();
                        var res = new StringBuilder();
                        foreach (float v in new[] { p.min, p.max })
                        {
                            if (Mathf.Approximately(v, was)) continue;
                            try { p.val = v; } catch (Exception e) { Note("exception", "slider '" + n + "': " + e.Message); }
                            float w = Time.realtimeSinceStartup + 1.2f; while (Time.realtimeSinceStartup < w) yield return null;
                            string diff = Diff(a, DeepSnapshot());
                            res.AppendFormat(inv, " at {0:G4}: {1};", v, diff.Length == 0 ? "no change seen" : diff);
                        }
                        try { p.val = was; } catch (Exception e) { Note("exception", "slider '" + n + "' back: " + e.Message); }
                        float w2 = Time.realtimeSinceStartup + 1.0f; while (Time.realtimeSinceStartup < w2) yield return null;
                        string back = Diff(a, DeepSnapshot());
                        _log.LogInfo(string.Format(inv, "[PluginCompat] SLIDER {0} '{1}' (was {2:G4}):{3}{4}", cls, n, was, res, back.Length == 0 ? "" : " | NOT back: " + back));
                    }
                if (choosers != null)
                    foreach (var n in choosers)
                    {
                        if (Time.realtimeSinceStartup > stopAt) { _log.LogInfo("[PluginCompat] PROBE stopped at the time limit before chooser '" + n + "'"); yield break; }
                        var p = s.GetStringChooserJSONParam(n);
                        if (p == null || p.choices == null || p.choices.Count < 2 || p.choices.Count > 8 || !Wanted(n)) continue;
                        string was = p.val;
                        var a = DeepSnapshot();
                        var res = new StringBuilder();
                        foreach (string v in new List<string>(p.choices))
                        {
                            if (v == was) continue;
                            try { p.val = v; } catch (Exception e) { Note("exception", "chooser '" + n + "': " + e.Message); }
                            float w = Time.realtimeSinceStartup + 1.2f; while (Time.realtimeSinceStartup < w) yield return null;
                            string diff = Diff(a, DeepSnapshot());
                            res.Append(" '" + v + "': " + (diff.Length == 0 ? "no change seen" : diff) + ";");
                        }
                        try { p.val = was; } catch (Exception e) { Note("exception", "chooser '" + n + "' back: " + e.Message); }
                        float w2 = Time.realtimeSinceStartup + 1.0f; while (Time.realtimeSinceStartup < w2) yield return null;
                        string back = Diff(a, DeepSnapshot());
                        _log.LogInfo("[PluginCompat] CHOOSER " + cls + " '" + n + "' (was '" + was + "'):" + res + (back.Length == 0 ? "" : " | NOT back: " + back));
                    }
            }
        }

        private static string Describe(MVRPlugin plugin)
        {
            var sb = new StringBuilder();
            foreach (var c in plugin.scriptControllers)
            {
                if (c == null || c.script == null) continue;
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(c.script.GetType().Name);
            }
            return sb.ToString();
        }

        /// <summary>"Author.Name.latest:/path" -> the newest enabled version's id, as the file browser would give it.</summary>
        private static string ResolveLatest(string url)
        {
            int i = url.IndexOf(".latest:/", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return url;
            try
            {
                var g = FileManager.GetPackageGroup(url.Substring(0, i));
                if (g != null && g.NewestEnabledPackage != null) return g.NewestEnabledPackage.Uid + url.Substring(i + ".latest".Length);
            }
            catch { }
            return url;
        }

        private static MVRPluginManager FindManager(string target, out string where)
        {
            var sc = SuperController.singleton;
            where = target;
            if (target == "F" || target == "M")
            {
                var want = target == "F" ? DAZCharacterSelector.Gender.Female : DAZCharacterSelector.Gender.Male;
                foreach (var a in sc.GetAtoms())
                {
                    if (a == null || a.type != "Person" || !a.on) continue;
                    var sel = a.GetComponentInChildren<DAZCharacterSelector>();
                    if (sel == null || sel.gender != want) continue;
                    where = (target == "F" ? "female" : "male") + " Person '" + a.uid + "'";
                    return a.GetStorableByID("PluginManager") as MVRPluginManager;
                }
                return null;
            }
            if (target.StartsWith("Manager:", StringComparison.OrdinalIgnoreCase))
            {
                string frag = target.Substring(8).ToLowerInvariant();
                foreach (var pm in Resources.FindObjectsOfTypeAll<MVRPluginManager>())
                {
                    if (pm == null || pm.gameObject == null || !pm.gameObject.scene.IsValid()) continue;
                    string path = (PathOf(pm.transform) + "|" + pm.storeId + "|" + (pm.containingAtom != null ? pm.containingAtom.uid : "")).ToLowerInvariant();
                    if (path.Contains(frag)) { where = "plugin manager '" + PathOf(pm.transform) + "'"; return pm; }
                }
                return null;
            }
            var atom = sc.GetAtomByUid(target);
            if (atom == null) return null;
            where = atom.type + " '" + atom.uid + "'";
            return atom.GetStorableByID("PluginManager") as MVRPluginManager;
        }
    }
}
