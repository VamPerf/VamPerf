using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace VamPerf.LivingCharacter
{
    /// <summary>
    /// One Person: the motion model and its way into VaM. Everything goes through VaM's own parts and only through their
    /// RUNTIME fields, never through a stored setting, so nothing of it is saved with a scene or a look:
    ///   eyes    : VaM's own eye look-at (LookAtWithLimits on each eye) keeps looking where VaM's "Eyes look at" setting says;
    ///             our fixations, glances and tiny corrections are added as its angle offsets (fields LeftRightAngleAdjust /
    ///             UpDownAngleAdjust on top of the value VaM put there), and its smoothing is raised so a saccade is fast.
    ///   blinks  : VaM's own eyelid control keeps doing the lids (and lets the lids follow the eyes); we hold its random
    ///             blink timer and write the blink weight it reads every frame. Only while VaM's "Blink" is ticked.
    ///   breath  : small values added to built-in morphs (the list is a setting), taken off whenever VaM writes the Person's
    ///             morphs out (a scene save, a look preset, an autosave: the plugin's one patch).
    ///   head    : (part Head, off until checked) a share of large glances and a slight restlessness as a target rotation on the
    ///             JOINT with which VaM's head control pulls the head (VaM never writes that target); the control itself is
    ///             never touched. Only while the control's rotation is On and it is not possessed.
    /// What VaM set comes back when a part or the module goes off, or a plugin on the Person takes over.
    /// </summary>
    internal sealed class PersonLife
    {
        public readonly Atom Atom;
        private readonly LifeModel _model;
        private EyesControl _eyes;
        private DAZMeshEyelidControl _lids;
        private readonly EyeHold[] _eye = { new EyeHold(), new EyeHold() };
        private bool _eyesHeld, _blinkHeld, _headHeld;
        private FreeControllerV3 _head;
        private Quaternion _headBase, _headWrote;
        private ConfigurableJoint _headJoint;
        public bool HeadOther;   // a plugin on this Person moves the head or puts the viewer into it
        public FreeControllerV3 Head { get { return _head; } }
        public bool EyesOther, BlinkOther, BreathOther;   // a plugin script on this Person does that job
        public string Note = "";
        public LifeOutputs Last;
        public float Exertion = -1f;   // what the last step was given (-1 = nobody publishes it)

        private sealed class EyeHold
        {
            public LookAtWithLimits L;
            public float BaseLR, BaseUD, BaseSmooth, WroteLR = float.NaN, WroteUD = float.NaN, WroteSmooth = float.NaN;
        }
        // Base = the morph's own value (VaM's, the user's, an animation's) under our breath; Wrote = what we last put there. A value
        // that is not exactly Wrote was written by somebody else (a scene load restoring the morph, a preset, the slider, another
        // plugin) and is the new Base: our stale amount is never subtracted from somebody else's value.
        private sealed class MorphHold { public DAZMorph M; public DAZMorphBank Bank; public float Weight; public int Channel; public float Base, Wrote; public bool Held; public bool Widened; public float Min, Max, WroteMin, WroteMax; }
        private float _nextBindCheck;
        private static readonly object HoldTimer = 5f;   // boxed once (FieldInfo.SetValue every frame)
        private readonly List<MorphHold> _morphs = new List<MorphHold>();
        private string _morphSpec;

        // VaM's eyelid control: its random blink timer and "a blink of mine is running" (private fields)
        private static FieldInfo _timerField, _blinkingField;
        public static bool BlinkFields()
        {
            if (_timerField != null && _blinkingField != null) return true;
            const BindingFlags f = BindingFlags.Instance | BindingFlags.NonPublic;
            _timerField = typeof(DAZMeshEyelidControl).GetField("blinkStartTimer", f);
            _blinkingField = typeof(DAZMeshEyelidControl).GetField("blinking", f);
            return _timerField != null && _timerField.FieldType == typeof(float) && _blinkingField != null && _blinkingField.FieldType == typeof(bool);
        }

        public PersonLife(Atom atom, LifeParams p)
        {
            Atom = atom;
            int seed = 17; foreach (char c in atom.uid ?? "") seed = unchecked(seed * 31 + c);
            _model = new LifeModel(seed ^ Environment.TickCount, p);
        }

        public bool Alive { get { return Atom != null; } }

        // ---- gaze: the nearest other Person's face as something to glance at
        private bool _hasInterest; private Vector3 _interestPos;
        public void SetInterest(bool has, Vector3 worldPos) { _hasInterest = has; _interestPos = worldPos; }

        /// <summary>The point between this Person's eyes (false while the eyes are not found yet).</summary>
        public bool EyeMid(out Vector3 pos)
        {
            pos = Vector3.zero;
            if (_eyes == null || _eyes.lookAt1 == null || _eyes.lookAt2 == null) return false;
            pos = (_eyes.lookAt1.transform.position + _eyes.lookAt2.transform.position) * 0.5f;
            return true;
        }

        // where the interest point is, seen from where VaM's look-at points now: the offset a glance at it needs (degrees, yaw + =
        // the Person's left, pitch + = up). False when there is none, or when the eyes are on it already (within 5 degrees).
        private bool Interest(out double yaw, out double pitch)
        {
            yaw = 0.0; pitch = 0.0;
            Vector3 mid;
            if (!_hasInterest || _head == null || _head.followWhenOff == null || !EyeMid(out mid) || _eyes.lookAt1.target == null) return false;
            Transform h = _head.followWhenOff;
            Vector3 t = h.InverseTransformDirection(_eyes.lookAt1.target.position - mid), i = h.InverseTransformDirection(_interestPos - mid);
            if (t.sqrMagnitude < 1e-4f || i.sqrMagnitude < 1e-4f) return false;
            float ty = -Mathf.Atan2(t.x, t.z) * Mathf.Rad2Deg, tp = Mathf.Atan2(t.y, Mathf.Sqrt(t.x * t.x + t.z * t.z)) * Mathf.Rad2Deg;
            float iy = -Mathf.Atan2(i.x, i.z) * Mathf.Rad2Deg, ip = Mathf.Atan2(i.y, Mathf.Sqrt(i.x * i.x + i.z * i.z)) * Mathf.Rad2Deg;
            yaw = Mathf.DeltaAngle(ty, iy); pitch = ip - tp;
            return yaw * yaw + pitch * pitch >= 25.0;
        }
        public string InterestState() { double y, p; return Interest(out y, out p) ? "other face " + y.ToString("0") + " / " + p.ToString("0") + " deg from the target" : "no other face to glance at"; }

        private void Find()
        {
            if (_eyes == null) _eyes = Atom.GetComponentInChildren<EyesControl>();
            if (_lids == null) _lids = Atom.GetComponentInChildren<DAZMeshEyelidControl>();
            if (_head == null && Atom.freeControllers != null) foreach (var c in Atom.freeControllers) if (c != null && c.name == "headControl") { _head = c; break; }
        }

        public void Step(float dt, float exertion, bool eyesOn, bool blinkOn, bool breathOn, float eyeScale, float lookSpeed, float breathStrength, string morphSpec, float testYaw, float testPitch, float testBreath, float testBlink)
        {
            if (!Atom.on) { Release(); return; }
            Find();
            var input = new LifeInputs { HasTarget = true, Attention = 1.0, Exertion = exertion };
            input.HasInterest = Interest(out input.InterestYawDeg, out input.InterestPitchDeg);
            LifeOutputs o;
            _model.Step(dt, ref input, out o);
            if (!float.IsNaN(testBreath)) { o.Chest = testBreath; o.Belly = testBreath; o.Shoulders = 0.0; o.Nostrils = testBreath; }   // test: a held breath
            if (!float.IsNaN(testBlink)) o.Blink = testBlink;   // test: the lids held
            Last = o;

            // ---- eyes
            bool eyes = eyesOn && !EyesOther && _eyes != null && _eyes.isActiveAndEnabled && _eyes.currentLookMode != EyesControl.LookMode.None;
            if (eyes)
            {
                // VaM's look-at already turns the eyes against any real head movement, so the offset is the whole gaze shift
                // (the model's eye angle is the gaze minus what it gave to the head)
                float yaw = float.IsNaN(testYaw) ? (float)(o.EyeYawDeg + o.HeadYawDeg) * eyeScale : testYaw, pitch = float.IsNaN(testPitch) ? (float)(o.EyePitchDeg + o.HeadPitchDeg) * eyeScale : testPitch;
                _eye[0].L = _eyes.lookAt1; _eye[1].L = _eyes.lookAt2;
                foreach (var e in _eye)
                {
                    if (e.L == null) continue;
                    // a value that is not the one we wrote was set by VaM (its sliders, a preset): that is the new base
                    if (e.L.LeftRightAngleAdjust != e.WroteLR) e.BaseLR = e.L.LeftRightAngleAdjust;
                    if (e.L.UpDownAngleAdjust != e.WroteUD) e.BaseUD = e.L.UpDownAngleAdjust;
                    if (e.L.smoothFactor != e.WroteSmooth) e.BaseSmooth = e.L.smoothFactor;
                    e.L.LeftRightAngleAdjust = e.WroteLR = e.BaseLR + yaw;
                    e.L.UpDownAngleAdjust = e.WroteUD = e.BaseUD + pitch;
                    e.L.smoothFactor = e.WroteSmooth = Mathf.Max(e.BaseSmooth, lookSpeed);
                }
                _eyesHeld = true;
            }
            else ReleaseEyes();

            // ---- blinks
            bool blink = blinkOn && !BlinkOther && _lids != null && _lids.isActiveAndEnabled && _lids.GetBoolParamValue("blinkEnabled") && BlinkFields();
            if (blink)
            {
                bool vamBlinking = (bool)_blinkingField.GetValue(_lids);       // one of VaM's own blinks is still running: let it finish
                if (!vamBlinking && _lids.targetWeight < 0.5f)                 // target 1 = "eyes closed" was asked for: not ours either
                {
                    _timerField.SetValue(_lids, HoldTimer);                    // VaM's own next blink never comes while we write the weight
                    _lids.currentWeight = (float)o.Blink;
                    if (_eyes != null) _eyes.blinkWeight = (float)o.Blink;
                    _blinkHeld = true;
                }
                else if (_blinkHeld && !vamBlinking)
                {
                    // "eyes closed" was asked for while we held the lids: hand over at once (VaM closes them with its next blink,
                    // which would otherwise be up to 5 s away)
                    _blinkHeld = false;
                    _timerField.SetValue(_lids, 0f);
                }
            }
            else ReleaseBlink();

            // ---- breath
            if (breathOn && !BreathOther && breathStrength > 0f)
            {
                if (morphSpec != _morphSpec || BindStale()) { ReleaseBreath(); BindMorphs(morphSpec); }
                foreach (var m in _morphs)
                {
                    float want = (float)(m.Channel == 1 ? o.Belly : m.Channel == 2 ? o.Shoulders : m.Channel == 3 ? o.Nostrils : o.Chest) * m.Weight * breathStrength;
                    float now = m.M.morphValue;
                    if (!m.Held || now != m.Wrote) m.Base = now;       // not what we wrote: somebody else set it
                    float min = m.M.min, max = m.M.max;
                    m.M.morphValue = m.Base + want;
                    if (m.M.min != min || m.M.max != max)              // VaM widens a morph's own range for a value beyond it: given back with the breath
                    {
                        if (!m.Widened || min != m.WroteMin || max != m.WroteMax) { m.Widened = true; m.Min = min; m.Max = max; }
                        m.WroteMin = m.M.min; m.WroteMax = m.M.max;
                    }
                    m.Wrote = m.M.morphValue; m.Held = true;           // read back: VaM may clamp
                }
            }
            else ReleaseBreath();
        }

        // "name:weight:channel" joined by ';' (channel chest / belly / shoulders / nostrils); names as VaM's morph list shows them
        // every 3 s: a morph of a bank that is no longer the Person's active one (gender or character changed), or fewer morphs
        // bound than the setting names (the bank was not ready at the first try; after BindTries this character does not have them)
        private const int BindTries = 5;
        private int _wanted, _tries;
        private DAZCharacterSelector _selector;
        private DAZCharacter _triedOn;
        private bool BindStale()
        {
            if (Time.realtimeSinceStartup < _nextBindCheck) return false;
            _nextBindCheck = Time.realtimeSinceStartup + 3f;
            if (_selector == null) _selector = Atom.GetComponentInChildren<DAZCharacterSelector>(true);
            var on = _selector != null ? _selector.selectedCharacter : null;
            if (on != _triedOn) { _triedOn = on; _tries = 0; }
            foreach (var m in _morphs) if (m.M == null || m.Bank == null || !m.Bank.isActiveAndEnabled) { _tries = 0; return true; }
            return _morphs.Count < _wanted && _tries < BindTries;
        }

        private void BindMorphs(string spec)
        {
            if (spec != _morphSpec) _tries = 0;
            _tries++;
            _morphSpec = spec; _morphs.Clear(); _wanted = 0;
            var missing = new List<string>();
            foreach (string part in (spec ?? "").Split(';'))
            {
                string[] f = part.Split(':');
                string name = f[0].Trim();
                if (name == "") continue;
                _wanted++;
                float w = 0.3f, parsed;
                if (f.Length > 1 && float.TryParse(f[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out parsed)) w = parsed;
                string ch = f.Length > 2 ? f[2].Trim().ToLowerInvariant() : "chest";
                DAZMorph found = null; DAZMorphBank foundIn = null;
                foreach (var bank in Atom.GetComponentsInChildren<DAZMorphBank>())
                {
                    if (bank.morphs == null || !bank.isActiveAndEnabled) continue;   // a Person also carries the other gender's bank, switched off
                    foreach (var m in bank.morphs)
                        if (m != null && !m.isRuntime && !m.isInPackage && (m.displayName == name || m.morphName == name)) { found = m; foundIn = bank; break; }
                    if (found != null) break;
                }
                if (found == null) { missing.Add(name); continue; }
                _morphs.Add(new MorphHold { M = found, Bank = foundIn, Weight = w, Channel = ch == "belly" ? 1 : ch == "shoulders" ? 2 : ch == "nostrils" ? 3 : 0 });
            }
            Note = _morphs.Count + " breathing morph(s)" + (missing.Count > 0 ? ", not on this Person: " + string.Join(", ", missing.ToArray()) : "");
        }

        /// <summary>The head part. The head follows VaM's head control through a joint on the head's own body part; VaM sets that
        /// joint's springs but never its target rotation. Our offset goes THERE, not onto the control: the control's own position
        /// and rotation - what the user poses, what animations and VaM's rotate buttons write, what VaM's motion recording reads
        /// and what a save stores - are never touched, so nothing of ours can end up in any of them and no other writer can
        /// take our offset for part of the pose.</summary>
        public void ApplyHead(bool on, float scale, float testYaw, float testPitch, float rawAxis, float rawDeg)
        {
            bool drive = on && !EyesOther && !HeadOther && _head != null && Atom.on && _head.currentRotationState == FreeControllerV3.RotationState.On && !_head.possessed;
            if (drive && _headJoint == null) _headJoint = FindHeadJoint();
            if (!drive || _headJoint == null) { ReleaseHead(); return; }
            Quaternion now = _headJoint.targetRotation;
            if (!_headHeld || !Exact(now, _headWrote)) _headBase = now;   // not what we wrote: somebody set a target of their own
            Quaternion offset;
            if (!float.IsNaN(rawAxis))   // test: one joint axis as given, to find which axis turns the head which way
                offset = Quaternion.Euler(rawAxis == 0f ? rawDeg : 0f, rawAxis == 1f ? rawDeg : 0f, rawAxis == 2f ? rawDeg : 0f);
            else
            {
                float yaw = float.IsNaN(testYaw) ? (float)Last.HeadYawDeg * scale : testYaw, pitch = float.IsNaN(testPitch) ? (float)Last.HeadPitchDeg * scale : testPitch;
                float roll = float.IsNaN(testYaw) ? (float)Last.HeadRollDeg * scale : 0f;
                offset = JointOffset(yaw, pitch, roll);
            }
            _headJoint.targetRotation = _headBase * offset;
            _headWrote = _headJoint.targetRotation; _headHeld = true;
        }

        // the model's angles (yaw + = the Person's left, pitch + = up, roll + = towards the right shoulder) in the joint's own axes;
        // found with [Test] HeadJointSteps on VaM's Person
        private static Quaternion JointOffset(float yaw, float pitch, float roll)
        {
            return Quaternion.Euler(JointSignPitch * pitch, JointSignYaw * yaw, JointSignRoll * roll);
        }
        internal static float JointSignPitch = 1f, JointSignYaw = 1f, JointSignRoll = 1f;   // +x = head up, +y = to its left, +z = towards its right shoulder (the head follows with 80-96 % of the angle)

        // the joint between the head's body part and the control's own (kinematic) body: the one VaM's control pulls the head with
        private ConfigurableJoint FindHeadJoint()
        {
            Transform body = _head.followWhenOff;
            Rigidbody control = _head.GetComponent<Rigidbody>();
            if (body == null || control == null) return null;
            foreach (var j in body.GetComponents<ConfigurableJoint>()) if (j.connectedBody == control) return j;
            return null;
        }

        // ---- tests: something else writes the head control every frame (as an animation does), and the whole Person is turned
        private bool _animStarted; private Quaternion _animStart;
        public void TestAnimateHead(float amplitudeDeg, float seconds)
        {
            if (_head == null) return;
            if (!_animStarted) { _animStarted = true; _animStart = _head.transform.localRotation; }
            _head.transform.localRotation = _animStart * Quaternion.Euler(0f, amplitudeDeg * Mathf.Sin(seconds * 2f * Mathf.PI / 8f), 0f);
        }
        /// <summary>How far the control is from where a test (or anybody) put it: 0 while we leave it alone.</summary>
        public string TestControlState() { return _head != null ? "control local rotation " + _head.transform.localEulerAngles.ToString("F2") : ""; }
        public void TestSetMorphs(float value) { foreach (var m in _morphs) if (m.M != null) m.M.morphValue = value; }
        public void TestTurnBody(float degrees) { if (Atom.mainController != null) Atom.mainController.transform.Rotate(0f, degrees, 0f, Space.World); }

        private static bool Exact(Quaternion a, Quaternion b) { return a.x == b.x && a.y == b.y && a.z == b.z && a.w == b.w; }

        // where the head itself (the body part VaM's head control pulls) points, seen from the Person's root, and how far that
        // moved since the last state line: its real movement, ours or not
        private float _hMinYaw = float.MaxValue, _hMaxYaw = float.MinValue, _hMinPitch = float.MaxValue, _hMaxPitch = float.MinValue, _hYaw, _hPitch, _hRoll;
        public void TraceHead()
        {
            if (_head == null || _head.followWhenOff == null) return;
            Transform h = _head.followWhenOff, root = Atom.mainController != null ? Atom.mainController.transform : Atom.transform;
            Vector3 f = root.InverseTransformDirection(h.forward), r = root.InverseTransformDirection(h.right), u = root.InverseTransformDirection(h.up);
            _hYaw = Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg; _hPitch = Mathf.Asin(Mathf.Clamp(f.y, -1f, 1f)) * Mathf.Rad2Deg; _hRoll = Mathf.Atan2(r.y, u.y) * Mathf.Rad2Deg;
            if (_hYaw < _hMinYaw) _hMinYaw = _hYaw; if (_hYaw > _hMaxYaw) _hMaxYaw = _hYaw;
            if (_hPitch < _hMinPitch) _hMinPitch = _hPitch; if (_hPitch > _hMaxPitch) _hMaxPitch = _hPitch;
        }
        private string HeadRange()
        {
            if (_hMaxYaw < _hMinYaw) return "";
            string s = ", head at " + _hYaw.ToString("0.0") + " / " + _hPitch.ToString("0.0") + " / " + _hRoll.ToString("0.0") + " deg (to its right / up / roll), moved " + (_hMaxYaw - _hMinYaw).ToString("0.00") + " deg sideways / " + (_hMaxPitch - _hMinPitch).ToString("0.00") + " deg up-down since the last line";
            _hMinYaw = float.MaxValue; _hMaxYaw = float.MinValue; _hMinPitch = float.MaxValue; _hMaxPitch = float.MinValue;
            return s;
        }

        public void ReleaseHead()
        {
            if (!_headHeld) return;
            _headHeld = false;
            if (_headJoint != null && Exact(_headJoint.targetRotation, _headWrote)) _headJoint.targetRotation = _headBase;
        }

        private void ReleaseEyes()
        {
            if (!_eyesHeld) return;
            _eyesHeld = false;
            foreach (var e in _eye)
            {
                if (e.L == null) continue;
                // only values that are still ours go back; one VaM changed meanwhile stays
                if (e.L.LeftRightAngleAdjust == e.WroteLR) e.L.LeftRightAngleAdjust = e.BaseLR;
                if (e.L.UpDownAngleAdjust == e.WroteUD) e.L.UpDownAngleAdjust = e.BaseUD;
                if (e.L.smoothFactor == e.WroteSmooth) e.L.smoothFactor = e.BaseSmooth;
                e.WroteLR = e.WroteUD = e.WroteSmooth = float.NaN;
            }
        }

        private void ReleaseBlink()
        {
            if (!_blinkHeld) return;
            _blinkHeld = false;
            if (_lids == null || !BlinkFields()) return;
            // the lids go back to open only when they are ours right now: not in the middle of one of VaM's own blinks and not
            // while "eyes closed" is asked for
            if (!(bool)_blinkingField.GetValue(_lids) && _lids.targetWeight < 0.5f)
            {
                _lids.currentWeight = 0f;
                if (_eyes != null) _eyes.blinkWeight = 0f;
            }
            _timerField.SetValue(_lids, UnityEngine.Random.Range(_lids.blinkSpaceMin, _lids.blinkSpaceMax));   // VaM's own blinking goes on
        }

        /// <summary>What the breath adds to the Person's morphs right now (0 = nothing of ours is in their values).</summary>
        public float BreathAdded() { float s = 0f; foreach (var m in _morphs) if (m.Held && m.M != null && m.M.morphValue == m.Wrote) s += Mathf.Abs(m.Wrote - m.Base); return s; }
        public IEnumerable<DAZMorph> BreathMorphs() { foreach (var m in _morphs) yield return m.M; }

        public void ReleaseBreath()
        {
            // our amount comes off only where the value is still the one we wrote; a value somebody else set stays as it is
            foreach (var m in _morphs)
            {
                if (!m.Held) continue;
                m.Held = false;
                if (m.M == null) continue;
                if (m.M.morphValue == m.Wrote) m.M.morphValue = m.Base;
                if (!m.Widened) continue;
                m.Widened = false;
                // the range too, unless somebody changed it or set a value that needs it
                float v = m.M.morphValue;
                if (m.M.min != m.WroteMin || m.M.max != m.WroteMax || v < m.Min || v > m.Max) continue;
                m.M.min = m.Min; m.M.max = m.Max;
                if (m.M.jsonFloat != null) { m.M.jsonFloat.min = m.Min; m.M.jsonFloat.max = m.Max; }
            }
        }

        public void Release()
        {
            try { ReleaseEyes(); } catch { }
            try { ReleaseBlink(); } catch { }
            try { ReleaseBreath(); } catch { }
            try { ReleaseHead(); } catch { }
        }

        public string State()
        {
            return "'" + Atom.uid + "': exertion " + (Exertion < 0f ? "not published" : Exertion.ToString("0.00")) + ", eyes " + (_eyesHeld ? Last.EyeYawDeg.ToString("0.0") + " / " + Last.EyePitchDeg.ToString("0.0") + " deg" : EyesOther ? "left to a plugin" : "not driven") +
                ", head " + (_headHeld ? Last.HeadYawDeg.ToString("0.0") + " / " + Last.HeadPitchDeg.ToString("0.0") + " deg" : "not driven") +
                ", blink " + (_blinkHeld ? Last.Blink.ToString("0.00") : BlinkOther ? "left to a plugin" : "not driven") +
                ", breath " + (_morphs.Count > 0 && !BreathOther ? Last.Chest.ToString("0.00") : BreathOther ? "left to a plugin" : "no morphs") + HeadRange();
        }
    }
}
