using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using BepInEx.Configuration;
using SimpleJSON;
using UnityEngine;
using VamPerf.Shared;

namespace VamPerf.PluginManager
{
    /// <summary>
    /// Scene Studio live link (the hub; [Studio] Enabled, off by default). The hub writes BepInEx\VamPerf\studio_cmd.json
    /// { seq, scene, cmds } (.tmp + rename); polled every 100 ms while a scene is open and no load runs; each seq once; a file for another
    /// scene than the open one, or older than 5 minutes, is refused. A set / call for a plugin whose scripts do not run yet waits for
    /// them (acknowledged as done; a later failure goes to the log). Ops, each with VaM's own functions: set / call (a storable's param or action), look (VaM's
    /// appearance preset load on a Person), item (clothing / hair on or off by id), kit (PluginManager's kits + settings / actions),
    /// save (only below Saves\scene), shot (studio_shot.jpg of the desktop view). Answers: studio_ack.json { seq, done, errors },
    /// studio_state.json { scene, atoms } after every load and every applied seq.
    /// </summary>
    public partial class PluginManagerPlugin
    {
        private ConfigEntry<bool> _studioOn;
        private string _studioSeq = "";
        private DateTime _studioTime;
        private string _cmdPath;
        // the ops this build understands (studio_state.json "ops"): the hub sends newer ones only when listed
        private static readonly string[] StudioOps = { "set", "call", "on", "item", "plugin", "pluginRemove", "look", "kit", "save", "shot", "atom", "removeAtom", "portrait", "morph", "move", "body", "bodyShape", "portraitBody" };

        private void StudioInit()
        {
            _studioOn = Config.Bind("Studio", "Enabled", false, "Scene Studio live link for the VamPerf hub (off by default): the hub's edits (lights, looks, clothing, plugins, save, shot) are applied to the open scene through studio_cmd.json.");
            _paramsAfterLoad = Config.Bind("Hub", "WritePluginParams", false, "Writes the running plugins' settings to plugin_params.json 20 s after every scene load, for the VamPerf hub's plugin settings screens (off by default: a short pause and a file write after each load). The hub switches it on.");
        }

        // "loads": +1 at the end of every scene load VaM finishes (also a reload of the same scene), for the hub to catch up
        private static int _studioLoads;
        // the scene counts as there once VaM's load ended AND VamPerf Stability's load status (settle, textures: SmartLoading's cover) is
        // over: right after VaM's load a reused Person was not drawn yet and its portrait came out empty
        private static bool _studioPending;
        private void StudioAfterLoad() { _studioPending = true; _drawn.Clear(); _hubPlugins.Clear(); foreach (var pm in AtomScripts.Managers(_sharedPms)) RememberPlugins(pm); }

        // right after a load (before any kit) VaM's plugin numbers are the scene file's = the hub's
        private readonly HubPlugins<MVRPluginManager, MVRPlugin> _hubPlugins = new HubPlugins<MVRPluginManager, MVRPlugin>();
        private void RememberPlugins(MVRPluginManager pm)
        {
            var plugins = AtomScripts.Plugins(pm);
            if (plugins != null) foreach (var p in plugins) if (p != null && p.uid != null) _hubPlugins.Add(pm, p.uid, p);
        }

        // the atom's plugin manager; no atom / CoreControl = the scene's plugins
        private MVRPluginManager ManagerOf(Atom atom)
        {
            if (atom != null && atom.uid != "CoreControl") return atom.GetStorableByID("PluginManager") as MVRPluginManager;
            foreach (var m in _sharedPms) if (m != null && m.name == "ScenePluginManager") return m;
            return null;
        }

        // the plugin the hub calls "plugin#N"; null = not in the hub's scene or gone
        private MVRPlugin HubPlugin(MVRPluginManager pm, string key) { return pm != null ? _hubPlugins.Find(pm, key, AtomScripts.Plugins(pm)) : null; }

        // a plugin's settings by the hub's number ("plugin#N_Class") -> by VaM's
        private string StorableId(Atom atom, string id)
        {
            string key = StudioRules.PluginKey(id);
            var p = key != null ? HubPlugin(ManagerOf(atom), key) : null;
            return p != null ? p.uid + id.Substring(key.Length) : id;
        }
        private void StudioReady()
        {
            if (!_studioPending || AppDomain.CurrentDomain.GetData("VamPerf.Load.Active") is bool active && active) return;
            _studioPending = false; _studioLoads++;
            if (_studioOn != null && _studioOn.Value) WriteState();
        }

        private void StudioTick(float now)
        {
            StudioReady();
            // every frame (the hub's sliders): one file-time read, no allocation beyond it
            if (_studioOn == null || !_studioOn.Value) return;
            var sc = SuperController.singleton;
            if (sc == null || sc.isLoading) return;
            if (_cmdPath == null) _cmdPath = Path.Combine(VamPerfDir, "studio_cmd.json");
            if (!File.Exists(_cmdPath)) return;
            var when = File.GetLastWriteTimeUtc(_cmdPath);
            if (when == _studioTime) return;
            var fi = new FileInfo(_cmdPath);
            JSONNode cmd;
            string seq;
            try
            {
                // shared read: the hub replaces the file by rename and must never be refused
                using (var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var r = new StreamReader(fs)) cmd = JSON.Parse(r.ReadToEnd());
                if (!(cmd is JSONClass)) return; // half written (or not an object): next poll
                seq = cmd["seq"].Value;
            }
            catch (Exception) { return; } // half written or being replaced: next poll
            _studioTime = when; // only after a good read
            if (seq.Length == 0 || seq == _studioSeq) return;
            _studioSeq = seq;
            var done = new JSONArray(); var errors = new JSONArray();
            var cmds = cmd["cmds"] as JSONArray;
            if (!StudioRules.Fresh(when, DateTime.UtcNow)) Error(errors, -1, "the command file is older than 5 minutes: nothing applied");
            else if (!StudioRules.SameScene(cmd["scene"].Value, sc.LoadedSceneName)) Error(errors, -1, "the open scene is '" + sc.LoadedSceneName + "', not '" + cmd["scene"].Value + "': nothing applied");
            else if (cmds == null) Error(errors, -1, "no \"cmds\" array: nothing applied");
            else
            {
                for (int i = 0; i < cmds.Count; i++)
                {
                    string err;
                    try { err = Apply(cmds[i]); } catch (Exception e) { err = e.Message; }
                    if (err == null) done.Add(new JSONData(i)); else Error(errors, i, err);
                }
            }
            var ack = new JSONClass(); ack["seq"] = seq; ack["done"] = done; ack["errors"] = errors;
            WriteAtomic("studio_ack.json", ack.ToString(""));
            WriteState();
            Logger.LogInfo("PluginManager studio: seq " + seq + ": " + done.Count + " done, " + errors.Count + " error(s)");
        }

        private static void Error(JSONArray errors, int index, string text) { var e = new JSONClass(); e["index"].AsInt = index; e["text"] = text; errors.Add(e); }

        // null = applied; otherwise the reason
        private string Apply(JSONNode c)
        {
            var sc = SuperController.singleton;
            string op = c["op"].Value;
            if (op == "atom") return AddAtom(c);
            // atom "" = the scene's own atom CoreControl for set / call (scene plugins' settings: storable plugin#N_<Class>)
            string id = c["atom"].Value.Length == 0 && (op == "set" || op == "call") ? "CoreControl" : c["atom"].Value;
            Atom atom = id.Length > 0 ? sc.GetAtomByUid(id) : null;
            if (c["atom"].Value.Length > 0 && atom == null) return "no atom '" + c["atom"].Value + "'";
            if (atom != null) _drawn.Remove(atom); // looked at again for studio_state's "drawn"
            switch (op)
            {
                case "set":
                case "call":
                    {
                        string key = StudioRules.PluginKey(c["storable"].Value);
                        var pm = key != null ? ManagerOf(atom) : null;
                        var plugin = HubPlugin(pm, key);
                        if (plugin == null || (!_waiting.Has(plugin) && StateOf(pm, plugin) == PluginState.Runs)) return SetOrCall(atom, c);
                        Wait(pm, plugin, why =>
                        {
                            string err;
                            try { err = why ?? SetOrCall(atom, c); } catch (Exception e) { err = e.Message; }
                            if (err != null) Logger.LogWarning("PluginManager studio: " + op + " " + c["storable"].Value + " " + (op == "call" ? c["action"].Value : c["param"].Value) + " on '" + atom.uid + "' not applied: " + err);
                        });
                        return null;
                    }
                case "look":
                    {
                        if (atom == null || atom.type != "Person") return "look needs a Person";
                        // shortcut: legacy .json looks are not loaded live (VaM's appearance presets are .vap); press Play for those
                        if (!c["file"].Value.EndsWith(".vap", System.StringComparison.OrdinalIgnoreCase)) return "only .vap appearance presets load live";
                        var a = AppearancePresets(atom);
                        if (a == null) return "VaM's appearance presets not found";
                        a.actionCallback(c["file"].Value.Replace('\\', '/'));
                        return null;
                    }
                case "item":
                    {
                        var sel = atom != null ? atom.GetComponentInChildren<DAZCharacterSelector>(true) : null;
                        if (sel == null) return "item needs a Person";
                        bool on = c["on"].AsBool;
                        if (c["kind"].Value == "hair") sel.SetActiveHairItem(c["id"].Value, on);
                        else if (c["kind"].Value == "clothing") sel.SetActiveClothingItem(c["id"].Value, on);
                        else return "kind must be clothing or hair";
                        return null;
                    }
                case "kit":
                    {
                        string kit = c["kit"].Value, target = c["target"].Value;
                        if (kit.Length == 0) return "no kit";
                        if (target == "scene") { if (!AddSceneKit(kit)) return "scene kit not added (see the log)"; QueueSettings(kit, PresetsFile(kit), new[] { ManagerNamed("ScenePluginManager") }, c); return null; }
                        if (target == "session") { if (!AddSessionKit(kit)) return "session kit not added (see the log)"; QueueSettings(kit, PresetsFile(kit), new[] { ManagerNamed("SessionPluginManager") }, c); return null; }
                        var p = sc.GetAtomByUid(target);
                        if (p == null) return "no atom '" + target + "'";
                        if (!AddKit(p, KitRel + "/" + KitFiles.FileName(kit))) return "kit not added (see the log)";
                        var mine = new List<MVRPluginManager>(); foreach (var m in p.GetComponentsInChildren<MVRPluginManager>(true)) if (m.containingAtom == p) mine.Add(m);
                        QueueSettings(kit, Path.Combine(KitFolder(), KitFiles.FileName(kit).Replace('/', '\\')), mine.ToArray(), c);
                        return null;
                    }
                case "save":
                    {
                        string path = StudioRules.SavePath(c["file"].Value);
                        if (path == null) return "save only to a .json below Saves\\scene (relative, no '..')";
                        string full = Path.Combine(Directory.GetCurrentDirectory(), path);
                        if (File.Exists(full)) return "not saved: '" + path + "' exists already (an existing scene is never replaced)";
                        Directory.CreateDirectory(Path.GetDirectoryName(full));
                        sc.Save(path);
                        StartCoroutine(EndSaveScreenshot()); // VaM then waits for the user to take its thumbnail: take it now
                        return StudioRules.WholeScene(File.Exists(full) ? File.ReadAllText(full) : null) ? null : "not saved: VaM did not write '" + path + "' completely (see VaM's error log)"; // VaM only logs a failed save
                    }
                case "shot":
                    {
                        int w = Mathf.Clamp(c["w"].AsInt > 0 ? c["w"].AsInt : 1280, 64, 3840), h = Mathf.Clamp(c["h"].AsInt > 0 ? c["h"].AsInt : 720, 64, 2160);
                        StartCoroutine(Shot(w, h, "studio_shot.jpg", null, null, 0f));
                        return null;
                    }
                case "morph":
                    {
                        var sel = atom != null ? atom.GetComponentInChildren<DAZCharacterSelector>(true) : null;
                        if (sel == null) return "morph needs a Person";
                        float v;
                        if (!float.TryParse(c["value"].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v)) return "value is not a number";
                        // as VaM's scene restore: by uid (normalized), then by name; this gender's morphs first
                        string uid = c["uid"].Value.Length > 0 ? MVR.FileManagement.FileManager.NormalizeID(c["uid"].Value) : null, name = c["name"].Value;
                        DAZMorph m = null;
                        foreach (var ui in new[] { sel.morphsControlUI, sel.morphsControlUIOtherGender })
                        {
                            if (ui == null || m != null) continue;
                            if (uid != null) m = ui.GetMorphByUid(uid);
                            if (m == null && name.Length > 0) m = ui.GetMorphByDisplayName(name);
                        }
                        if (m == null) return "morph '" + (uid ?? name) + "' not found on '" + atom.uid + "'";
                        m.morphValueAdjustLimits = v;
                        return null;
                    }
                case "move":
                    {
                        if (atom == null || atom.mainController == null) return "move needs an atom with a main control";
                        var t = atom.mainController.transform;
                        t.SetPositionAndRotation(new Vector3(c["x"].AsFloat, c["y"].AsFloat, c["z"].AsFloat), Quaternion.Euler(c["rx"].AsFloat, c["ry"].AsFloat, c["rz"].AsFloat));
                        return null;
                    }
                case "removeAtom":
                    if (atom == null) return "removeAtom needs an atom";
                    sc.RemoveAtom(atom);
                    return null;
                case "body":
                    if (atom == null) return "body: no atom";
                    // tex:0 = shape only (hub: slider drags), allowed once this atom had a full snapshot in this VaM session
                    bool shape = c["tex"].Value == "0" && _bodyFull.Contains(atom.uid);
                    return Body(atom, shape ? 0 : c["tex"].AsInt > 0 ? Math.Min(4096, c["tex"].AsInt) : 1024);
                case "portrait":
                    {
                        if (atom == null || atom.type != "Person") return "portrait needs a Person";
                        var head = atom.GetStorableByID("headControl") as FreeControllerV3;
                        if (head == null) return "the Person's head was not found";
                        // the head control sits where the user sees the head (the head body / eye bones VaM keeps of a reused
                        // Person's old character can sit on an unposed rig at the origin: the portrait looked at the floor)
                        var ht = head.transform;
                        Vector3 hp = ht.position;
                        Transform l = null, r = null; float dl = 0.09f, dr = 0.09f; // nearest eye bones within 30 cm of the head control
                        foreach (var tr in atom.GetComponentsInChildren<Transform>(false))
                        {
                            float d = (tr.position - hp).sqrMagnitude;
                            if (tr.name == "lEye" && d < dl) { l = tr; dl = d; } else if (tr.name == "rEye" && d < dr) { r = tr; dr = d; }
                        }
                        Vector3 eyes = l != null && r != null ? (l.position + r.position) * 0.5f : hp + ht.up * 0.07f + ht.forward * 0.08f;
                        Vector3 face = l != null && r != null ? eyes - hp : ht.forward;
                        Logger.LogInfo("PluginManager studio portrait '" + atom.uid + "': head control " + hp.ToString("F2") + ", eyes " + (l != null && r != null ? eyes.ToString("F2") : "not found (from the head control)") + ", face " + face.ToString("F2"));
                        face.y = 0f; // a level look at the face
                        if (face.sqrMagnitude < 1e-6f) return "the face direction was not found";
                        Vector3 pos = eyes + face.normalized * 0.5f + Vector3.down * 0.03f;
                        int pw = Mathf.Clamp(c["w"].AsInt > 0 ? c["w"].AsInt : 256, 64, 1024), ph = Mathf.Clamp(c["h"].AsInt > 0 ? c["h"].AsInt : 256, 64, 1024);
                        if (c["frame"].Value == "body")
                        {
                            // head to feet from the front, camera at eye height looking at the body's middle (feet = the lower foot control)
                            var lf = atom.GetStorableByID("lFootControl") as FreeControllerV3; var rf = atom.GetStorableByID("rFootControl") as FreeControllerV3;
                            float feet = lf != null && rf != null ? Mathf.Min(lf.transform.position.y, rf.transform.position.y) - 0.08f : atom.mainController != null ? atom.mainController.transform.position.y : eyes.y - 1.6f;
                            float top = eyes.y + 0.15f, half = (top - feet) * 0.5f * 1.08f;
                            if (half < 0.2f) return "the Person's feet were not found below the head";
                            var mid = new Vector3(eyes.x, (top + feet) * 0.5f, eyes.z);
                            const float bodyFov = 30f;
                            float dist = half / Mathf.Tan(bodyFov * 0.5f * Mathf.Deg2Rad);
                            var bpos = mid + face.normalized * dist; bpos.y = eyes.y;
                            // near plane 45 cm in front of the body centre: a Person standing between camera and target is clipped (hub, Scene A: the other Person in front of her)
                            StartCoroutine(Shot(pw, ph, "studio_portrait_" + SafeName(atom.uid) + ".jpg", bpos, mid, bodyFov, Mathf.Max(0.05f, (bpos - mid).magnitude - 0.45f)));
                            Logger.LogInfo("PluginManager studio portrait (body) '" + atom.uid + "': feet " + feet.ToString("F2") + " .. top " + top.ToString("F2") + ", camera " + bpos.ToString("F2") + " at " + dist.ToString("F2") + " m");
                            return null;
                        }
                        StartCoroutine(Shot(pw, ph, "studio_portrait_" + SafeName(atom.uid) + ".jpg", pos, eyes + Vector3.down * 0.03f, 35f));
                        Logger.LogInfo("PluginManager studio portrait '" + atom.uid + "': camera " + pos.ToString("F2") + " looking " + ((eyes + Vector3.down * 0.03f) - pos).normalized.ToString("F2") + ", near plane " + Mathf.Max(0.05f, (pos - eyes).magnitude * 0.6f).ToString("F2"));
                        if (c["debug"].AsBool) // a wide shot from further back (one Person's portrait showed only the floor)
                            StartCoroutine(Shot(512, 512, "studio_portrait_" + SafeName(atom.uid) + "_wide.jpg", eyes + face.normalized * 1.5f + Vector3.up * 0.2f, eyes, 90f));
                        return null;
                    }
                case "on":
                    if (atom == null) return "on needs an atom";
                    atom.SetOn(c["on"].AsBool);
                    return null;
                case "plugin":
                case "pluginRemove":
                    {
                        // atom "" = the scene's plugins (CoreControl's ScenePluginManager)
                        MVRPluginManager pm = ManagerOf(atom);
                        if (pm == null) return "no plugin manager on '" + c["atom"].Value + "'";
                        if (op == "pluginRemove")
                        {
                            var old = HubPlugin(pm, c["key"].Value);
                            if (old == null) return "'" + c["key"].Value + "' on '" + c["atom"].Value + "' is not a plugin VaM loaded from this scene: nothing removed (load the scene again to see the change)";
                            pm.RemovePluginWithUID(old.uid);
                            return null;
                        }
                        if (!PluginCatalog.IsPluginFile(c["url"].Value)) return "url is not a plugin file under Custom/Scripts";
                        var p = pm.CreatePlugin();
                        if (c["key"].Value.Length > 0) _hubPlugins.Add(pm, c["key"].Value, p);
                        p.pluginURLJSON.val = ResolveLatest(c["url"].Value);
                        // the hub's settings for it come right behind: they wait for its scripts' own start (VaM may ask the user first)
                        Wait(pm, p, why => Logger.LogInfo("PluginManager studio: " + p.uid + " " + p.pluginURLJSON.val + (why == null ? " runs" : " does not run: " + why)));
                        return null;
                    }
                default: return "op '" + op + "' not known";
            }
        }

        private string SetOrCall(Atom atom, JSONNode c)
        {
            var st = atom != null ? atom.GetStorableByID(StorableId(atom, c["storable"].Value)) : null;
            if (st == null) return "no storable '" + c["storable"].Value + "' on '" + c["atom"].Value + "'";
            if (c["op"].Value == "call") { if (!st.GetActionNames().Contains(c["action"].Value)) return "no action '" + c["action"].Value + "'"; st.CallAction(c["action"].Value); return null; }
            return SetParam(st, c["param"].Value, c["value"].Value) ? null : "param '" + c["param"].Value + "' not found or value not valid";
        }

        private static JSONStorableActionPresetFilePath AppearancePresets(Atom atom)
        {
            if (atom.presetManagerControls == null || _pmField == null) return null;
            foreach (var c in atom.presetManagerControls)
            {
                var pm = c != null ? _pmField.GetValue(c) as MeshVR.PresetManager : null;
                if (pm != null && pm.storeFolderName == "Appearance") return c.GetPresetFilePathAction("LoadPresetWithPath");
            }
            return null;
        }

        // the desktop view, at the end of the frame (VaM queues the skin with DrawMesh: a camera rendered earlier shows no Person)
        private IEnumerator Shot(int w, int h, string name, Vector3? pos, Vector3? lookAt, float fov, float near = -1f)
        {
            yield return new WaitForEndOfFrame();
            var sc = SuperController.singleton;
            var src = sc != null && sc.MonitorCenterCamera != null ? sc.MonitorCenterCamera : Camera.main;
            if (src == null) { Logger.LogWarning("PluginManager studio: no camera for the shot"); yield break; }
            var go = new GameObject("VamPerfStudioShot"); var cam = go.AddComponent<Camera>();
            var rt = RenderTexture.GetTemporary(w, h, 24);
            var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
            try
            {
                cam.CopyFrom(src); cam.enabled = false; cam.targetTexture = rt; cam.aspect = (float)w / h;
                cam.cullingMask = src.cullingMask & SceneOnlyMask();
                if (pos.HasValue) { cam.transform.position = pos.Value; cam.transform.LookAt(lookAt.Value); cam.fieldOfView = fov; cam.nearClipPlane = near > 0f ? near : Mathf.Max(0.05f, (pos.Value - lookAt.Value).magnitude * 0.6f); } // portrait: whatever stands between camera and face (Scene A: the other Person 0.6 m in front of him) is clipped // VaM's menus, HUD and our panels are not in the picture
                cam.Render();
                var prev = RenderTexture.active; RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, w, h), 0, 0); tex.Apply();
                RenderTexture.active = prev;
                byte[] jpg = tex.EncodeToJPG(90);
                string file = Path.Combine(VamPerfDir, name), tmp = file + ".tmp";
                File.WriteAllBytes(tmp, jpg);
                if (File.Exists(file)) File.Delete(file);
                File.Move(tmp, file);
            }
            catch (Exception e) { Logger.LogWarning("PluginManager studio: shot failed: " + e.Message); }
            finally { cam.targetTexture = null; RenderTexture.ReleaseTemporary(rt); Destroy(tex); Destroy(go); }
        }

        // SmartLoading's rule for its shots: no UI / HUD / loading / controller / handle layers
        private static int SceneOnlyMask()
        {
            int keep = ~0;
            for (int i = 0; i < 32; i++)
            {
                string l = (LayerMask.LayerToName(i) ?? "").ToLowerInvariant();
                if (i == 5 || l.Contains("ui") || l.Contains("hud") || l.Contains("loading") || l.Contains("controller") || l.Contains("handle")) keep &= ~(1 << i);
            }
            return keep;
        }

        // VaM's own SaveInternal ends with DoSaveScreenshot (select mode "SaveScreenshot", the user aims and clicks); its own
        // ProcessSaveScreenshot(force) takes the thumbnail and leaves that mode, as VaM does when a hi-res shot ends in that mode
        private IEnumerator EndSaveScreenshot()
        {
            yield return null; yield return new WaitForEndOfFrame(); // the screenshot camera has rendered once
            var sc = SuperController.singleton;
            try
            {
                var mode = HarmonyLib.AccessTools.Field(typeof(SuperController), "selectMode");
                if (sc != null && mode != null && mode.GetValue(sc).ToString() == "SaveScreenshot")
                    HarmonyLib.AccessTools.Method(typeof(SuperController), "ProcessSaveScreenshot").Invoke(sc, new object[] { true });
            }
            catch (Exception e) { Logger.LogWarning("PluginManager studio: VaM's save screenshot not ended: " + e.Message); }
        }

        private static string SafeName(string s)
        {
            var bad = Path.GetInvalidFileNameChars(); var b = new System.Text.StringBuilder(s);
            for (int i = 0; i < b.Length; i++) if (Array.IndexOf(bad, b[i]) >= 0) b[i] = '_';
            return b.ToString();
        }

        // { op: "atom", atom: id, type, json: the atom's scene entry }: VaM's own add, then the restore steps a scene load runs for an atom
        private string AddAtom(JSONNode c)
        {
            var sc = SuperController.singleton;
            string id = c["atom"].Value, type = c["type"].Value;
            var json = c["json"] as JSONClass;
            if (id.Length == 0 || type.Length == 0 || json == null) return "atom needs atom, type and json";
            if (sc.GetAtomByUid(id) != null) return "an atom '" + id + "' exists already";
            json["id"] = id;
            StartCoroutine(AddAtomCo(id, type, json));
            return null; // added over the next frames; studio_state.json lists it when it is there
        }

        private IEnumerator AddAtomCo(string id, string type, JSONClass json)
        {
            var sc = SuperController.singleton;
            yield return StartCoroutine(sc.AddAtomByType(type, id));
            var a = sc.GetAtomByUid(id);
            if (a == null) { Logger.LogWarning("PluginManager studio: atom '" + id + "' (" + type + ") was not added"); yield break; }
            try { a.RestoreTransform(json); a.RestoreParentAtom(json); a.Restore(json); a.LateRestore(json); a.PostRestore(); }
            catch (Exception e) { Logger.LogWarning("PluginManager studio: atom '" + id + "' added, restore failed: " + e.Message); }
            RememberPlugins(ManagerOf(a));
            WriteState();
        }

        // "drawn" walks an atom's renderers: once after a load, again when a command touched the atom, and every 10 s for an atom that drew
        // nothing (a custom asset may arrive late); not every atom after every command file (a slider move)
        private readonly Dictionary<Atom, bool> _drawn = new Dictionary<Atom, bool>();
        private float _drawnAt;
        private bool Drawn(Atom a, bool again) { bool d; if (!_drawn.TryGetValue(a, out d) || (again && !d)) _drawn[a] = d = AtomDrawn(a); return d; }

        private void WriteState()
        {
            var sc = SuperController.singleton;
            if (sc == null) return;
            bool again = Time.realtimeSinceStartup - _drawnAt > 10f;
            if (again) _drawnAt = Time.realtimeSinceStartup;
            var st = new JSONClass(); st["scene"] = sc.LoadedSceneName ?? ""; st["loads"].AsInt = _studioLoads;
            var atoms = new JSONArray();
            foreach (var a in sc.GetAtoms()) { if (a == null) continue; var o = new JSONClass(); o["id"] = a.uid; o["type"] = a.type; o["on"].AsBool = a.on; o["drawn"].AsBool = Drawn(a, again); atoms.Add(o); }
            st["atoms"] = atoms;
            var ops = new JSONArray(); foreach (var o in StudioOps) ops.Add(o); st["ops"] = ops;
            WriteAtomic("studio_state.json", st.ToString(""));
        }

        private void WriteAtomic(string name, string text)
        {
            try
            {
                Directory.CreateDirectory(VamPerfDir);
                string file = Path.Combine(VamPerfDir, name), tmp = file + ".tmp";
                File.WriteAllText(tmp, text);
                if (File.Exists(file)) File.Delete(file);
                File.Move(tmp, file);
            }
            catch (Exception e) { Logger.LogWarning("PluginManager studio: " + name + " not written: " + e.Message); }
        }
    }
}
