using System;

namespace VamPerf.SkinShader
{
    /// <summary>
    /// v0.3 sweat / flush state of one Person (Unity-free; unit tests). Input each step: the Person's body motion (m/s, from
    /// the hip and chest bones). Exertion = that motion relative to hard motion, averaged over seconds (flush) and a minute
    /// (sweat). Sweat builds up over time even at rest (to RestSweat in a few minutes) and towards 1 with sustained exertion,
    /// and dries slowly; flush follows exertion within seconds and fades within a minute or two. Speed scales all of it
    /// (2 = twice as fast, 0 = frozen).
    /// </summary>
    internal sealed class SkinLiveModel
    {
        internal const float RestSweat = 0.25f;  // what a resting Person reaches over time
        internal const float HardMotion = 0.6f;  // body speed (m/s) that counts as full exertion
        public float Exertion, ExertionLong, Sweat, Flush;

        public void Step(float dt, float motion, float speed)
        {
            if (!(dt > 0f) || !(speed > 0f)) return;
            dt *= speed;
            if (float.IsNaN(motion) || float.IsInfinity(motion)) motion = 0f; // a teleport or a bad sample counts as rest
            float e = Clamp01(motion / HardMotion);
            Exertion = Approach(Exertion, e, dt, 5f);
            ExertionLong = Approach(ExertionLong, e, dt, 60f);
            float sweatTarget = RestSweat + (1f - RestSweat) * ExertionLong;
            Sweat = Approach(Sweat, sweatTarget, dt, sweatTarget > Sweat ? 120f : 300f);
            Flush = Approach(Flush, Exertion, dt, Exertion > Flush ? 15f : 40f);
        }

        /// <summary>v0.7 (agreed with LivingCharacter): publish a new exertion map (atom uid -> 0..1) when a Person came or went,
        /// or a value moved by more than 0.02 since the last one published (null = nothing published yet).</summary>
        public const float ExertionStep = 0.02f;
        public static bool ExertionChanged(System.Collections.Generic.IDictionary<string, float> last, System.Collections.Generic.IDictionary<string, float> now)
        {
            if (last == null) return now.Count > 0;
            if (last.Count != now.Count) return true;
            foreach (var kv in now)
            {
                float v;
                if (!last.TryGetValue(kv.Key, out v) || Math.Abs(v - kv.Value) > ExertionStep) return true;
            }
            return false;
        }

        private static float Approach(float v, float target, float dt, float tau) { return Clamp01(v + (target - v) * (1f - (float)Math.Exp(-dt / tau))); }
        private static float Clamp01(float v) { return v < 0f ? 0f : v > 1f ? 1f : v; }
    }
}
