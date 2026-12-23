using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using SimpleJSON;
using UnityEngine;
using VamPerf.PackageIndex;

namespace VamPerf.LivingCharacter
{
    /// <summary>
    /// Small signs of life for every Person that has none of its own: eye fixations, saccades and glances on top of VaM's
    /// own "eyes look at", natural blink timing and shape through VaM's own eyelids, breathing through built-in morphs.
    /// The motion comes from a model that knows nothing of Unity (LifeModel.cs, unit-tested); PersonLife.cs maps it onto a
    /// Person through VaM's own runtime fields. One patch of VaM's code: before VaM writes a Person's morph values out (scene
    /// save, look preset, an autosave) the breath is taken off them, so nothing of it is ever stored. A Person that runs a
    /// plugin for the same job (class or plugin name contains one of the [StandDown] words) is left to that plugin.
    /// Off by default.
    /// </summary>
    [BepInPlugin(Guid, "VamPerf LivingCharacter", "0.9.2")]
    public class LivingCharacterPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.livingcharacter";
        private ConfigEntry<bool> _eyes, _blink, _breath, _headPart, _glanceOthers;
        private readonly List<Vector3> _faces = new List<Vector3>();
        private readonly List<PersonLife> _faceOf = new List<PersonLife>();
        private ConfigEntry<float> _headMotion, _headShare;
        private ConfigEntry<string> _testHead;
        private float _headTestYaw = float.NaN, _headTestPitch = float.NaN, _testExertion = float.NaN;
        private ConfigEntry<string> _testEx, _testTurn, _testMorph, _headWords;
        private float _morphTest = float.NaN;
        private ConfigEntry<float> _testAnim;
        private float _turned = float.NaN;
        private ConfigEntry<float> _eyeScale, _lookSpeed, _blinksPerMinute, _breathStrength, _breathsPerMinute, _logEvery;
        private ConfigEntry<string> _morphs, _eyeWords, _blinkWords, _breathWords, _testEyes, _testBreath, _testBlink;
        private ConfigEntry<string> _testSave, _testJoint;
        private int _savesDone;
        private Harmony _harmony;
        private static LivingCharacterPlugin _instance;
        private bool _breathSafe;
        private readonly List<PersonLife> _persons = new List<PersonLife>();
        private readonly LifeParams _params = new LifeParams();
        private float _nextScan, _nextLog, _loadedAt = -1f;
        private bool _on, _wasLoading;
        private VamPerf.Shared.ModuleStatus _status;   // hub: BepInEx\VamPerf\status\LivingCharacter.json

        private void Awake()
        {
            _status = new VamPerf.Shared.ModuleStatus("LivingCharacter", Info.Metadata.Version.ToString());
            if (!Config.Bind("General", "Enabled", false, "Turn LivingCharacter on/off (needs a restart of VaM). Off = nothing is touched.").Value)
            {
                Logger.LogInfo("LivingCharacter disabled in config.");
                _status.Set(VamPerf.Shared.ModuleStatus.Off, "Switched off in its settings.");
                return;
            }
            _eyes = Config.Bind("Parts", "Eyes", true, "Eye fixations, saccades, short glances away and tiny corrections, on top of where VaM's own 'eyes look at' setting points. Not while that setting is None.");
            _blink = Config.Bind("Parts", "Blink", true, "Natural blink timing and shape (fast close, slower open, now and then a double blink, a blink with a large glance) through VaM's own eyelids. Only while VaM's own 'Blink' is ticked for the Person.");
            _breath = Config.Bind("Parts", "Breathing", true, "Breathing through built-in morphs ([Breathing] Morphs). Does nothing while that list is empty.");
            _headPart = Config.Bind("Parts", "Head", false, "The head takes a share of large glances and is never perfectly still (a slight restlessness, a tiny nod with the breath). Set as the target of the joint with which VaM's head control pulls the head, so the control itself (poses, animations, recordings, saves) is never touched; only while that control's rotation is On and it is not possessed. Off until its look is checked.");
            _headMotion = Config.Bind("Head", "Motion", 1f, new ConfigDescription("Size of the head's own movement (1 = about 0.4 degrees of restlessness).", new AcceptableValueRange<float>(0f, 3f)));
            _headShare = Config.Bind("Head", "GlanceShare", 0.3f, new ConfigDescription("How much of a glance of more than 10 degrees the head takes (the eyes do the rest).", new AcceptableValueRange<float>(0f, 0.6f)));
            _testEx = Config.Bind("Test", "ExertionSteps", "", "Test: 'seconds:level+...' = this exertion (0..1) for every Person from these seconds after a scene load instead of the published one ('seconds:off' = the published one again).");
            _testAnim = Config.Bind("Test", "HeadAnimationDegrees", 0f, "Test: every frame the head control of each Person is written with a slow swing of this many degrees (8 s period), as an animation would; the state line then also shows the control's rotation (ours never changes it).");
            _testMorph = Config.Bind("Test", "MorphValueSteps", "", "Test: 'seconds:value+...' = every breathing morph is set to this value at these seconds after a scene load, as the user's slider or a preset would.");
            _testTurn = Config.Bind("Test", "BodyTurnSteps", "", "Test: 'seconds:degrees+...' = each Person is turned by this many degrees about the vertical axis at these seconds after a scene load (the head control's parent moves).");
            _testHead = Config.Bind("Test", "HeadSteps", "", "Test: 'seconds:yaw:pitch+...' = fixed head offsets in degrees from these seconds after a scene load (yaw + = the Person's left, pitch + = up; 'seconds:off' = the model again).");
            _glanceOthers = Config.Bind("Eyes", "GlanceAtOthers", true, "About half of the glances away go to the nearest other Person's face (within 3 m and 40 degrees of where the eyes look), the rest somewhere random.");
            _eyeScale = Config.Bind("Eyes", "Liveliness", 1f, new ConfigDescription("Size of the eye movements (1 = as measured on people; 0.5 = calmer).", new AcceptableValueRange<float>(0.1f, 2f)));
            _lookSpeed = Config.Bind("Eyes", "LookSpeed", 40f, new ConfigDescription("VaM's eye 'look speed' while this part drives the eyes (VaM's own value is used if it is higher; given back afterwards). A saccade takes 20-80 ms, VaM's default speed would smear it.", new AcceptableValueRange<float>(5f, 200f)));
            _blinksPerMinute = Config.Bind("Blink", "PerMinute", 15f, new ConfigDescription("Blinks per minute at rest.", new AcceptableValueRange<float>(4f, 40f)));
            _breathStrength = Config.Bind("Breathing", "Strength", 1f, new ConfigDescription("Size of the breathing motion (0 = none).", new AcceptableValueRange<float>(0f, 3f)));
            _breathsPerMinute = Config.Bind("Breathing", "PerMinute", 13f, new ConfigDescription("Breaths per minute at rest.", new AcceptableValueRange<float>(6f, 30f)));
            _morphs = Config.Bind("Breathing", "Morphs", "Ribcage Size:0.18:chest;Sternum Depth:0.15:chest;Stomach Depth:0.05:belly;Nostrils Flare:0.3:nostrils", "Built-in morphs that carry the breath: 'name:amount:part' joined by ';' (part = chest, belly, shoulders or nostrils; name as VaM's morph list shows it). A morph a Person does not have is skipped.");
            _eyeWords = Config.Bind("StandDown", "EyeScripts", "Gaze,Glance,Saccade,EyeTarget", "A Person with a plugin whose name contains one of these words keeps its eyes to that plugin.");
            _blinkWords = Config.Bind("StandDown", "BlinkScripts", "Blink,Gaze,Glance", "The same for blinking.");
            _breathWords = Config.Bind("StandDown", "BreathScripts", "Breath", "The same for breathing.");
            _headWords = Config.Bind("StandDown", "HeadScripts", "Gaze,Glance,Embody,Passenger,HeadControl", "The same for the head part (plugins that turn the head or put the viewer into it).");
            _logEvery = Config.Bind("Debug", "LogStateSeconds", 0f, "Log every so many seconds what each Person gets (0 = off).");
            _testEyes = Config.Bind("Test", "EyeOffsetSteps", "", "Test: 'seconds:yaw:pitch+...' = fixed eye offsets in degrees from these seconds after a scene load (yaw + = the Person's left, pitch + = up; 'seconds:off' = the model again).");
            _testBreath = Config.Bind("Test", "BreathSteps", "", "Test: 'seconds:level+...' = the breath held at this level (0..1) from these seconds after a scene load ('seconds:off' = the model again).");
            _testBlink = Config.Bind("Test", "BlinkSteps", "", "Test: 'seconds:level+...' = the lids held at this blink weight (0 = open .. 1 = closed) from these seconds after a scene load ('seconds:off' = the model again).");
            _testSave = Config.Bind("Test", "SaveCheckAfterSeconds", "", "Test: at these seconds after a scene load (list with / or ,), ask VaM for every Person's stored data (as a save does) and log what it holds for the breathing morphs and the head control.");
            _testJoint = Config.Bind("Test", "HeadJointSteps", "", "Test: 'seconds:axis:degrees+...' = the head joint's target turned about ONE of its own axes (0, 1 or 2) by this many degrees from these seconds after a scene load, to find which axis turns the head which way ('seconds:off' = normal again).");
            Config.SettingChanged += (s, a) => Apply();
            Apply();
            // the one patch: VaM's own writer of a Person's morphs (DAZCharacterSelector.GetJSON). Without it the breathing part stays off.
            _instance = this;
            try
            {
                Compat.Check(Logger);
                var m = Compat.Find(Logger, typeof(DAZCharacterSelector), "GetJSON", typeof(JSONClass), typeof(bool), typeof(bool), typeof(bool));
                if (m != null)
                {
                    _harmony = new Harmony(Guid);
                    _harmony.Patch(m, prefix: new HarmonyMethod(typeof(LivingCharacterPlugin).GetMethod(nameof(BeforeMorphsWritten), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)));
                    _breathSafe = true;
                }
            }
            catch (Exception e) { Logger.LogWarning("patch of VaM's morph writer failed: " + e.Message); }
            Apply();
            if (!_breathSafe) Logger.LogWarning("VaM's writer of a Person's morphs is not as expected: the Breathing part stays off (a breath could end up in a saved scene).");
            if (!PersonLife.BlinkFields()) Logger.LogWarning("VaM's eyelid control does not have the expected fields (another build of VaM?): the Blink part stays off.");
            _on = true;
            Parts();
            _status.Set(VamPerf.Shared.ModuleStatus.Running);
            Config.SettingChanged += (s, a) => Parts();
            Logger.LogInfo("LivingCharacter on: eyes " + OnOff(_eyes.Value) + ", blink " + OnOff(_blink.Value) + ", breathing " + OnOff(_breath.Value) + (_morphs.Value.Trim() == "" ? " (no morphs set)" : ""));
        }

        private static string OnOff(bool b) { return b ? "on" : "off"; }

        // part states for the hub (per Person stand-downs for other plugins are in the log, not here)
        private void Parts()
        {
            const string on = VamPerf.Shared.ModuleStatus.Running, off = VamPerf.Shared.ModuleStatus.Off, down = VamPerf.Shared.ModuleStatus.StoodDown;
            _status.Part("Eyes", _eyes.Value ? on : off);
            if (!_blink.Value) _status.Part("Blink", off); else if (!PersonLife.BlinkFields()) _status.Part("Blink", down, "VaM's eyelid control is not as expected (another VaM build?)."); else _status.Part("Blink", on);
            if (!_breath.Value) _status.Part("Breathing", off); else if (!_breathSafe) _status.Part("Breathing", down, "VaM's morph writer is not as expected: a breath could end up in a saved scene."); else _status.Part("Breathing", on, _morphs.Value.Trim() == "" ? "No morphs set in [Breathing] Morphs." : "");
            _status.Part("Head", _headPart.Value ? on : off);
        }

        private void Apply()
        {
            // without the Head part the model gives nothing to the head (the eyes then make the whole glance)
            var d = new LifeParams();
            bool head = _headPart.Value;
            _params.HeadShare = head ? _headShare.Value : 0.0;
            _params.HeadMicroYawDeg = head ? d.HeadMicroYawDeg : 0.0; _params.HeadMicroPitchDeg = head ? d.HeadMicroPitchDeg : 0.0; _params.HeadMicroRollDeg = head ? d.HeadMicroRollDeg : 0.0;
            _params.BlinkMeanInterval = 60.0 / Math.Max(1.0, _blinksPerMinute.Value);
            _params.BreathsPerMinRest = _breathsPerMinute.Value;
        }

        // VaM is about to write this Person's morph values (save, preset, autosave): take the breath off them; the next frame adds it again
        private static void BeforeMorphsWritten(DAZCharacterSelector __instance)
        {
            var self = _instance;
            if (self == null || __instance == null) return;
            try
            {
                Atom atom = __instance.containingAtom;
                foreach (var p in self._persons) if (p.Alive && p.Atom == atom) p.ReleaseBreath();
            }
            catch (Exception e) { self.PrefixFailed("morphs", e); }
        }

        // a failure right before VaM writes something out: said once (VaM's writer itself goes on untouched)
        private bool _prefixWarned;
        private void PrefixFailed(string what, Exception e)
        {
            if (_prefixWarned) return;
            _prefixWarned = true;
            Logger.LogWarning("could not take our part off the " + what + " before VaM wrote them out: " + e.Message);
        }

        // test: what a save would store for the breathing morphs, asked from VaM's own writer while a breath is held
        private bool _saveChecked;
        private void SaveCheck()
        {
            if (_loadedAt < 0f || (_testSave.Value ?? "").Trim() == "") return;
            if (_saveChecked) { _saveChecked = false; _savesDone = 0; }   // reset at the end of a load (see Update)
            string[] times = _testSave.Value.Split(',', '/');
            float at;
            if (_savesDone >= times.Length || !float.TryParse(times[_savesDone].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out at)) return;
            if (Time.realtimeSinceStartup - _loadedAt < at) return;
            _savesDone++;
            Logger.LogInfo("save check at " + at.ToString("0") + " s after the load:");
            foreach (var p in _persons)
            {
                if (!p.Alive) continue;
                var sel = p.Atom.GetComponentInChildren<DAZCharacterSelector>();
                if (sel == null) continue;
                float before = p.BreathAdded();
                string text = sel.GetJSON(true, true, true).ToString();
                int found = 0; string hits = "";
                foreach (var m in p.BreathMorphs())
                {
                    if (m == null) continue;
                    foreach (string key in new[] { "\"" + m.morphName + "\"", "\"" + m.displayName + "\"" })
                    {
                        int i = text.IndexOf(key, StringComparison.Ordinal);
                        if (i < 0) continue;
                        found++; hits += " ..." + text.Substring(Math.Max(0, i - 40), Math.Min(120, text.Length - Math.Max(0, i - 40))).Replace("\n", " ").Replace("\r", "") + "...";
                        break;
                    }
                }
                Logger.LogInfo("save check '" + p.Atom.uid + "': breath in the morphs before VaM's writer ran " + before.ToString("0.0000") + ", right after " + p.BreathAdded().ToString("0.0000") +
                    "; breathing morphs named in the stored data: " + found + hits);
                if (p.Head != null)
                {
                    Vector3 before2 = p.Head.transform.eulerAngles;
                    var stored = p.Head.GetJSON(true, true, true)["rotation"];
                    Logger.LogInfo("save check '" + p.Atom.uid + "': head control rotation (never ours to change) before VaM's writer ran (" + before2.x.ToString("0.00") + ", " + before2.y.ToString("0.00") + ", " + before2.z.ToString("0.00") +
                        "), stored (" + (stored != null ? stored["x"].Value + ", " + stored["y"].Value + ", " + stored["z"].Value : "local / none") + "), right after (" +
                        p.Head.transform.eulerAngles.x.ToString("0.00") + ", " + p.Head.transform.eulerAngles.y.ToString("0.00") + ", " + p.Head.transform.eulerAngles.z.ToString("0.00") + ")");
                }
            }
        }

        private static bool Has(string text, string words)
        {
            foreach (string w in (words ?? "").Split(','))
            {
                string t = w.Trim();
                if (t != "" && text.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        // every second: who is in the scene, and which Person has a plugin for one of the jobs
        private void Scan()
        {
            var sc = SuperController.singleton;
            if (sc == null) return;
            // gone, or taken out of the scene into VaM's pool (still an object, no longer one of the scene's atoms): given back and forgotten
            var inScene = new HashSet<Atom>(sc.GetAtoms());
            for (int i = _persons.Count - 1; i >= 0; i--)
            {
                if (_persons[i].Alive && inScene.Contains(_persons[i].Atom)) continue;
                if (_persons[i].Alive) _persons[i].Release();
                _persons.RemoveAt(i);
            }
            foreach (var atom in inScene)
            {
                if (atom == null || atom.type != "Person") continue;
                PersonLife p = null;
                foreach (var q in _persons) if (q.Atom == atom) { p = q; break; }
                if (p == null) { p = new PersonLife(atom, _params); _persons.Add(p); }
                bool eye = false, blink = false, breath = false, head = false;
                foreach (var s in atom.GetComponentsInChildren<MVRScript>())
                {
                    if (s == null || !s.enabled) continue;
                    string name = s.GetType().Name + " " + (s.storeId ?? "");
                    eye |= Has(name, _eyeWords.Value); blink |= Has(name, _blinkWords.Value); breath |= Has(name, _breathWords.Value); head |= Has(name, _headWords.Value);
                }
                if (eye != p.EyesOther || blink != p.BlinkOther || breath != p.BreathOther)
                    Logger.LogInfo("'" + atom.uid + "': " + (eye || blink || breath ? "a plugin on this Person does " + (eye ? "eyes " : "") + (blink ? "blinks " : "") + (breath ? "breathing " : "") + "- left to it" : "no plugin for eyes, blinks or breathing: ours"));
                p.EyesOther = eye; p.BlinkOther = blink; p.BreathOther = breath; p.HeadOther = head;
            }
        }

        // 'seconds:a:b+...' or 'seconds:a+...' -> the values of the latest step reached (NaN = none / off)
        private void TestOffsets(string steps, out float yaw, out float pitch)
        {
            yaw = float.NaN; pitch = float.NaN;
            string text = steps ?? "";
            if (text.Trim() == "" || _loadedAt < 0f) return;
            float t = Time.realtimeSinceStartup - _loadedAt, at = -1f;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            foreach (string part in text.Split('+'))
            {
                string[] f = part.Split(':');
                float sec, y = float.NaN, p = float.NaN;
                if (f.Length < 2 || !float.TryParse(f[0].Trim(), System.Globalization.NumberStyles.Float, inv, out sec) || sec > t || sec <= at) continue;
                if (f.Length >= 3 && (!float.TryParse(f[1].Trim(), System.Globalization.NumberStyles.Float, inv, out y) || !float.TryParse(f[2].Trim(), System.Globalization.NumberStyles.Float, inv, out p))) continue;
                if (f.Length == 2 && f[1].Trim() != "off" && !float.TryParse(f[1].Trim(), System.Globalization.NumberStyles.Float, inv, out y)) continue;
                at = sec; yaw = y; pitch = p;
            }
        }

        private void Update()
        {
            if (!_on) return;
            try
            {
                var sc = SuperController.singleton;
                bool loading = sc != null && sc.isLoading;
                if (_wasLoading && !loading) { _loadedAt = Time.realtimeSinceStartup; _morphTest = float.NaN; }
                if (loading && !_wasLoading) { ReleaseAll(); _saveChecked = true; }   // VaM restores Persons in place: it must find its own values, and we start from what it sets
                _wasLoading = loading;
                if (Time.realtimeSinceStartup >= _nextScan) { _nextScan = Time.realtimeSinceStartup + 1f; Scan(); }
                if (loading) return;
                float dt = Time.deltaTime, ty, tp, tb, tl, unused;
                TestOffsets(_testEyes.Value, out ty, out tp);
                TestOffsets(_testBreath.Value, out tb, out unused);
                TestOffsets(_testBlink.Value, out tl, out unused);
                TestOffsets(_testHead.Value, out _headTestYaw, out _headTestPitch);
                TestOffsets(_testEx.Value, out _testExertion, out unused);
                float turn; TestOffsets(_testTurn.Value, out turn, out unused);
                if (!float.IsNaN(turn) && turn != _turned) { _turned = turn; foreach (var p in _persons) if (p.Alive) p.TestTurnBody(turn); Logger.LogInfo("test: every Person turned by " + turn.ToString("0") + " deg"); }
                if (_testAnim.Value > 0f && _loadedAt >= 0f) foreach (var p in _persons) if (p.Alive) p.TestAnimateHead(_testAnim.Value, Time.realtimeSinceStartup - _loadedAt);
                float rawAxis, rawDeg; TestOffsets(_testJoint.Value, out rawAxis, out rawDeg);
                float mv; TestOffsets(_testMorph.Value, out mv, out unused);
                if (!float.IsNaN(mv) && mv != _morphTest) { _morphTest = mv; foreach (var p in _persons) if (p.Alive) p.TestSetMorphs(mv); Logger.LogInfo("test: every breathing morph set to " + mv.ToString("0.000") + " as a slider would"); }
                // gaze: for each Person the nearest other Person's face within 3 m
                _faces.Clear(); _faceOf.Clear();
                if (_glanceOthers.Value) foreach (var p in _persons) { Vector3 m; if (p.Alive && p.Atom.on && p.EyeMid(out m)) { _faces.Add(m); _faceOf.Add(p); } }
                foreach (var p in _persons)
                {
                    if (!p.Alive) continue;
                    Vector3 mine; bool has = false; Vector3 best = Vector3.zero; float bestD = 9f;   // 3 m, squared
                    if (_faces.Count > 1 && p.EyeMid(out mine))
                        for (int i = 0; i < _faces.Count; i++)
                        {
                            if (_faceOf[i] == p) continue;
                            float d = (_faces[i] - mine).sqrMagnitude;
                            if (d < bestD) { bestD = d; best = _faces[i]; has = true; }
                        }
                    p.SetInterest(has, best);
                }
                // exertion per Person (0..1), if a module publishes it (SkinShader's sweat / flush part); none = at rest
                var exertion = AppDomain.CurrentDomain.GetData("VamPerf.Life.Exertion") as Dictionary<string, float>;
                foreach (var p in _persons)
                {
                    if (!p.Alive) continue;
                    float ex = 0f;
                    bool known = exertion != null && p.Atom.uid != null && exertion.TryGetValue(p.Atom.uid, out ex);
                    if (!float.IsNaN(_testExertion)) { ex = _testExertion; known = true; }
                    if (float.IsNaN(ex) || float.IsInfinity(ex)) ex = 0f;   // a broken value must not reach the model and from there the morphs
                    p.Exertion = known ? ex : -1f;
                    p.Step(dt, Mathf.Clamp01(ex), _eyes.Value, _blink.Value, _breath.Value && _breathSafe, _eyeScale.Value, _lookSpeed.Value, _breathStrength.Value, _morphs.Value, ty, tp, tb, tl);
                    // the head: a target on the joint that pulls it, written here (physics reads it at its next step)
                    p.ApplyHead(_headPart.Value, _headMotion.Value, _headTestYaw, _headTestPitch, rawAxis, rawDeg);
                    if (_logEvery.Value > 0f) p.TraceHead();
                }
                PublishBreath();
                SaveCheck();
                if (_logEvery.Value > 0f && Time.realtimeSinceStartup >= _nextLog)
                {
                    _nextLog = Time.realtimeSinceStartup + _logEvery.Value;
                    foreach (var p in _persons) if (p.Alive) Logger.LogInfo("state " + p.State() + (p.Note != "" ? " (" + p.Note + ")" : "") + "; " + p.InterestState() + (_testAnim.Value > 0f ? "; " + p.TestControlState() : ""));
                }
            }
            catch (Exception e)
            {
                // any failure: give everything back and stay off for the session
                _on = false;
                ReleaseAll();
                Logger.LogWarning("LivingCharacter stopped for this session: " + e);
                _status.Set(VamPerf.Shared.ModuleStatus.Failed, "Stopped for this session after an error; every Person handed back.");
            }
        }

        // the breath of every driven Person for other modules (atom uid -> chest expansion 0..1), 10 times per second
        private float _nextBreathOut;
        private void PublishBreath()
        {
            if (Time.realtimeSinceStartup < _nextBreathOut) return;
            _nextBreathOut = Time.realtimeSinceStartup + 0.1f;
            Dictionary<string, float> d = null;
            if (_breath.Value)
                foreach (var p in _persons)
                    if (p.Alive && !p.BreathOther && p.Atom.uid != null) (d ?? (d = new Dictionary<string, float>()))[p.Atom.uid] = (float)p.Last.Chest;
            AppDomain.CurrentDomain.SetData("VamPerf.Life.Breath", d);
        }

        private void ReleaseAll() { AppDomain.CurrentDomain.SetData("VamPerf.Life.Breath", null); foreach (var p in _persons) { if (p.Alive) p.Release(); } }

        private void OnDestroy()
        {
            if (!_on) return;
            _on = false;
            ReleaseAll();
            if (_harmony != null) _harmony.UnpatchSelf();
            if (_instance == this) _instance = null;
        }
    }
}
