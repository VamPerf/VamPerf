using System;
using System.Collections.Generic;
using UnityEngine;

namespace VamPerf.PersonLOD
{
    /// <summary>
    /// Persons whose skin another plugin drives: SkinMicroDetail (NorthernShikima) and Hunting-Succubus' body smoothers put VaM's
    /// tessellated shader on every skin zone and write _Tess every frame (read in their CC BY code). Our tessellation by
    /// distance and close-up smoothing leave such a Person alone instead of fighting them frame by frame. Matched by words in a
    /// plugin's class name or plugin id ([StandDown] SkinScripts), checked every 2 s per Person.
    /// </summary>
    internal static class StandDown
    {
        public static string Words = "SkinMicroDetail,BodySmoother";
        public static BepInEx.Logging.ManualLogSource Log;
        private sealed class Entry { public float Checked = -10f; public bool Foreign; }
        private static readonly Dictionary<Atom, Entry> Seen = new Dictionary<Atom, Entry>();

        public static bool Foreign(Atom atom)
        {
            if (atom == null || string.IsNullOrEmpty(Words)) return false;
            Entry e;
            if (!Seen.TryGetValue(atom, out e)) { e = new Entry(); Seen[atom] = e; }
            float now = Time.realtimeSinceStartup;
            if (now - e.Checked < 2f) return e.Foreign;
            e.Checked = now;
            bool was = e.Foreign;
            e.Foreign = false;
            foreach (var s in Scripts(atom))
            {
                if (s == null || !s.enabled) continue;
                string name = s.GetType().Name + " " + (s.storeId ?? "");
                foreach (string w in Words.Split(','))
                    if (w.Trim().Length > 0 && name.IndexOf(w.Trim(), StringComparison.OrdinalIgnoreCase) >= 0) { e.Foreign = true; break; }
                if (e.Foreign) break;
            }
            if (e.Foreign != was && Log != null)
                Log.LogInfo("'" + atom.uid + "': " + (e.Foreign ? "another plugin drives this skin's tessellation: left to it" : "no skin plugin any more: ours again"));
            return e.Foreign;
        }

        // the atom's own plugin list (VaM's MVRPluginManager.plugins) instead of a walk over the whole Person every 2 s
        private static HarmonyLib.AccessTools.FieldRef<MVRPluginManager, List<MVRPlugin>> _plugins; private static bool _tried;
        private static IEnumerable<MVRScript> Scripts(Atom a)
        {
            if (!_tried) { _tried = true; try { _plugins = HarmonyLib.AccessTools.FieldRefAccess<MVRPluginManager, List<MVRPlugin>>("plugins"); } catch (Exception e) { if (Log != null) Log.LogWarning("plugin list not readable, falling back to a search: " + e.Message); } }
            if (_plugins == null) { foreach (var s in a.GetComponentsInChildren<MVRScript>()) yield return s; yield break; }
            var pm = a.GetStorableByID("PluginManager") as MVRPluginManager;
            var list = pm != null ? _plugins(pm) : null;
            if (list == null) yield break;
            foreach (var pl in list)
            {
                if (pl == null || pl.scriptControllers == null) continue;
                foreach (var sc in pl.scriptControllers) { var s = sc != null ? sc.script : null; if (s != null) yield return s; }
            }
        }

        public static void Prune() { var dead = new List<Atom>(); foreach (var a in Seen.Keys) if (a == null) dead.Add(a); foreach (var a in dead) Seen.Remove(a); }
    }
}
