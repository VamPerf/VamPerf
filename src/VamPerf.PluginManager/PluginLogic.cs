using System;
using System.Collections.Generic;
using System.Globalization;
using VamPerf.RealismStack;

namespace VamPerf.PluginManager
{
    /// <summary>A plugin file as VaM names it: "Author.Name.4:/Custom/Scripts/.../X.cslist", ".latest", or a loose file.</summary>
    public sealed class PluginRef
    {
        public const int Latest = int.MaxValue, NoVersion = -1;
        public string Package = "", Path = "", Name = "", Url = "";
        public int Version = NoVersion;
        /// <summary>The same plugin across versions of its package.</summary>
        public string Key { get { return Package + ":/" + Path; } }

        public static PluginRef Parse(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            var r = new PluginRef { Url = url };
            string u = url.Replace('\\', '/');
            int c = u.IndexOf(":/", StringComparison.Ordinal);
            if (c > 0)
            {
                string uid = u.Substring(0, c);
                r.Path = u.Substring(c + 2);
                int dot = uid.LastIndexOf('.');
                string v = dot > 0 ? uid.Substring(dot + 1) : "";
                int n;
                if (v == "latest") { r.Package = uid.Substring(0, dot); r.Version = Latest; }
                else if (v.StartsWith("min", StringComparison.Ordinal) && int.TryParse(v.Substring(3), NumberStyles.None, CultureInfo.InvariantCulture, out n)) { r.Package = uid.Substring(0, dot); r.Version = n; }
                else if (int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out n)) { r.Package = uid.Substring(0, dot); r.Version = n; }
                else r.Package = uid;
            }
            else r.Path = u;
            string file = r.Path.Substring(r.Path.LastIndexOf('/') + 1);
            int ext = file.LastIndexOf('.');
            r.Name = ext > 0 ? file.Substring(0, ext) : file;
            return r;
        }
    }

    public sealed class CatalogEntry
    {
        public string Key, Name, Newest;
        public readonly List<int> Versions = new List<int>();
        public bool Duplicate; // the same file (path in Custom/Scripts) is also installed from another package or loose
        public int Copies;     // how many other places have it
    }

    /// <summary>Installed plugins: one entry per plugin, its newest installed version, duplicates flagged.</summary>
    public static class PluginCatalog
    {
        public static bool IsPluginFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string p = path.Replace('\\', '/');
            int c = p.IndexOf(":/", StringComparison.Ordinal);
            if (c >= 0) p = p.Substring(c + 2);
            return p.StartsWith("Custom/Scripts/", StringComparison.OrdinalIgnoreCase) &&
                   (p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".cslist", StringComparison.OrdinalIgnoreCase));
        }

        public static List<CatalogEntry> Build(IEnumerable<string> urls)
        {
            var byKey = new Dictionary<string, CatalogEntry>();
            var order = new List<CatalogEntry>();
            var newestVersion = new Dictionary<string, int>();
            var refs = new List<PluginRef>();
            var listFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // "Package:/folder/" of every .cslist
            foreach (var url in urls)
            {
                var r = PluginRef.Parse(url);
                if (r == null) continue;
                refs.Add(r);
                if (r.Path.EndsWith(".cslist", StringComparison.OrdinalIgnoreCase)) listFolders.Add(r.Package + ":/" + r.Path.Substring(0, r.Path.LastIndexOf('/') + 1));
            }
            foreach (var r in refs)
            {
                if (IsPartOfList(r, listFolders)) continue;
                CatalogEntry e;
                if (!byKey.TryGetValue(r.Key, out e)) { e = new CatalogEntry { Key = r.Key, Name = r.Name, Newest = r.Url }; byKey[r.Key] = e; order.Add(e); newestVersion[r.Key] = r.Version; }
                if (r.Version != PluginRef.NoVersion && !e.Versions.Contains(r.Version)) e.Versions.Add(r.Version);
                if (r.Version > newestVersion[r.Key]) { newestVersion[r.Key] = r.Version; e.Newest = r.Url; }
            }
            // a copy = the same file (path inside Custom/Scripts) from another package or loose; a shared file NAME is not
            var paths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in order) { e.Versions.Sort(); string p = PathOf(e.Key); int n; paths[p] = paths.TryGetValue(p, out n) ? n + 1 : 1; }
            foreach (var e in order) { e.Copies = paths[PathOf(e.Key)] - 1; e.Duplicate = e.Copies > 0; }
            return order;
        }

        private static string PathOf(string key) { return key.Substring(key.IndexOf(":/", StringComparison.Ordinal) + 2); }

        // a .cs in or below the folder of a .cslist of the same package is one of that list's parts
        private static bool IsPartOfList(PluginRef r, HashSet<string> listFolders)
        {
            if (!r.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return false;
            for (int s = r.Path.LastIndexOf('/'); s > 0; s = r.Path.LastIndexOf('/', s - 1))
                if (listFolders.Contains(r.Package + ":/" + r.Path.Substring(0, s + 1))) return true;
            return false;
        }
    }

    /// <summary>VaM stores a preset named N as "Preset_N.vap" (its preset manager adds the prefix); kits are shown by N.</summary>
    public static class KitFiles
    {
        public const string Prefix = "Preset_";

        public static string FileName(string name)
        {
            string n = (name ?? "").Trim().Replace('\\', '/');
            int s = n.LastIndexOf('/');
            return n.Substring(0, s + 1) + Prefix + n.Substring(s + 1) + ".vap";
        }

        public static string DisplayName(string file)
        {
            string f = (file ?? "").Replace('\\', '/');
            if (f.EndsWith(".vap", StringComparison.OrdinalIgnoreCase)) f = f.Substring(0, f.Length - 4);
            int s = f.LastIndexOf('/');
            string leaf = f.Substring(s + 1);
            if (leaf.StartsWith(Prefix, StringComparison.Ordinal)) leaf = leaf.Substring(Prefix.Length);
            return f.Substring(0, s + 1) + leaf;
        }

        private static readonly System.Text.RegularExpressions.Regex PluginVersion =
            new System.Text.RegularExpressions.Regex("(\"plugin#\\d+\"\\s*:\\s*\")([^\"/:]+?)\\.(?:\\d+|min\\d+)(:/)");

        private static readonly System.Text.RegularExpressions.Regex PluginEntry =
            new System.Text.RegularExpressions.Regex("\"(plugin#\\d+)\"\\s*:\\s*\"([^\"]+)\"");

        /// <summary>The kit's plugins as (id "plugin#N", url), in file order.</summary>
        public static List<KeyValuePair<string, string>> Plugins(string vapJson)
        {
            var l = new List<KeyValuePair<string, string>>();
            foreach (System.Text.RegularExpressions.Match m in PluginEntry.Matches(vapJson ?? ""))
                l.Add(new KeyValuePair<string, string>(m.Groups[1].Value, m.Groups[2].Value));
            return l;
        }

        /// <summary>The kit's plugin ids the atom already runs (the same plugin in any version, or the same loose file):
        /// adding them again would run them twice (VaM's merge load adds, it does not replace).</summary>
        public static List<string> AlreadyThere(List<KeyValuePair<string, string>> kitPlugins, IEnumerable<string> atomUrls)
        {
            var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var u in atomUrls) { var r = PluginRef.Parse(u); if (r != null) have.Add(r.Key); }
            var skip = new List<string>();
            foreach (var p in kitPlugins) { var r = PluginRef.Parse(p.Value); if (r != null && have.Contains(r.Key)) skip.Add(p.Key); }
            return skip;
        }

        /// <summary>A kit's plugin list ("plugin#N" : "Author.Name.12:/...") pointed at VaM's ".latest" of each package, so a kit
        /// always loads the newest installed version; loose plugins and the plugins' own settings are left as they are.</summary>
        public static string UseNewest(string vapJson, out int changed)
        {
            int n = 0;
            string r = PluginVersion.Replace(vapJson ?? "", m => { n++; return m.Groups[1].Value + m.Groups[2].Value + ".latest" + m.Groups[3].Value; });
            changed = n;
            return r;
        }
    }

    public sealed class AutoRule
    {
        public bool Scene, Session, FirstOnly;
        public string Gender = "", Kit = ""; // Gender "" = any Person
    }

    /// <summary>
    /// Rules that apply a kit at every scene load, one per line (or ';'): "female = Realistic", "first male = Embody",
    /// "all = Base" (every Person), "scene = Cinematic" (the scene's session plugins); '#' starts a comment.
    /// </summary>
    public static class AutoRules
    {
        public const string SceneTarget = "(scene)", SessionTarget = "(session)";

        public static List<AutoRule> Parse(string text, List<string> errors)
        {
            var rules = new List<AutoRule>();
            foreach (var raw in (text ?? "").Split(new[] { '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                int hash = line.IndexOf('#');
                if (hash >= 0) line = line.Substring(0, hash).Trim();
                if (line.Length == 0) continue;
                int eq = line.IndexOf('=');
                string who = eq > 0 ? line.Substring(0, eq).Trim().ToLowerInvariant() : "", kit = eq > 0 ? line.Substring(eq + 1).Trim() : "";
                var r = new AutoRule { Kit = kit };
                if (who.StartsWith("first ", StringComparison.Ordinal)) { r.FirstOnly = true; who = who.Substring(6).Trim(); }
                if (who == "scene" && !r.FirstOnly) r.Scene = true;
                else if (who == "female" || who == "male") r.Gender = who;
                else if (who != "all" && who != "person" && who != "persons") who = null;
                if (who == null || kit.Length == 0) { if (errors != null) errors.Add("not understood: '" + raw.Trim() + "' (e.g. 'female = MyKit', 'first male = Embody', 'all = Base', 'scene = Look')"); continue; }
                rules.Add(r);
            }
            return rules;
        }

        /// <summary>(Person uid or SceneTarget, kit) in rule order; persons = (uid, "female" / "male") in scene order.</summary>
        public static List<KeyValuePair<string, string>> Targets(List<AutoRule> rules, IList<KeyValuePair<string, string>> persons)
        {
            var t = new List<KeyValuePair<string, string>>();
            foreach (var r in rules)
            {
                if (r.Scene) { t.Add(new KeyValuePair<string, string>(SceneTarget, r.Kit)); continue; }
                if (r.Session) { t.Add(new KeyValuePair<string, string>(SessionTarget, r.Kit)); continue; }
                foreach (var p in persons)
                {
                    if (r.Gender.Length > 0 && !string.Equals(p.Value, r.Gender, StringComparison.OrdinalIgnoreCase)) continue;
                    t.Add(new KeyValuePair<string, string>(p.Key, r.Kit));
                    if (r.FirstOnly) break;
                }
            }
            return t;
        }
    }

    /// <summary>One entry of the hub's launch profile (BepInEx\VamPerf\launch_profile.json, format 1).</summary>
    public sealed class ProfileEntry { public string Id = "", Package = "", Kit = "", Target = "", Mode = "both"; }

    /// <summary>
    /// The hub's launch profile turned into kit rules for this run: target female / male / firstFemale / firstMale / all / scene /
    /// session; mode vr / desktop / both against how VaM runs; an entry whose package is not installed (or disabled) is skipped.
    /// Every skip is noted.
    /// </summary>
    public static class LaunchProfile
    {
        public static List<AutoRule> ToRules(IList<ProfileEntry> entries, bool vr, Func<string, bool> packageInstalled, List<string> notes)
        {
            var rules = new List<AutoRule>();
            foreach (var e in entries ?? new List<ProfileEntry>())
            {
                string name = e.Id.Length > 0 ? e.Id : e.Kit, mode = (e.Mode ?? "both").Trim().ToLowerInvariant();
                if ((mode == "vr" && !vr) || (mode == "desktop" && vr)) { if (notes != null) notes.Add(name + ": " + mode + " only"); continue; }
                if (!string.IsNullOrEmpty(e.Package) && packageInstalled != null && !packageInstalled(e.Package)) { if (notes != null) notes.Add(name + ": package " + e.Package + " not installed or disabled"); continue; }
                var r = new AutoRule { Kit = e.Kit ?? "" };
                switch ((e.Target ?? "").Trim().ToLowerInvariant())
                {
                    case "female": r.Gender = "female"; break;
                    case "male": r.Gender = "male"; break;
                    case "firstfemale": r.Gender = "female"; r.FirstOnly = true; break;
                    case "firstmale": r.Gender = "male"; r.FirstOnly = true; break;
                    case "all": break;
                    case "scene": r.Scene = true; break;
                    case "session": r.Session = true; break;
                    default: if (notes != null) notes.Add(name + ": target '" + e.Target + "' not known"); continue;
                }
                if (r.Kit.Length == 0) { if (notes != null) notes.Add(name + ": no kit"); continue; }
                rules.Add(r);
            }
            return rules;
        }
    }

    /// <summary>The hub's request for a parameter scan of every installed plugin (BepInEx\VamPerf\scan_params.txt): line 1
    /// "scan-params", then "written=&lt;unix s&gt;", "quit=1" (VaM quits when done), "trust=Author.Name;..." (packages the user
    /// switched on in the hub). Older than 10 min = ignored (a leftover must not start a scan).</summary>
    public sealed class ScanRequest
    {
        public bool Quit;
        public readonly HashSet<string> Trust = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static ScanRequest Parse(string text, long nowUnix)
        {
            var lines = (text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0 || lines[0].Trim() != "scan-params") return null;
            var r = new ScanRequest(); long written = -1;
            foreach (var raw in lines)
            {
                string l = raw.Trim(); int eq = l.IndexOf('=');
                if (eq <= 0) continue;
                string k = l.Substring(0, eq).Trim(), v = l.Substring(eq + 1).Trim();
                if (k == "written") long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out written);
                else if (k == "quit") r.Quit = v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
                else if (k == "trust") foreach (var p in v.Split(';')) if (p.Trim().Length > 0) r.Trust.Add(p.Trim());
            }
            return written >= 0 && nowUnix - written <= 600 && nowUnix - written >= -60 ? r : null;
        }
    }

    public static class ScanPlan
    {
        /// <summary>Plugins the scan may load: loose files, packages VaM trusts already (pluginsAlwaysEnabled) and packages the
        /// hub lists; every other one goes to skipped (VaM would ask the user).</summary>
        public static List<string> Pick(IEnumerable<string> urls, Func<string, bool> alwaysEnabled, ICollection<string> trust, List<string> skipped)
        {
            var l = new List<string>();
            foreach (var u in urls)
            {
                var r = PluginRef.Parse(u);
                if (r == null) continue;
                if (r.Package.Length == 0 || (trust != null && trust.Contains(r.Package)) || (alwaysEnabled != null && alwaysEnabled(r.Package))) l.Add(u);
                else if (skipped != null) skipped.Add(u);
            }
            return l;
        }

        /// <summary>Where a plugin goes (person / session); a best guess from the file name, Persons by default.</summary>
        public static string Target(string url)
        {
            var r = PluginRef.Parse(url);
            return r != null && r.Name.IndexOf("session", StringComparison.OrdinalIgnoreCase) >= 0 ? "session" : "person";
        }
    }

    /// <summary>Rules of the hub's Scene Studio live link (studio_cmd.json).</summary>
    public static class StudioRules
    {
        /// <summary>The path VaM may save to (relative, below Saves\scene, a .json, no ".."), with backslashes; null = refused.</summary>
        public static string SavePath(string rel)
        {
            string p = (rel ?? "").Trim().Replace('/', '\\');
            if (p.Length == 0 || p.Contains("..") || p.Contains(":") || p.StartsWith("\\", StringComparison.Ordinal)) return null;
            if (!p.StartsWith("Saves\\scene\\", StringComparison.OrdinalIgnoreCase) || !p.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return null;
            return p;
        }

        /// <summary>The command file names the scene VaM has open (slashes and case ignored).</summary>
        public static bool SameScene(string a, string b)
        {
            string x = (a ?? "").Trim().Replace('\\', '/'), y = (b ?? "").Trim().Replace('\\', '/');
            if (x.Length == 0 || y.Length == 0) return false;
            if (string.Equals(x, y, StringComparison.OrdinalIgnoreCase)) return true;
            return EndsAtFolder(x, y) || EndsAtFolder(y, x); // the hub may send a full path, VaM names it from its own folder
        }

        private static bool EndsAtFolder(string longer, string end)
        {
            return longer.Length > end.Length && longer.EndsWith(end, StringComparison.OrdinalIgnoreCase) && longer[longer.Length - end.Length - 1] == '/';
        }

        /// <summary>A command file older than 5 minutes is a leftover ([Studio] switched on by hand with yesterday's file there).</summary>
        public static bool Fresh(DateTime writtenUtc, DateTime nowUtc) { return (nowUtc - writtenUtc).TotalSeconds <= 300.0; }

        /// <summary>A scene file VaM wrote to its end (VaM only logs a failed save); null = no file.</summary>
        public static bool WholeScene(string text)
        {
            string t = (text ?? "").Trim();
            return t.StartsWith("{", StringComparison.Ordinal) && t.EndsWith("}", StringComparison.Ordinal);
        }

        /// <summary>"plugin#N" of a plugin's storable id "plugin#N_Class"; null = another storable.</summary>
        public static string PluginKey(string storable)
        {
            int u = (storable ?? "").IndexOf('_');
            return u > 0 && storable.StartsWith("plugin#", StringComparison.Ordinal) ? storable.Substring(0, u) : null;
        }
    }

    /// <summary>The plugin behind the number the hub's scene file gives it. VaM numbers the running plugins itself (a kit added
    /// after the load takes the next numbers, a merge renumbers them all), so the hub's "plugin#1" can be another plugin there.</summary>
    public sealed class HubPlugins<TManager, TPlugin> where TPlugin : class
    {
        private readonly Dictionary<TManager, Dictionary<string, TPlugin>> _known = new Dictionary<TManager, Dictionary<string, TPlugin>>();

        public void Clear() { _known.Clear(); }

        public void Add(TManager manager, string key, TPlugin plugin)
        {
            Dictionary<string, TPlugin> d;
            if (!_known.TryGetValue(manager, out d)) _known[manager] = d = new Dictionary<string, TPlugin>();
            d[key] = plugin;
        }

        /// <summary>null = the hub's scene has no such plugin, or it no longer runs.</summary>
        public TPlugin Find(TManager manager, string key, ICollection<TPlugin> running)
        {
            Dictionary<string, TPlugin> d; TPlugin p;
            return running != null && _known.TryGetValue(manager, out d) && d.TryGetValue(key, out p) && running.Contains(p) ? p : null;
        }
    }

    /// <summary>A kit's settings: "class_settings" { script class: { param: value } } when the hub wrote them (every script of a plugin has
    /// VaM's own "enabled"), else the older flat "settings" { param: value }, which go to every script.</summary>
    public sealed class KitSettings
    {
        private readonly Dictionary<string, string> _flat;
        private readonly Dictionary<string, Dictionary<string, string>> _byClass;
        private readonly int _all;
        public readonly List<string> Missing = new List<string>(); // not set on any script (yet)
        public int Set { get { return _all - Missing.Count; } }

        public KitSettings(Dictionary<string, string> flat, Dictionary<string, Dictionary<string, string>> byClass)
        {
            _flat = flat ?? new Dictionary<string, string>(); _byClass = byClass;
            if (byClass == null) Missing.AddRange(_flat.Keys);
            else foreach (var c in byClass) foreach (var k in c.Value.Keys) Missing.Add(c.Key + "." + k);
            _all = Missing.Count;
        }

        /// <param name="set">(param, value) on this script; false = it has no such parameter or the value is not valid</param>
        public void Apply(string scriptClass, Func<string, string, bool> set)
        {
            var mine = _flat;
            if (_byClass != null && !_byClass.TryGetValue(scriptClass, out mine)) return;
            foreach (var kv in mine) if (set(kv.Key, kv.Value)) Missing.Remove(_byClass != null ? scriptClass + "." + kv.Key : kv.Key);
        }
    }

    /// <summary>Asking = VaM's "allow plugins from ...?" question is open; None = no script and no question (not compiled, denied, or not started yet).</summary>
    public enum PluginState { None, Asking, Runs, Gone }

    /// <summary>Work for plugins whose scripts do not run yet (a kit's settings, the hub's edits), in the order it came. It ends when
    /// the plugin cannot start any more; a scene load drops all of it.</summary>
    public sealed class WaitingPlugins<TPlugin> where TPlugin : class
    {
        private const int OwnFrames = 10;                    // the scripts finish their own start first
        private const float NoScript = 10f, NoAnswer = 600f; // seconds
        private sealed class Item { public TPlugin Plugin; public Func<PluginState> State; public Action<string> Work; public float Added, Quiet; public int Ran; }
        private readonly List<Item> _items = new List<Item>();

        public int Count { get { return _items.Count; } }
        public void Clear() { _items.Clear(); }
        public bool Has(TPlugin plugin) { foreach (var i in _items) if (i.Plugin == plugin) return true; return false; }

        /// <param name="work">called once: null = the scripts run, else why they never will; no work = later work only waits behind this</param>
        public void Add(TPlugin plugin, float now, Func<PluginState> state, Action<string> work)
        {
            _items.Add(new Item { Plugin = plugin, State = state, Work = work, Added = now, Quiet = now });
        }

        public void Tick(float now)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                var it = _items[i]; var s = it.State();
                string why = null;
                if (s == PluginState.Runs) { if (it.Ran++ < OwnFrames) continue; }
                else if (s == PluginState.Gone) why = "the plugin was removed";
                else if (s == PluginState.Asking)
                {
                    it.Quiet = now;
                    if (now - it.Added < NoAnswer) continue;
                    why = "VaM's question about the plugin was not answered";
                }
                else if (now - it.Quiet < NoScript) continue;
                else why = "none of its scripts runs (not allowed, or see VaM's error log)";
                _items.RemoveAt(i--);
                if (it.Work != null) it.Work(why);
            }
        }
    }

    /// <summary>Parameter values as VaM writes them in scenes and presets (invariant numbers, colours as "h,s,v").</summary>
    public static class ParamText
    {
        public static bool Bool(string s, out bool v) { return bool.TryParse((s ?? "").Trim(), out v); }

        public static bool Float(string s, out float v)
        {
            return float.TryParse((s ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && !float.IsNaN(v) && !float.IsInfinity(v);
        }

        public static bool Hsv(string s, out float[] hsv)
        {
            hsv = null;
            var p = (s ?? "").Split(',');
            if (p.Length != 3) return false;
            var h = new float[3];
            for (int i = 0; i < 3; i++) if (!Float(p[i], out h[i])) return false;
            hsv = h; return true;
        }
    }

    /// <summary>Known clashes: two post-processing stacks in one scene; two physics plugins of the same kind on one Person.</summary>
    public static class Clashes
    {
        /// <param name="pluginsByAtom">atom uid -> its plugins' storable ids or class names</param>
        /// <param name="physicsGroup">name parts of plugins that drive the same physics (from the compatibility series)</param>
        public static List<string> Check(IDictionary<string, List<string>> pluginsByAtom, IList<string> physicsGroup)
        {
            var warnings = new List<string>();
            var stacks = new List<string>();
            foreach (var kv in pluginsByAtom)
            {
                var phys = new List<string>();
                foreach (var p in kv.Value)
                {
                    string s = PostStacks.Match(p);
                    if (s != null && !stacks.Contains(s + " (" + kv.Key + ")")) stacks.Add(s + " (" + kv.Key + ")");
                    foreach (var g in physicsGroup)
                        if (p != null && p.IndexOf(g, StringComparison.OrdinalIgnoreCase) >= 0 && !phys.Contains(g)) phys.Add(g);
                }
                if (phys.Count > 1) warnings.Add(kv.Key + ": " + string.Join(" + ", phys.ToArray()) + " both drive its physics");
            }
            var distinct = new List<string>();
            foreach (var s in stacks) { string n = s.Substring(0, s.IndexOf(" (", StringComparison.Ordinal)); if (!distinct.Contains(n)) distinct.Add(n); }
            if (distinct.Count > 1) warnings.Insert(0, "two post-processing stacks in this scene: " + string.Join(", ", stacks.ToArray()));
            return warnings;
        }

        /// <summary>One atom running two versions of the same plugin (they share files: e.g. Life 12 + 14 -> "asset bundle not valid").</summary>
        /// <param name="urlsByAtom">atom uid -> the plugin urls its plugin managers hold</param>
        public static List<string> Versions(IDictionary<string, List<string>> urlsByAtom)
        {
            var warnings = new List<string>();
            foreach (var kv in urlsByAtom)
            {
                var versions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var u in kv.Value)
                {
                    var r = PluginRef.Parse(u);
                    if (r == null || r.Package.Length == 0) continue;
                    string v = r.Version == PluginRef.Latest ? "latest" : r.Version == PluginRef.NoVersion ? "?" : r.Version.ToString(CultureInfo.InvariantCulture);
                    List<string> l;
                    if (!versions.TryGetValue(r.Key, out l)) { versions[r.Key] = l = new List<string>(); names[r.Key] = r.Package + " " + r.Name; }
                    if (!l.Contains(v)) l.Add(v);
                }
                foreach (var p in versions)
                    if (p.Value.Count > 1) warnings.Add(kv.Key + ": " + names[p.Key] + " in versions " + string.Join(" and ", p.Value.ToArray()) + " (they share files; keep one)");
            }
            return warnings;
        }
    }
}
