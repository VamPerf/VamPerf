using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace VamPerf.Shared
{
    /// <summary>Running plugin scripts read from VaM's plugin managers (an atom's "PluginManager" storable, the scene's and the
    /// session's manager), instead of a global FindObjectsOfType / GetComponentsInChildren search (such searches
    /// every 2 s cost 3-90 ms in plugin-heavy scenes).</summary>
    internal static class AtomScripts
    {
        private static FieldInfo _plugins;
        private static bool _looked;

        // MVRPluginManager.plugins is protected in VaM (a List<MVRPlugin> in 1.22); looked up once, null = not as expected
        private static List<MVRPlugin> Plugins(MVRPluginManager pm)
        {
            if (!_looked) { _looked = true; _plugins = typeof(MVRPluginManager).GetField("plugins", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public); }
            return pm != null && _plugins != null ? _plugins.GetValue(pm) as List<MVRPlugin> : null;
        }

        public static IEnumerable<MVRScript> Of(MVRPluginManager pm)
        {
            var plugins = Plugins(pm);
            if (plugins == null) yield break;
            foreach (var p in plugins)
            {
                if (p == null || p.scriptControllers == null) continue;
                foreach (var c in p.scriptControllers) { var s = c != null ? c.script : null; if (s != null) yield return s; }
            }
        }

        public static IEnumerable<MVRScript> Of(Atom a) { return a != null ? Of(a.GetStorableByID("PluginManager") as MVRPluginManager) : Of((MVRPluginManager)null); }

        /// <summary>The scene's and the session's plugin managers (no atom's "PluginManager"): a search over every object, so
        /// callers keep the list and look again only after a scene load.</summary>
        public static List<MVRPluginManager> SceneAndSession()
        {
            var l = new List<MVRPluginManager>();
            foreach (var pm in Resources.FindObjectsOfTypeAll<MVRPluginManager>())
                if (pm != null && pm.gameObject.scene.IsValid() && (pm.name == "ScenePluginManager" || pm.name == "SessionPluginManager")) l.Add(pm);
            return l;
        }
    }
}
