using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace VamPerf.PackageIndex
{
    /// <summary>
    /// Part "SyncAnatomyOnce" (v0.6, off by default). Measured:
    /// while a Person is built, VaM's DAZCharacterSelector.SyncAnatomy runs 30,485 times in one load: once per
    /// SetActiveClothingItem / SetActiveHairItem call inside ResetClothing / ResetHair, and every call walks all of the
    /// Person's clothing and hair items (~8,400 + ~6,800 with 2,193 packages) = about 1 s per Person.
    /// SyncAnatomy only LOOKS at the state it finds (is an active item marked "disable anatomy"?) and then switches the
    /// anatomy materials and colliders accordingly, so the last call of a reset alone decides the result. With this part
    /// the calls inside VaM's four bulk loops (ResetClothing, ResetHair, RemoveAllClothing, RemoveAllHair) are left out
    /// and ONE call is made when the outermost loop ends (also when it ends with an exception). Calls from anywhere else
    /// (the user ticking one item) run as before.
    /// [Debug] Verify: nothing is left out; at the end of every bulk loop the state VaM's own calls produced is kept,
    /// the state from before the loop is put back, SyncAnatomy is called once, and the two results are compared
    /// (everything SyncAnatomy writes: anatomy materials on the skin and its mesh, the male anatomy colliders, the female
    /// breast / glute joint multipliers that clothing can set). A difference is logged and VaM's result stays.
    /// A failure of ours switches the part off for the session (VaM's own calls all run again).
    /// Another plugin that already patches SyncAnatomy or one of the four loops (VamScanCache batches SyncAnatomy itself)
    /// keeps the job: checked at the first bulk loop, when every plugin is loaded; then this part does nothing.
    /// </summary>
    internal static class AnatomyOnce
    {
        private sealed class Snap { public bool[] Skin, Mesh, Bodies; public bool HasBreast, BreastOn, HasGlute, GluteOn; public float Breast, Glute; }
        private sealed class State { public int Depth; public bool Dirty; public Snap Before; }

        private static readonly Dictionary<DAZCharacterSelector, State> States = new Dictionary<DAZCharacterSelector, State>();
        private static ManualLogSource _log;
        private static MethodInfo _sync;
        private static FieldInfo _maleParts;
        private static bool _verify, _bypass, _failed, _checked, _other;
        private static readonly List<MethodBase> Patched = new List<MethodBase>();
        private static int _skipped, _loops, _once, _verified, _mismatches;

        public static void Apply(Harmony harmony, ManualLogSource log, bool verify)
        {
            _log = log; _verify = verify;
            try { Patch(harmony, log, verify); }
            catch (Exception e)
            {
                // a patch that did go in must do nothing: every call of VaM runs as before
                _failed = true;
                log.LogWarning("SyncAnatomyOnce disabled: patching failed (" + e.Message + ")");
            }
        }

        private static void Patch(Harmony harmony, ManualLogSource log, bool verify)
        {
            Type t = typeof(DAZCharacterSelector);
            _sync = Compat.Find(log, t, "SyncAnatomy", typeof(void));
            _maleParts = AccessTools.Field(t, "maleAnatomyComponents");
            if (_sync == null || _sync.GetParameters().Length != 0 || _maleParts == null || _maleParts.FieldType != typeof(DAZMaleAnatomy[]))
            {
                log.LogWarning("SyncAnatomyOnce disabled: DAZCharacterSelector is not as expected.");
                return;
            }
            const BindingFlags s = BindingFlags.Static | BindingFlags.NonPublic;
            var enter = new HarmonyMethod(typeof(AnatomyOnce).GetMethod(nameof(Enter), s));
            var exit = new HarmonyMethod(typeof(AnatomyOnce).GetMethod(nameof(Exit), s));
            int n = 0;
            foreach (string name in new[] { "ResetClothing", "ResetHair", "RemoveAllClothing", "RemoveAllHair" })
            {
                // ResetClothing(bool clearAll) / ResetHair(bool clearAll), RemoveAllClothing() / RemoveAllHair()
                var m = name.StartsWith("Reset", StringComparison.Ordinal) ? Compat.Find(log, t, name, typeof(void), typeof(bool)) : Compat.Find(log, t, name, typeof(void));
                if (m == null) continue;
                harmony.Patch(m, prefix: enter, finalizer: exit);
                Patched.Add(m);
                n++;
            }
            if (n == 0) { log.LogWarning("SyncAnatomyOnce disabled: none of VaM's bulk loops was found."); return; }
            harmony.Patch(_sync, prefix: new HarmonyMethod(typeof(AnatomyOnce).GetMethod(nameof(SyncPre), s)));
            Patched.Add(_sync);
            log.LogInfo("SyncAnatomyOnce on: " + n + " of 4 bulk loops patched" + (verify ? " (VERIFY: nothing is left out, results are compared)" : ""));
        }

        // VaM's SyncAnatomy: inside one of the bulk loops it is left out (the loop's end makes up for it)
        private static bool SyncPre(DAZCharacterSelector __instance)
        {
            if (_bypass || _failed || _verify || _other) return true;
            State st;
            if (!States.TryGetValue(__instance, out st) || st.Depth <= 0) return true;
            st.Dirty = true; _skipped++;
            return false;
        }

        private static void Enter(DAZCharacterSelector __instance, out bool __state)
        {
            __state = false;
            if (_failed || _other) return;
            try
            {
                if (!_checked)
                {
                    _checked = true;
                    string owner = OtherOwner();
                    if (owner != null)
                    {
                        _other = true;
                        _log.LogInfo("SyncAnatomyOnce: '" + owner + "' already changes VaM's anatomy check or its clothing / hair loops: left to it, this part does nothing.");
                        return;
                    }
                }
                State st;
                if (!States.TryGetValue(__instance, out st)) { st = new State(); States[__instance] = st; }
                if (st.Depth++ == 0) { st.Dirty = false; st.Before = _verify ? Take(__instance) : null; }
                __state = true;
            }
            catch (Exception e) { Fail("at the start of a bulk loop", e); }
        }

        private static Exception Exit(DAZCharacterSelector __instance, bool __state, Exception __exception)
        {
            if (!__state) return __exception;
            State st = null;
            try
            {
                if (!States.TryGetValue(__instance, out st)) return __exception;
                if (--st.Depth > 0) return __exception;
                st.Depth = 0; _loops++;
                if (_verify)
                {
                    Snap vam = Take(__instance), before = st.Before;
                    st.Before = null;
                    if (before != null)
                    {
                        Put(__instance, before);
                        Once(__instance);
                        Snap ours = Take(__instance);
                        _verified++;
                        if (!Same(vam, ours))
                        {
                            _mismatches++;
                            Put(__instance, vam);
                            _log.LogError("SyncAnatomyOnce VERIFY: one call at the end gives ANOTHER anatomy state than VaM's own calls on '" + Name(__instance) + "' (VaM's result kept)");
                        }
                    }
                }
                else if (st.Dirty || _failed) { st.Dirty = false; Once(__instance); _once++; }
            }
            catch (Exception e)
            {
                // the one call must not be lost: try VaM's method once more, then stop the part. If VaM's own SyncAnatomy is
                // what throws, the loop ends with that exception, as it would have at its first item without us.
                Fail("at the end of a bulk loop", e);
                try { if (st != null) st.Depth = 0; Once(__instance); }
                catch (Exception e2) { if (__exception == null) return e2.InnerException ?? e2; }
            }
            return __exception;
        }

        // a plugin other than ours on one of the methods we patch (our own modules do not count)
        private static string OtherOwner()
        {
            foreach (MethodBase m in Patched)
            {
                var info = Harmony.GetPatchInfo(m);
                if (info == null) continue;
                foreach (string o in info.Owners) if (!o.StartsWith("dev.vamperf.", StringComparison.Ordinal)) return o;
            }
            return null;
        }

        private static void Once(DAZCharacterSelector sel)
        {
            _bypass = true;
            try { _sync.Invoke(sel, null); } finally { _bypass = false; }
        }

        private static void Fail(string where, Exception e)
        {
            if (!_failed) _log.LogError("SyncAnatomyOnce stopped for this session (" + where + "): " + (e.InnerException ?? e));
            _failed = true;
            // nobody may stay "inside a loop": every later SyncAnatomy call of VaM runs
            foreach (var st in States.Values) st.Depth = 0;
        }

        private static string Name(DAZCharacterSelector sel)
        {
            try { return sel.containingAtom != null ? sel.containingAtom.uid : sel.name; } catch { return "?"; }
        }

        // ---- the anatomy state SyncAnatomy writes: for the verify mode
        private static Snap Take(DAZCharacterSelector sel)
        {
            var s = new Snap();
            var ch = sel.selectedCharacter;
            var skin = ch != null ? ch.skin : null;
            if (skin != null)
            {
                if (skin.materialsEnabled != null) s.Skin = (bool[])skin.materialsEnabled.Clone();
                if (skin.dazMesh != null && skin.dazMesh.materialsEnabled != null) s.Mesh = (bool[])skin.dazMesh.materialsEnabled.Clone();
            }
            var bodies = Bodies(sel);
            s.Bodies = new bool[bodies.Count];
            for (int i = 0; i < bodies.Count; i++) s.Bodies[i] = bodies[i].detectCollisions;
            var breast = sel.femaleBreastAdjustJoints; var glute = sel.femaleGluteAdjustJoints;
            if (breast != null) { s.HasBreast = true; s.BreastOn = breast.springDamperMultiplierOn; s.Breast = breast.springDamperMultiplier; }
            if (glute != null) { s.HasGlute = true; s.GluteOn = glute.springDamperMultiplierOn; s.Glute = glute.springDamperMultiplier; }
            return s;
        }

        private static void Put(DAZCharacterSelector sel, Snap s)
        {
            var ch = sel.selectedCharacter;
            var skin = ch != null ? ch.skin : null;
            if (skin != null)
            {
                if (s.Skin != null && skin.materialsEnabled != null && skin.materialsEnabled.Length == s.Skin.Length) Array.Copy(s.Skin, skin.materialsEnabled, s.Skin.Length);
                if (s.Mesh != null && skin.dazMesh != null && skin.dazMesh.materialsEnabled != null && skin.dazMesh.materialsEnabled.Length == s.Mesh.Length) Array.Copy(s.Mesh, skin.dazMesh.materialsEnabled, s.Mesh.Length);
            }
            var bodies = Bodies(sel);
            if (s.Bodies != null && bodies.Count == s.Bodies.Length) for (int i = 0; i < bodies.Count; i++) bodies[i].detectCollisions = s.Bodies[i];
            var breast = sel.femaleBreastAdjustJoints; var glute = sel.femaleGluteAdjustJoints;
            if (breast != null && s.HasBreast) { breast.springDamperMultiplierOn = s.BreastOn; breast.springDamperMultiplier = s.Breast; }
            if (glute != null && s.HasGlute) { glute.springDamperMultiplierOn = s.GluteOn; glute.springDamperMultiplier = s.Glute; }
        }

        private static List<Rigidbody> Bodies(DAZCharacterSelector sel)
        {
            var list = new List<Rigidbody>();
            var parts = _maleParts.GetValue(sel) as DAZMaleAnatomy[];
            if (parts != null) foreach (var p in parts) if (p != null) list.AddRange(p.GetComponentsInChildren<Rigidbody>());
            return list;
        }

        private static bool Same(Snap a, Snap b)
        {
            return Eq(a.Skin, b.Skin) && Eq(a.Mesh, b.Mesh) && Eq(a.Bodies, b.Bodies) &&
                   a.HasBreast == b.HasBreast && a.BreastOn == b.BreastOn && a.Breast == b.Breast && a.HasGlute == b.HasGlute && a.GluteOn == b.GluteOn && a.Glute == b.Glute;
        }
        private static bool Eq(bool[] a, bool[] b)
        {
            if (a == null || b == null) return a == b;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        public static string Stats()
        {
            if (_other) return "SyncAnatomyOnce: left to another plugin";
            string s = _verify
                ? "SyncAnatomyOnce VERIFY: " + _verified + " bulk loops compared, " + _mismatches + " with another result"
                : "SyncAnatomyOnce: " + _skipped + " SyncAnatomy calls left out in " + _loops + " bulk loops, " + _once + " made instead" + (_failed ? " (STOPPED after a failure)" : "");
            _skipped = 0; _loops = 0; _once = 0; _verified = 0; _mismatches = 0;
            return s;
        }

        /// <summary>Drops the entries of Persons VaM has destroyed (called now and then).</summary>
        public static void Prune()
        {
            List<DAZCharacterSelector> dead = null;
            foreach (var k in States.Keys) if (k == null) (dead ?? (dead = new List<DAZCharacterSelector>())).Add(k);
            if (dead != null) foreach (var k in dead) States.Remove(k);
        }
    }
}
