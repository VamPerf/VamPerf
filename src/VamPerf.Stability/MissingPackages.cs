using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using BepInEx.Configuration;
using MVR.FileManagement;
using SimpleJSON;

namespace VamPerf.Stability
{
    /// <summary>
    /// The packages a scene needs, checked against what is installed, at the start of every scene load. Reads the scene
    /// VaM has just parsed (SuperController.loadJson) and VaM's package index; changes nothing.
    /// </summary>
    internal sealed class MissingPackages
    {
        private readonly bool _vamLog, _banner;
        private readonly string[] _extra;

        public MissingPackages(ConfigFile cfg)
        {
            _banner = cfg.Bind("MissingPackages", "ShowOnScreen", true, "Show a short text at the top of the desktop window when a scene needs packages that are missing or disabled.").Value;
            _vamLog = cfg.Bind("MissingPackages", "ShowInVamMessageLog", false, "Also write one summary line into VaM's own message log.").Value;
            _extra = cfg.Bind("Test", "ExtraReferences", "", "Test only: values (';' between them) treated as if the scene contained them, e.g. Nobody.Nothing.1:/Custom/x.vam").Value.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
        }

        public void Scan(SuperController sc, bool merge)
        {
            var sw = Stopwatch.StartNew();
            var refs = new Dictionary<string, PackageRef>();
            int values = 0;
            JSONNode root = sc.loadJson;
            if (root != null)
            {
                var stack = new Stack<JSONNode>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    JSONNode n = stack.Pop();
                    if (n == null) continue;
                    if (n is JSONData) { values++; PackageRefs.Add(refs, n.Value); continue; }
                    foreach (JSONNode c in n.Childs) stack.Push(c);
                }
            }
            foreach (string x in _extra) PackageRefs.Add(refs, x.Trim());

            foreach (var r in refs.Values)
            {
                int[] all = null, enabled = null;
                VarPackageGroup g = FileManager.GetPackageGroup(r.Group);
                if (g != null && g.Packages != null)
                {
                    var a = new List<int>(); var e = new List<int>();
                    foreach (VarPackage p in g.Packages) { a.Add(p.Version); if (p.Enabled) e.Add(p.Version); }
                    a.Sort(); e.Sort();
                    all = a.ToArray(); enabled = e.ToArray();
                }
                PackageRefs.Resolve(r, all, enabled);
            }

            int missing, disabled, substituted;
            List<string> lines = PackageRefs.Report(refs.Values, out missing, out disabled, out substituted);

            // What the scene's own package declares (its meta.json, all levels) and VaM could not find: may be more than the scene uses.
            string scene = sc.LoadedSceneName ?? "";
            var declared = new List<string>();
            int colon = scene.IndexOf(":/", StringComparison.Ordinal);
            if (colon > 0)
            {
                VarPackage own = FileManager.GetPackage(scene.Substring(0, colon));
                if (own != null && own.PackageDependenciesMissing != null)
                    foreach (string d in own.PackageDependenciesMissing)
                    {
                        bool named = false;
                        string dg = FileManager.PackageIDToPackageGroupID(d);
                        foreach (var r in refs.Values) if (r.Group == dg) { named = true; break; }
                        if (!named) declared.Add(d);
                    }
                declared.Sort(StringComparer.Ordinal);
            }
            sw.Stop();

            var need = new List<string>();
            foreach (var r in refs.Values) if (r.State == RefState.Missing || r.State == RefState.Disabled) need.Add(r.Id);
            need.Sort(StringComparer.Ordinal);
            LoadStatus.Missing = need.ToArray();

            string head = "packages of " + (merge ? "merged " : "") + "scene '" + scene + "': " + refs.Count + " named in " + values + " values, " + missing + " missing, " + disabled + " disabled, "
                + substituted + " used in another version" + (declared.Count > 0 ? ", " + declared.Count + " more declared by the scene's package but not named by the scene" : "")
                + " (" + sw.Elapsed.TotalMilliseconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " ms)";
            StabilityPlugin.Log.LogInfo(head);
            foreach (string l in lines) StabilityPlugin.Log.LogInfo("  " + l);
            foreach (string d in declared) StabilityPlugin.Log.LogInfo("  " + d + "  declared by the scene's package, not installed (the scene itself does not name it)");

            try
            {
                var sb = new StringBuilder();
                sb.AppendLine(DateTime.Now.ToString("s") + "  " + head);
                foreach (string l in lines) sb.AppendLine(l);
                foreach (string d in declared) sb.AppendLine(d + "  declared by the scene's package, not installed (the scene itself does not name it)");
                if (need.Count > 0) sb.AppendLine("To get them: VaM's Package Manager -> the scene's package -> 'Scan Hub For Missing Packages', or the Hub page of each package.");
                File.WriteAllText(Path.Combine(StabilityPlugin.OutDir, "missing_packages.txt"), sb.ToString());
            }
            catch (Exception e) { StabilityPlugin.Log.LogWarning("missing_packages.txt not written: " + e.Message); }

            if (need.Count > 0)
            {
                string shortList = string.Join(", ", need.Count > 6 ? need.GetRange(0, 6).ToArray() : need.ToArray()) + (need.Count > 6 ? ", ... (+" + (need.Count - 6) + ")" : "");
                string text = "This scene needs " + need.Count + " package" + (need.Count == 1 ? "" : "s") + " that " + (need.Count == 1 ? "is" : "are") + " missing or disabled: " + shortList
                    + "\nFull list: BepInEx\\VamPerf\\missing_packages.txt";
                if (_banner) StabilityPlugin.Banner(text, 12f);
                if (_vamLog) SuperController.LogMessage("VamPerf: " + text.Replace("\n", " "));
            }
        }
    }
}
