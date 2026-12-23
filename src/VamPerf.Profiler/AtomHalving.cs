using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Test only: finds which atoms cause periodic stall frames by halving (the 2 s GPU stall). Window 0: everything on (baseline);
    /// window 1: every atom off except VaM's core (CoreControl, PlayerNavigationPanel, VRController) -> if the stall stays, it is not scene content
    /// and the search stops; else the suspects are halved: one half off, the stall gone -> the culprit is in that half, else in the other; repeat
    /// down to one atom (or a group that only stalls together: logged). Stall = frame over max(3 x window median, median + 8 ms), counted after
    /// the first 2 s of a window (switching settles). Uses VaM's own Atom.SetOn; every atom it switched off is switched on again at the end.
    /// </summary>
    internal static class AtomHalving
    {
        public static float StartAfter = -1f, Window = 20f; public static int MinStalls = 4;
        private static float _start = -1f, _winStart;
        private static int _step;
        private static List<Atom> _suspects, _off = new List<Atom>();
        private static List<Atom> _testHalf;
        private static readonly List<float> Ms = new List<float>(4096);
        private static int _baseline = -1;
        private static readonly string[] Core = { "CoreControl", "PlayerNavigationPanel", "VRController" };

        public static void OnSceneLoaded() { if (StartAfter >= 0) { _start = Time.realtimeSinceStartup + StartAfter; _step = 0; _suspects = null; } }

        public static void OnUpdate()
        {
            if (_start < 0) return;
            float now = Time.realtimeSinceStartup;
            if (now < _start) return;
            if (_suspects == null)
            {
                _suspects = new List<Atom>();
                foreach (var a in SuperController.singleton.GetAtoms()) if (a != null && a.on && Array.IndexOf(Core, a.type) < 0) _suspects.Add(a);
                _suspects.Sort((x, y) => string.CompareOrdinal(x.uid, y.uid));
                Log("AtomHalving: " + _suspects.Count + " atoms in the search; window " + Window + " s; step 0 = everything on");
                Begin(null); return;
            }
            if (now - _winStart > 2f) Ms.Add(Time.unscaledDeltaTime * 1000f);
            if (now - _winStart < Window) return;
            int stalls = Count();
            if (_step == 0) { _baseline = stalls; Log("AtomHalving step 0 (all on): " + stalls + " stalls"); if (stalls < MinStalls) { Finish("no stall with everything on: nothing to search"); return; } Begin(new List<Atom>(_suspects)); return; }
            bool stays = stalls >= MinStalls;
            Log("AtomHalving step " + _step + " (" + _off.Count + " off: " + Names(_off, 12) + "): " + stalls + " stalls -> " + (stays ? "stall STAYS" : "stall GONE"));
            if (_step == 1 && stays) { Finish("the stall stays with EVERY scene atom off (" + _suspects.Count + "): not scene content (VaM core, Unity, or outside VaM)"); return; }
            if (_step > 1) _suspects = stays ? Minus(_suspects, _testHalf) : _testHalf;   // stays = culprit among those still on
            if (_suspects.Count <= 1) { Finish("culprit: " + Names(_suspects, 5)); return; }
            _testHalf = _suspects.GetRange(0, _suspects.Count / 2);
            Begin(_testHalf);
        }

        private static void Begin(List<Atom> off)
        {
            foreach (var a in _off) if (a != null && !a.on) a.SetOn(true);
            _off.Clear();
            if (off != null) foreach (var a in off) if (a != null && a.on) { a.SetOn(false); _off.Add(a); }
            _winStart = Time.realtimeSinceStartup; Ms.Clear(); _step++;
            if (off == null) _step = 0;
        }

        private static int Count()
        {
            if (Ms.Count < 10) return 0;
            var s = new List<float>(Ms); s.Sort(); float med = s[s.Count / 2], lim = Math.Max(3f * med, med + 8f);
            int n = 0; foreach (var m in Ms) if (m > lim) n++;
            return n;
        }

        private static void Finish(string why)
        {
            foreach (var a in _off) if (a != null && !a.on) a.SetOn(true);
            _off.Clear(); _start = -1f;
            Log("AtomHalving done: " + why + " (every atom back on)");
        }

        private static List<Atom> Minus(List<Atom> a, List<Atom> b) { var r = new List<Atom>(a); foreach (var x in b) r.Remove(x); return r; }
        private static string Names(List<Atom> l, int max) { var sb = new StringBuilder(); for (int i = 0; i < l.Count && i < max; i++) sb.Append(i > 0 ? ", " : "").Append(l[i] != null ? l[i].uid : "?"); if (l.Count > max) sb.Append(", ... (" + l.Count + ")"); return sb.ToString(); }
        private static void Log(string s) { FramePhases.Log(s); }
    }
}
