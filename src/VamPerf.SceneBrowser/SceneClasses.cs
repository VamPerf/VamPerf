using System;
using System.Collections.Generic;

namespace VamPerf.SceneBrowser
{
    /// <summary>The hub's scene classification (BepInEx\VamPerf\scene_classes.json, format 1) as a lookup, free of Unity:
    /// package uid with version -> scene path inside it -> "main" | "variant" | "lite" | "lookdemo".</summary>
    public sealed class SceneClasses
    {
        private readonly Dictionary<string, Dictionary<string, string>> _byPackage =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        public int Packages { get { return _byPackage.Count; } }

        public void Add(string package, string path, string kind)
        {
            if (string.IsNullOrEmpty(package) || string.IsNullOrEmpty(path) || string.IsNullOrEmpty(kind)) return;
            Dictionary<string, string> scenes;
            if (!_byPackage.TryGetValue(package, out scenes)) _byPackage[package] = scenes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            scenes[path.Replace('\\', '/').TrimStart('/')] = kind;
        }

        /// <summary>The class of a browser entry ("uid:/Saves/scene/x.json"); null = not classified (loose files, other packages).</summary>
        public string KindOf(string fullPath)
        {
            string package, path;
            Dictionary<string, string> scenes;
            string kind;
            if (!Split(fullPath, out package, out path) || !_byPackage.TryGetValue(package, out scenes)) return null;
            return scenes.TryGetValue(path, out kind) ? kind : null;
        }

        /// <summary>"Author.Name.3:/Saves/scene/x.json" -> ("Author.Name.3", "Saves/scene/x.json"); false for anything not inside a package.</summary>
        public static bool Split(string fullPath, out string package, out string path)
        {
            package = path = null;
            if (string.IsNullOrEmpty(fullPath)) return false;
            int i = fullPath.IndexOf(":/", StringComparison.Ordinal);
            if (i <= 0) return false;
            string p = fullPath.Substring(0, i);
            if (p.IndexOf('.') < 0 || p.IndexOf('/') >= 0 || p.IndexOf('\\') >= 0) return false; // "C:/..." and loose paths
            package = p;
            path = fullPath.Substring(i + 2).Replace('\\', '/').TrimStart('/');
            return path.Length > 0;
        }

        /// <summary>The button text: VaM's own name with the class in front ("[Main] TestScene"); unchanged when not classified.</summary>
        public static string Label(string name, string kind)
        {
            switch (kind)
            {
                case "main": return "[Main] " + name;
                case "variant": return "[Variant] " + name;
                case "lite": return "[Lite] " + name;
                case "lookdemo": return "[Look demo] " + name;
                default: return name;
            }
        }
    }
}
