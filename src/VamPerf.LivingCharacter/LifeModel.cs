using System;

namespace VamPerf.LivingCharacter
{
    /// <summary>What the model is told every step (all of it optional).</summary>
    public struct LifeInputs
    {
        /// <summary>0 = at rest .. 1 = hard exertion (the VaM side takes it from body motion).</summary>
        public double Exertion;
        /// <summary>Is there something to look at (the viewer, another Person's face)?</summary>
        public bool HasTarget;
        /// <summary>Direction of that target seen from the head in its neutral pose, degrees: yaw + = to the Person's left, pitch + = up.</summary>
        public double TargetYawDeg, TargetPitchDeg;
        /// <summary>0..1: how much the Person attends to the target (1 = mostly on it, 0.3 = looks around a lot).</summary>
        public double Attention;
        /// <summary>Something else worth a glance (another Person's face): where it is seen from the TARGET, degrees (yaw + = left,
        /// pitch + = up). Some of the glances away go there instead of somewhere random.</summary>
        public bool HasInterest;
        public double InterestYawDeg, InterestPitchDeg;
    }

    /// <summary>What the model says the body does right now. Angles in degrees, lengths in metres, the rest 0..1.</summary>
    public struct LifeOutputs
    {
        /// <summary>Both eyes, relative to the head.</summary>
        public double EyeYawDeg, EyePitchDeg;
        /// <summary>Head, relative to its neutral pose (gaze share + micro-motion).</summary>
        public double HeadYawDeg, HeadPitchDeg, HeadRollDeg;
        /// <summary>Eyelids: 0 = open, 1 = closed (the blink alone).</summary>
        public double Blink;
        /// <summary>How far the upper lids follow the eyes down (0..1 of a full closure; added to the blink by the VaM side).</summary>
        public double LidFollow;
        /// <summary>Chest and belly expansion (0 = end of the exhale), shoulder rise, open mouth, nostril flare.</summary>
        public double Chest, Belly, Shoulders, MouthOpen, Nostrils;
        /// <summary>True while breathing in.</summary>
        public bool Inhaling;
        /// <summary>Slow postural sway of the upper body: sideways and forward / back.</summary>
        public double SwaySideM, SwayForwardM;
        /// <summary>A fast eye movement is under way (the VaM side may skip smoothing then).</summary>
        public bool InSaccade;
    }

    /// <summary>Tuning. The defaults are ordinary human values from the literature on blinking, saccades and breathing.</summary>
    public sealed class LifeParams
    {
        // blinking
        public double BlinkMeanInterval = 3.6, BlinkMinInterval = 1.2, BlinkMaxInterval = 10.0, BlinkIntervalSigma = 0.45;
        public double BlinkCloseTime = 0.075, BlinkHoldTime = 0.035, BlinkOpenTime = 0.17;
        public double DoubleBlinkChance = 0.12, GazeBlinkChance = 0.55, GazeBlinkMinDeg = 18.0;
        /// <summary>Pauses for this many blinks per minute; the limits scale with them. 15 = 4 s, 1.2 to 10 s.</summary>
        public void SetBlinksPerMinute(double n)
        {
            double t = 60.0 / Math.Max(1.0, n);
            BlinkMeanInterval = t + 0.12 * (t - 4.0);   // fitted (simulated hours): a blink's own length counts at the fast end, blinks that come with a glance at the slow end
            BlinkMinInterval = 1.2 * t / 4.0; BlinkMaxInterval = 10.0 * t / 4.0;
        }
        // gaze
        public double EyeYawLimit = 35.0, EyeUpLimit = 20.0, EyeDownLimit = 28.0;
        public double HeadYawLimit = 40.0, HeadPitchLimit = 25.0, HeadShare = 0.3, HeadShareFromDeg = 10.0, HeadOmega = 6.0;
        public double FixationMean = 0.9, FixationMin = 0.25, FixationMax = 3.0;
        public double FaceScanYawDeg = 1.6, FaceScanMouthPitchDeg = -2.6;
        public double GlanceAwayMinS = 5.0, GlanceAwayMaxS = 12.0, GlanceAwayMinDeg = 8.0, GlanceAwayMaxDeg = 22.0, GlanceHoldMinS = 0.4, GlanceHoldMaxS = 1.6;
        public double InterestGlanceChance = 0.5, InterestMaxDeg = 40.0;
        public double MicroSaccadeMinS = 0.6, MicroSaccadeMaxS = 1.4, MicroSaccadeMinDeg = 0.15, MicroSaccadeMaxDeg = 0.6;
        public double SaccadeBaseTime = 0.021, SaccadeTimePerDeg = 0.0022;
        public double IdleYawDeg = 12.0, IdlePitchDeg = 6.0;
        // breathing
        public double BreathsPerMinRest = 13.0, BreathsPerMinMax = 30.0, BreathRateJitter = 0.08;
        public double BreathAmplitudeRest = 0.35, InhaleShareRest = 0.40, InhaleShareMax = 0.46, EndPauseRest = 0.10;
        public double SighMinS = 90.0, SighMaxS = 240.0, SighAmplitude = 1.8, SighLength = 1.4;
        // micro-motion
        public double SwaySideM = 0.003, SwayForwardM = 0.004, HeadMicroYawDeg = 0.4, HeadMicroPitchDeg = 0.3, HeadMicroRollDeg = 0.25;
    }

    /// <summary>
    /// LivingCharacter's motion model (v0.7): what a relaxed, attentive person's eyes, eyelids, head and breath do, as
    /// numbers. Free of Unity and of VaM (unit tests in tests\VamPerf.LivingCharacter.Tests); the VaM side only maps the
    /// outputs onto a Person. Deterministic for a seed and a sequence of steps.
    ///   Eyes: fixations of 0.25-3 s on the target's eyes and mouth in turn, small corrective jumps in between
    ///   (microsaccades), a glance away every 5-12 s, each jump a saccade with the human "main sequence" timing
    ///   (21 ms + 2.2 ms per degree, minimum-jerk path). The head takes a share of larger gaze shifts, slowly, and the eyes
    ///   counter-rotate so the gaze stays on its point.
    ///   Eyelids: a blink every ~3.6 s (log-normal, 1.2-10 s; closing 75 ms, shut 35 ms, opening 170 ms), sometimes a
    ///   double blink, often together with a large gaze shift.
    ///   Breath: 13 breaths a minute at rest up to 30 with exertion, breathing in takes 40 % of a cycle, a short pause at
    ///   the end of the exhale at rest, now and then a sigh; chest, belly, shoulders, an open mouth when out of breath.
    ///   Micro-motion: slow sway of the upper body and tiny head movements, so nothing is ever frozen.
    /// </summary>
    public sealed class LifeModel
    {
        private readonly LifeParams _p;
        private ulong _rng;
        private double _t;

        // blink
        private double _blinkIn, _blinkT = -1.0, _lastBlinkEnd = -10.0;
        private bool _doubleQueued;
        // gaze
        private double _gazeYaw, _gazePitch;                 // where the gaze is (relative to the head's neutral pose)
        private double _fromYaw, _fromPitch, _toYaw, _toPitch, _sacT = -1.0, _sacDur;
        private double _offYaw, _offPitch;                   // fixation point relative to the target
        private double _fixIn, _microIn, _glanceIn, _glanceLeft;
        private bool _glancing;
        private double _lastTargetYaw, _lastTargetPitch;
        private double _headYaw, _headPitch, _headYawV, _headPitchV;
        // breath
        private double _phase, _cycleLen = 4.6, _cycleAmp = 0.35, _rate = 13.0, _amp = 0.35, _sighIn;
        private bool _sigh;
        // micro-motion
        private readonly double[] _ph = new double[15], _fr = new double[15];

        public LifeModel(int seed, LifeParams p = null)
        {
            _p = p ?? new LifeParams();
            _rng = (ulong)(uint)seed * 0x9E3779B97F4A7C15UL + 0xD1B54A32D192ED03UL;
            for (int i = 0; i < 8; i++) Next();
            _blinkIn = BlinkInterval(0.0) * (0.3 + 0.7 * U());
            _fixIn = 0.2 + U() * 0.6;
            _microIn = Range(_p.MicroSaccadeMinS, _p.MicroSaccadeMaxS);
            _glanceIn = Range(_p.GlanceAwayMinS, _p.GlanceAwayMaxS);
            _sighIn = Range(_p.SighMinS, _p.SighMaxS);
            _phase = U();
            for (int i = 0; i < _ph.Length; i++) { _ph[i] = U() * 2.0 * Math.PI; _fr[i] = 0.07 + 0.38 * U(); }
        }

        // ---- random numbers (own generator: the same sequence on every runtime)
        private ulong Next() { _rng ^= _rng >> 12; _rng ^= _rng << 25; _rng ^= _rng >> 27; return _rng * 0x2545F4914F6CDD1DUL; }
        private double U() { return (Next() >> 11) * (1.0 / 9007199254740992.0); }
        private double Range(double a, double b) { return a + (b - a) * U(); }
        private double Gauss() { double u1 = Math.Max(1e-12, U()), u2 = U(); return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2); }
        private double LogNormal(double mean, double sigma, double min, double max)
        {
            // "mean" is the median of the distribution here: good enough for intervals that are clamped anyway
            double v = mean * Math.Exp(sigma * Gauss());
            return v < min ? min : v > max ? max : v;
        }
        private static double Clamp(double v, double lo, double hi) { return v < lo ? lo : v > hi ? hi : v; }
        private static double Clamp01(double v) { return v < 0.0 ? 0.0 : v > 1.0 ? 1.0 : v; }

        private double BlinkInterval(double exertion)
        {
            return LogNormal(_p.BlinkMeanInterval, _p.BlinkIntervalSigma, _p.BlinkMinInterval, _p.BlinkMaxInterval) * (1.0 - 0.3 * Clamp01(exertion));
        }

        /// <summary>Advance by dt seconds. A long dt (a hitch, a pause) is taken in pieces of at most 50 ms.</summary>
        public void Step(double dt, ref LifeInputs input, out LifeOutputs o)
        {
            if (double.IsNaN(dt) || dt < 0.0) dt = 0.0;
            if (dt > 2.0) dt = 2.0;                        // a long pause is not replayed
            double left = dt;
            do
            {
                double h = left > 0.05 ? 0.05 : left;
                Advance(h, ref input);
                left -= h;
            } while (left > 1e-9);
            Write(ref input, out o);
        }

        private void Advance(double h, ref LifeInputs input)
        {
            _t += h;
            double ex = Clamp01(input.Exertion);
            double att = input.HasTarget ? Clamp(input.Attention <= 0.0 ? 1.0 : input.Attention, 0.1, 1.0) : 0.0;

            // ---------------- gaze: choose where to look
            bool newPoint = false, micro = false;
            if (_glancing)
            {
                _glanceLeft -= h;
                if (_glanceLeft <= 0.0) { _glancing = false; newPoint = true; _glanceIn = Range(_p.GlanceAwayMinS, _p.GlanceAwayMaxS) / Math.Max(0.3, att <= 0.0 ? 1.0 : att); }
            }
            else
            {
                _fixIn -= h; _microIn -= h; _glanceIn -= h;
                if (input.HasTarget && _glanceIn <= 0.0)
                {
                    // a glance away: sideways more often than up, down more often than up
                    double amp = Range(_p.GlanceAwayMinDeg, _p.GlanceAwayMaxDeg), dir = U() * 2.0 * Math.PI;
                    _offYaw = Math.Cos(dir) * amp;
                    _offPitch = Math.Sin(dir) * amp * 0.5; if (_offPitch > 0.0) _offPitch *= 0.5;
                    // ... or at the other one's face, when there is one within reach (the random draws above are made either
                    // way, so everything else stays the same sequence with and without an interest point)
                    bool toInterest = U() < _p.InterestGlanceChance;
                    if (toInterest && input.HasInterest && !double.IsNaN(input.InterestYawDeg) && !double.IsNaN(input.InterestPitchDeg) &&
                        input.InterestYawDeg * input.InterestYawDeg + input.InterestPitchDeg * input.InterestPitchDeg <= _p.InterestMaxDeg * _p.InterestMaxDeg)
                    { _offYaw = input.InterestYawDeg; _offPitch = input.InterestPitchDeg; }
                    _glancing = true; _glanceLeft = Range(_p.GlanceHoldMinS, _p.GlanceHoldMaxS);
                    StartSaccade(ref input);
                }
                else if (_fixIn <= 0.0) newPoint = true;
                else if (_microIn <= 0.0) micro = true;
            }
            if (newPoint)
            {
                _fixIn = LogNormal(_p.FixationMean, 0.5, _p.FixationMin, _p.FixationMax);
                if (input.HasTarget)
                {
                    double r = U();   // the other one's eyes, then the mouth
                    _offYaw = r < 0.4 ? -_p.FaceScanYawDeg : r < 0.8 ? _p.FaceScanYawDeg : 0.0;
                    _offPitch = r < 0.8 ? 0.0 : _p.FaceScanMouthPitchDeg;
                }
                else { _offYaw = (U() * 2.0 - 1.0) * _p.IdleYawDeg; _offPitch = (U() * 2.0 - 1.0) * _p.IdlePitchDeg; _fixIn *= 1.6; }
                _microIn = Range(_p.MicroSaccadeMinS, _p.MicroSaccadeMaxS);
                StartSaccade(ref input);
            }
            else if (micro)
            {
                _microIn = Range(_p.MicroSaccadeMinS, _p.MicroSaccadeMaxS);
                double a = Range(_p.MicroSaccadeMinDeg, _p.MicroSaccadeMaxDeg), dir = U() * 2.0 * Math.PI;
                _offYaw += Math.Cos(dir) * a; _offPitch += Math.Sin(dir) * a;
                StartSaccade(ref input);
            }
            // the target itself moved by more than a degree while fixating (the other one walks): follow with a saccade
            if (input.HasTarget && _sacT < 0.0)
            {
                double dy = input.TargetYawDeg - _lastTargetYaw, dp = input.TargetPitchDeg - _lastTargetPitch;
                if (dy * dy + dp * dp > 1.0) StartSaccade(ref input);
            }

            // ---------------- gaze: move
            if (_sacT >= 0.0)
            {
                _sacT += h;
                double u = _sacDur > 0.0 ? Clamp01(_sacT / _sacDur) : 1.0;
                double s = u * u * u * (10.0 + u * (-15.0 + 6.0 * u));       // minimum-jerk path
                _gazeYaw = _fromYaw + (_toYaw - _fromYaw) * s;
                _gazePitch = _fromPitch + (_toPitch - _fromPitch) * s;
                if (u >= 1.0) _sacT = -1.0;
            }

            // ---------------- head: a share of larger gaze shifts, critically damped
            double wantYaw = 0.0, wantPitch = 0.0;
            if (Math.Abs(_toYaw) > _p.HeadShareFromDeg) wantYaw = Clamp(_toYaw * _p.HeadShare, -_p.HeadYawLimit, _p.HeadYawLimit);
            if (Math.Abs(_toPitch) > _p.HeadShareFromDeg) wantPitch = Clamp(_toPitch * _p.HeadShare, -_p.HeadPitchLimit, _p.HeadPitchLimit);
            double w = _p.HeadOmega;
            _headYawV += (w * w * (wantYaw - _headYaw) - 2.0 * w * _headYawV) * h; _headYaw += _headYawV * h;
            _headPitchV += (w * w * (wantPitch - _headPitch) - 2.0 * w * _headPitchV) * h; _headPitch += _headPitchV * h;
            _headYaw = Clamp(_headYaw, -_p.HeadYawLimit, _p.HeadYawLimit);
            _headPitch = Clamp(_headPitch, -_p.HeadPitchLimit, _p.HeadPitchLimit);

            // ---------------- blink
            if (_blinkT >= 0.0)
            {
                _blinkT += h;
                if (_blinkT >= _p.BlinkCloseTime + _p.BlinkHoldTime + _p.BlinkOpenTime)
                {
                    _blinkT = -1.0; _lastBlinkEnd = _t;
                    if (_doubleQueued) { _doubleQueued = false; _blinkIn = 0.06 + 0.08 * U(); }
                    else _blinkIn = BlinkInterval(ex);
                }
            }
            else
            {
                _blinkIn -= h;
                if (_blinkIn <= 0.0) { _blinkT = 0.0; _doubleQueued = !_doubleQueued && U() < _p.DoubleBlinkChance && _t - _lastBlinkEnd > 0.5; }
            }

            // ---------------- breath
            double rateWant = _p.BreathsPerMinRest + (_p.BreathsPerMinMax - _p.BreathsPerMinRest) * Math.Pow(ex, 0.8);
            double ampWant = _p.BreathAmplitudeRest + (1.0 - _p.BreathAmplitudeRest) * ex;
            double k = 1.0 - Math.Exp(-h / 4.0);
            _rate += (rateWant - _rate) * k; _amp += (ampWant - _amp) * k;
            _sighIn -= h;
            _phase += h / _cycleLen;
            if (_phase >= 1.0)
            {
                _phase -= Math.Floor(_phase);
                _sigh = ex < 0.3 && _sighIn <= 0.0;
                if (_sigh) _sighIn = Range(_p.SighMinS, _p.SighMaxS);
                _cycleLen = 60.0 / _rate * (1.0 + _p.BreathRateJitter * (U() * 2.0 - 1.0)) * (_sigh ? _p.SighLength : 1.0);
                _cycleAmp = Math.Min(1.0, _amp * (1.0 + 0.1 * (U() * 2.0 - 1.0)) * (_sigh ? _p.SighAmplitude : 1.0));
            }
        }

        private void StartSaccade(ref LifeInputs input)
        {
            double ty = (input.HasTarget ? input.TargetYawDeg : 0.0) + _offYaw, tp = (input.HasTarget ? input.TargetPitchDeg : 0.0) + _offPitch;
            // what eyes + head can reach at all
            ty = Clamp(ty, -(_p.EyeYawLimit + _p.HeadYawLimit), _p.EyeYawLimit + _p.HeadYawLimit);
            tp = Clamp(tp, -(_p.EyeDownLimit + _p.HeadPitchLimit), _p.EyeUpLimit + _p.HeadPitchLimit);
            _lastTargetYaw = input.TargetYawDeg; _lastTargetPitch = input.TargetPitchDeg;
            _fromYaw = _gazeYaw; _fromPitch = _gazePitch; _toYaw = ty; _toPitch = tp;
            double dy = ty - _gazeYaw, dp = tp - _gazePitch, amp = Math.Sqrt(dy * dy + dp * dp);
            if (amp < 1e-6) return;
            _sacDur = _p.SaccadeBaseTime + _p.SaccadeTimePerDeg * amp;
            _sacT = 0.0;
            // large gaze shifts often come with a blink
            if (amp >= _p.GazeBlinkMinDeg && _blinkT < 0.0 && _t - _lastBlinkEnd > 0.6 && U() < _p.GazeBlinkChance) { _blinkT = 0.0; _doubleQueued = false; }
        }

        private void Write(ref LifeInputs input, out LifeOutputs o)
        {
            o = new LifeOutputs();
            double ex = Clamp01(input.Exertion);

            // micro-motion: a few slow sines with fixed random phases per channel (never periodic within minutes)
            double t = _t;
            double sSide = Wave(0, t), sFwd = Wave(3, t), mYaw = Wave(6, t), mPitch = Wave(9, t), mRoll = Wave(12, t);
            o.SwaySideM = sSide * _p.SwaySideM; o.SwayForwardM = sFwd * _p.SwayForwardM;

            // breath
            double inShare = _p.InhaleShareRest + (_p.InhaleShareMax - _p.InhaleShareRest) * ex;
            double pause = _p.EndPauseRest * (1.0 - ex);
            double v;
            if (_phase < inShare) { v = 0.5 - 0.5 * Math.Cos(Math.PI * _phase / inShare); o.Inhaling = true; }
            else
            {
                double u = (_phase - inShare) / Math.Max(1e-6, 1.0 - inShare - pause);
                v = u >= 1.0 ? 0.0 : 0.5 + 0.5 * Math.Cos(Math.PI * u);
            }
            o.Chest = v * _cycleAmp;
            // the belly leads at rest and follows the chest when out of breath; shoulders only join deep breaths
            o.Belly = v * _cycleAmp * (0.9 - 0.4 * ex);
            o.Shoulders = Clamp01((_cycleAmp - 0.55) / 0.45) * v;
            o.MouthOpen = Clamp01((ex - 0.45) / 0.55) * (0.12 + 0.18 * v);
            o.Nostrils = Clamp01(ex * 1.2) * (o.Inhaling ? v : v * 0.4);

            // head = gaze share + micro-motion + a nod with the breath
            o.HeadYawDeg = _headYaw + mYaw * _p.HeadMicroYawDeg;
            o.HeadPitchDeg = _headPitch + mPitch * _p.HeadMicroPitchDeg - 0.3 * o.Chest;
            o.HeadRollDeg = mRoll * _p.HeadMicroRollDeg;
            // eyes hold the gaze point: what the head has taken (incl. its micro-motion) is taken off
            o.EyeYawDeg = Clamp(_gazeYaw - o.HeadYawDeg, -_p.EyeYawLimit, _p.EyeYawLimit);
            o.EyePitchDeg = Clamp(_gazePitch - o.HeadPitchDeg, -_p.EyeDownLimit, _p.EyeUpLimit);
            o.InSaccade = _sacT >= 0.0;

            // eyelids
            double b = 0.0;
            if (_blinkT >= 0.0)
            {
                if (_blinkT < _p.BlinkCloseTime) { double u = _blinkT / _p.BlinkCloseTime; b = u * u * (3.0 - 2.0 * u); }
                else if (_blinkT < _p.BlinkCloseTime + _p.BlinkHoldTime) b = 1.0;
                else { double u = Clamp01((_blinkT - _p.BlinkCloseTime - _p.BlinkHoldTime) / _p.BlinkOpenTime); b = 1.0 - u * u * (3.0 - 2.0 * u); }
            }
            // looking down lowers the upper lid a little (it follows the eye): its own value, the blink stays a pure blink
            o.LidFollow = Clamp01(-o.EyePitchDeg / 60.0);
            o.Blink = b;
        }

        private double Wave(int i, double t)
        {
            return (Math.Sin(2.0 * Math.PI * _fr[i] * t + _ph[i]) + 0.6 * Math.Sin(2.0 * Math.PI * _fr[i + 1] * 1.7 * t + _ph[i + 1]) + 0.4 * Math.Sin(2.0 * Math.PI * _fr[i + 2] * 0.45 * t + _ph[i + 2])) / 2.0;
        }
    }
}
