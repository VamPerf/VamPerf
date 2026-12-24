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
        private static FieldInfo _plugins, _bootstrap;
        private static bool _looked;

        // MVRPluginManager.plugins is protected in VaM (a List<MVRPlugin> in 1.22); looked up once, null = not as expected
        public static List<MVRPlugin> Plugins(MVRPluginManager pm)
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

        /// <summary>Every plugin manager once: the atoms' + the given scene / session ones (the scene's is also an atom's, CoreControl).</summary>
        public static List<MVRPluginManager> Managers(List<MVRPluginManager> sceneAndSession)
        {
            var l = new List<MVRPluginManager>();
            foreach (var pm in sceneAndSession) if (pm != null) l.Add(pm);
            foreach (var a in SuperController.singleton.GetAtoms())
            {
                var pm = a != null ? a.GetStorableByID("PluginManager") as MVRPluginManager : null;
                if (pm != null && !sceneAndSession.Contains(pm)) l.Add(pm);
            }
            return l;
        }

        /// <summary>Every plugin script on a switched-on object, as FindObjectsOfType found them: the managers' + VaM's own start-up
        /// plugin (vamX bootstrap), which no manager holds.</summary>
        public static IEnumerable<MVRScript> Running(List<MVRPluginManager> managers)
        {
            foreach (var pm in managers) foreach (var s in Of(pm)) if (s.gameObject.activeInHierarchy) yield return s;
            if (_bootstrap == null) _bootstrap = typeof(SuperController).GetField("bootstrapPluginScriptControllers", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            var boot = _bootstrap != null ? _bootstrap.GetValue(SuperController.singleton) as Dictionary<string, List<MVRScriptController>> : null;
            if (boot != null) foreach (var l in boot.Values) foreach (var c in l) { var s = c != null ? c.script : null; if (s != null && s.gameObject.activeInHierarchy) yield return s; }
        }
    }
}
