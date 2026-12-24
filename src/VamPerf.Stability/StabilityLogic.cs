using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace VamPerf.Stability
{
    /// <summary>What happens to one package reference of a scene when VaM loads it.</summary>
    internal enum RefState
    {
        Ok,           // that version (or, for .latest / .minN, a fitting one) is installed and enabled
        Substituted,  // the exact version is not there (or disabled): VaM takes the newest enabled version instead
        Disabled,     // the package is installed, but every version is disabled: VaM cannot use it
        Missing       // no version of the package is installed
    }

    internal sealed class PackageRef
    {
        public string Id;        // as written in the scene, e.g. "Author.Name.12", "Author.Name.latest", "Author.Name.min3"
        public string Group;     // "Author.Name"
        public string Spec;      // "12", "latest", "min3"
        public int Count;        // how many values of the scene name it
        public string Example;   // the first path found (says what kind of content it is)
        public RefState State;
        public int ResolvedVersion = -1; // the version VaM will use (Ok / Substituted)
    }

    /// <summary>
    /// Finds the package references in a scene's values and says what VaM will do with each. Unity-free; the rules are
    /// VaM's own (FileManager.NormalizeCommon, 1.22.0.13): an exact version that is missing or disabled falls back to the
    /// newest ENABLED version of that package; ".latest" = the newest enabled version; ".minN" = the lowest enabled
    /// version >= N, and nothing when there is none.
    /// </summary>
    internal static class PackageRefs
    {
        // VaM's own patterns are ^[^\.]+\.[^\.]+\.(latest|minN|N): ; '/' after the colon keeps "C:/..." style values out.
        private static readonly Regex Rx = new Regex(@"^([^\.:/\\]+\.[^\.:/\\]+)\.(latest|min[0-9]+|[0-9]+):/", RegexOptions.CultureInvariant);

        public static bool TryParse(string value, out string group, out string spec)
        {
            group = spec = null;
            if (string.IsNullOrEmpty(value) || value.Length < 7 || value.IndexOf(":/", StringComparison.Ordinal) < 5) return false;
            var m = Rx.Match(value);
            if (!m.Success) return false;
            group = m.Groups[1].Value;
            spec = m.Groups[2].Value;
            return true;
        }

        /// <summary>Counts one scene value into the table (values that name no package are ignored).</summary>
        public static void Add(Dictionary<string, PackageRef> into, string value)
        {
            string group, spec;
            if (!TryParse(value, out group, out spec)) return;
            string id = group + "." + spec;
            PackageRef r;
            if (!into.TryGetValue(id, out r)) into[id] = r = new PackageRef { Id = id, Group = group, Spec = spec, Example = value };
            r.Count++;
        }

        /// <summary>all / enabled: the installed and the enabled versions of a package group, ascending (null or empty = none).</summary>
        public static void Resolve(PackageRef r, int[] all, int[] enabled)
        {
            bool anyInstalled = all != null && all.Length > 0;
            bool anyEnabled = enabled != null && enabled.Length > 0;
            int newestEnabled = anyEnabled ? enabled[enabled.Length - 1] : -1;
            r.ResolvedVersion = -1;
            if (r.Spec == "latest")
            {
                if (anyEnabled) { r.State = RefState.Ok; r.ResolvedVersion = newestEnabled; }
                else r.State = anyInstalled ? RefState.Disabled : RefState.Missing;
                return;
            }
            if (r.Spec.StartsWith("min", StringComparison.Ordinal))
            {
                int want;
                if (!int.TryParse(r.Spec.Substring(3), out want)) { r.State = RefState.Missing; return; } // a number no package has
                if (anyEnabled)
                    foreach (int v in enabled)
                        if (want <= v) { r.State = RefState.Ok; r.ResolvedVersion = v; return; }
                // VaM leaves the path as it is: nothing loads. A version that is new enough but switched off = disabled;
                // none new enough at all = missing.
                r.State = RefState.Missing;
                if (anyInstalled)
                    foreach (int v in all)
                        if (want <= v) { r.State = RefState.Disabled; break; }
                return;
            }
            int exact;
            if (!int.TryParse(r.Spec, out exact)) exact = -1; // a number no package has: handled like any version that is not there
            if (anyEnabled && Array.IndexOf(enabled, exact) >= 0) { r.State = RefState.Ok; r.ResolvedVersion = exact; return; }
            if (anyEnabled) { r.State = RefState.Substituted; r.ResolvedVersion = newestEnabled; return; }
            r.State = anyInstalled ? RefState.Disabled : RefState.Missing;
        }

        /// <summary>The report lines: missing first, then disabled, then substituted; one line per package.</summary>
        public static List<string> Report(ICollection<PackageRef> refs, out int missing, out int disabled, out int substituted)
        {
            missing = disabled = substituted = 0;
            var list = new List<PackageRef>(refs);
            list.Sort((a, b) => a.State != b.State ? ((int)b.State).CompareTo((int)a.State) : string.CompareOrdinal(a.Id, b.Id));
            var lines = new List<string>();
            foreach (var r in list)
            {
                if (r.State == RefState.Ok) continue;
                if (r.State == RefState.Missing) missing++; else if (r.State == RefState.Disabled) disabled++; else substituted++;
                string what = r.State == RefState.Missing ? (r.Spec.StartsWith("min", StringComparison.Ordinal) ? "MISSING (needs version " + r.Spec.Substring(3) + " or newer)" : "MISSING")
                    : r.State == RefState.Disabled ? "DISABLED (installed, but switched off in the package manager)"
                    : "other version used: " + r.Group + "." + r.ResolvedVersion;
                lines.Add(r.Id + "  " + what + "  (" + r.Count + " reference" + (r.Count == 1 ? "" : "s") + ", e.g. " + r.Example + ")");
            }
            return lines;
        }
    }

    /// <summary>
    /// Explosion guard decision (Unity-free): a Person counts as exploding when a body part is faster than the limit for
    /// StepsNeeded physics steps in a row, or at once when a value is not a number. After a reset it is left alone for
    /// CooldownSeconds; MaxResets resets within WindowSeconds mean the reset does not help: give up on it for GiveUpSeconds.
    /// </summary>
    internal sealed class ExplosionWatch
    {
        public int StepsNeeded = 2, MaxResets = 3;
        public float CooldownSeconds = 2f, WindowSeconds = 15f, GiveUpSeconds = 30f;
        private int _hot;
        private float _quietUntil = -1f;
        private readonly List<float> _resets = new List<float>();
        public int Resets { get; private set; }
        public bool GaveUp { get; private set; }

        /// <summary>One physics step. Returns true when the Person should be reset now.</summary>
        public bool Step(float now, bool tooFast, bool notANumber)
        {
            if (now < _quietUntil) { _hot = 0; return false; }
            if (GaveUp) GaveUp = false; // the pause is over
            if (!tooFast && !notANumber) { _hot = 0; return false; }
            _hot++;
            if (!notANumber && _hot < StepsNeeded) return false;
            _hot = 0;
            _resets.RemoveAll(t => now - t > WindowSeconds);
            if (_resets.Count >= MaxResets)
            {
                GaveUp = true;
                _resets.Clear();
                _quietUntil = now + GiveUpSeconds;
                return false;
            }
            _resets.Add(now);
            Resets++;
            _quietUntil = now + CooldownSeconds;
            return true;
        }
    }

    /// <summary>Speed limit of the soft start after a load: from StartSpeed up to FullSpeed over Seconds, then no limit (-1).</summary>
    internal static class SoftStart
    {
        public static float Limit(float sinceRelease, float seconds, float startSpeed, float fullSpeed)
        {
            if (seconds <= 0f || sinceRelease >= seconds) return -1f;
            if (sinceRelease <= 0f) return startSpeed;
            float k = sinceRelease / seconds;
            return startSpeed + (fullSpeed - startSpeed) * k * k; // slow at first: the first tenths are where the jump happens
        }
    }

    /// <summary>Autosave slots (Unity-free): autosave_1..N, the next one written is the oldest (or the first free one).</summary>
    internal static class AutosaveSlots
    {
        public static string Name(int slot) { return "autosave_" + slot + ".json"; }

        /// <summary>N of "autosave_N.json" (or its .tmp), 0 for any other file.</summary>
        public static int SlotOf(string file, out bool tmp)
        {
            tmp = file.EndsWith(".tmp", StringComparison.Ordinal);
            int n;
            return file.StartsWith("autosave_", StringComparison.Ordinal) && int.TryParse(file.Substring(9).Split('.')[0], out n) && n > 0 && file == Name(n) + (tmp ? ".tmp" : "") ? n : 0;
        }

        /// <summary>stamps[i] = last write time of slot i+1 in ticks, 0 when the slot is free.</summary>
        public static int Next(long[] stamps)
        {
            int best = 0;
            for (int i = 0; i < stamps.Length; i++)
            {
                if (stamps[i] == 0) return i + 1;
                if (stamps[i] < stamps[best]) best = i;
            }
            return best + 1;
        }
    }

    /// <summary>File writes that never leave a moment without a whole file under the final name (Unity-free).</summary>
    internal static class SafeFile
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FlushFileBuffers(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool MoveFileEx(string from, string to, int flags);

        /// <summary>Through target.tmp. When only the last step fails, the finished .tmp stays: the next start takes it (AutosaveRecovery).</summary>
        public static void Save(string target, byte[] bytes)
        {
            string tmp = target + ".tmp";
            try { WriteFlushed(tmp, bytes); }
            catch { try { File.Delete(tmp); } catch { } throw; } // a cut-off file must not be taken for a finished one at the next start
            Replace(tmp, target);
        }

        // Written and forced to the disk: a power cut can zero-fill files written shortly before.
        public static void WriteFlushed(string path, byte[] bytes)
        {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush();
#pragma warning disable 618
                FlushFileBuffers(fs.Handle);
#pragma warning restore 618
            }
        }

        // One step for Windows, back only when it is on the disk (9 = replace existing 1 + write through 8)
        public static void Replace(string tmp, string target)
        {
            if (!MoveFileEx(tmp, target, 9)) throw new IOException(Path.GetFileName(tmp) + " could not be renamed (Windows error " + Marshal.GetLastWin32Error() + ")");
        }
    }

    /// <summary>
    /// When a scene of ours (crash recovery, the hub's Play scene) may load after VaM's start (Unity-free): 60 frames and 1.5 s after
    /// VaM's own start scene (its load coroutine still runs some frames after isLoading goes false). With VaM's start screen on (its
    /// default) VaM loads no scene at all: then the same time after VaM is ready. Any other load is the user's choice: ours is dropped.
    /// </summary>
    internal sealed class StartGate
    {
        private int _frame = -1;
        private float _time;
        private bool _wasLoading, _loadSeen;
        public bool Dropped { get; private set; }

        /// <summary>Every frame. ownStart = the scene loading now is VaM's own start scene; ready = VaM is up and asks nothing. true = load now.</summary>
        public bool Step(bool loading, bool ownStart, bool ready, int frame, float now)
        {
            if (loading && !_wasLoading) { if (_loadSeen || !ownStart) Dropped = true; _loadSeen = true; }
            _wasLoading = loading;
            if (Dropped || loading || !ready) { _frame = -1; return false; }
            if (_frame < 0) { _frame = frame + 60; _time = now + 1.5f; }
            return frame >= _frame && now >= _time;
        }
    }

    /// <summary>One file of the autosave folder as the recovery decision sees it.</summary>
    internal sealed class SlotFile
    {
        public int Slot;          // N of autosave_N.json
        public bool IsTmp;        // autosave_N.json.tmp (a write that was on its way)
        public long TimeTicks;    // last write time
        public bool Complete;     // looks like a whole scene file: starts with '{', ends with '}', no zero bytes
    }

    internal sealed class RecoveryPlan
    {
        public readonly List<int> DeleteTmp = new List<int>();     // slots whose .tmp is removed
        public readonly List<int> RenameTmp = new List<int>();     // slots whose .tmp becomes (or replaces) the slot file
        public int RecoverSlot;                                    // 0 = nothing to recover
        public long RecoverTicks;
        public bool TooOld;                                        // the session began longer ago than the limit: keep its work, do not load it by itself
        public string Why = "";                                    // why nothing is recovered (for the log)
    }

    /// <summary>
    /// What to do with the autosave folder at start (Unity-free). A file counts only when it is Complete: power
    /// cuts leave zero-filled files, and a write that threw leaves a cut-off .tmp.
    /// - a complete .tmp whose slot file is missing, damaged or older = the cut came after the write and before the rename: it is
    ///   the newer save and becomes the slot; every other .tmp is removed;
    /// - recovery only when the session marker exists and its time can be read: the newest complete slot written at or after the
    ///   marker's time (TooOld when the marker is older than maxAgeTicks).
    /// </summary>
    internal static class AutosaveRecovery
    {
        public static RecoveryPlan Plan(IList<SlotFile> files, bool markerExists, long markerTicks, long nowTicks, long maxAgeTicks)
        {
            var plan = new RecoveryPlan();
            var slots = new Dictionary<int, SlotFile>();
            foreach (SlotFile f in files) if (!f.IsTmp) slots[f.Slot] = f;
            foreach (SlotFile f in files)
            {
                if (!f.IsTmp) continue;
                SlotFile old;
                if (f.Complete && (!slots.TryGetValue(f.Slot, out old) || !old.Complete || f.TimeTicks > old.TimeTicks)) { plan.RenameTmp.Add(f.Slot); slots[f.Slot] = new SlotFile { Slot = f.Slot, TimeTicks = f.TimeTicks, Complete = true }; }
                else plan.DeleteTmp.Add(f.Slot);
            }
            if (!markerExists) { plan.Why = "the last session ended normally"; return plan; }
            if (markerTicks <= 0) { plan.Why = "the session marker cannot be read"; return plan; }
            plan.TooOld = nowTicks - markerTicks > maxAgeTicks;
            foreach (SlotFile f in slots.Values)
                if (f.Complete && f.TimeTicks >= markerTicks && f.TimeTicks > plan.RecoverTicks) { plan.RecoverSlot = f.Slot; plan.RecoverTicks = f.TimeTicks; }
            if (plan.RecoverSlot == 0) plan.Why = "that session has no complete autosave";
            return plan;
        }

        /// <summary>Every autosave in the folder, also of slots above today's Slots setting (it may have been lowered since).</summary>
        public static List<SlotFile> Files(string folder)
        {
            var files = new List<SlotFile>();
            if (!Directory.Exists(folder)) return files;
            foreach (string f in Directory.GetFiles(folder, "autosave_*"))
            {
                bool tmp;
                int slot = AutosaveSlots.SlotOf(Path.GetFileName(f), out tmp);
                if (slot > 0) files.Add(new SlotFile { Slot = slot, IsTmp = tmp, TimeTicks = File.GetLastWriteTime(f).Ticks, Complete = Complete(f) });
            }
            return files;
        }

        // Does the file look like a whole scene file? (a power cut leaves zero-filled files; a write that failed leaves a cut-off one)
        public static bool Complete(string file)
        {
            try
            {
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long length = fs.Length;
                    var head = new byte[(int)Math.Min(4096, length)];
                    int n = fs.Read(head, 0, head.Length);
                    if (n < head.Length) Array.Resize(ref head, n);
                    var tail = new byte[(int)Math.Min(4096, length)];
                    fs.Seek(-tail.Length, SeekOrigin.End);
                    n = fs.Read(tail, 0, tail.Length);
                    if (n < tail.Length) Array.Resize(ref tail, n);
                    return LooksComplete(head, tail, length);
                }
            }
            catch { return false; }
        }

        /// <summary>head / tail: the first and last bytes of the file (a few KB each); length: the whole file's size.</summary>
        public static bool LooksComplete(byte[] head, byte[] tail, long length)
        {
            if (length < 2 || head == null || tail == null) return false;
            foreach (byte b in head) if (b == 0) return false;
            foreach (byte b in tail) if (b == 0) return false;
            int i = 0;
            if (head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) i = 3; // UTF-8 mark
            while (i < head.Length && (head[i] == ' ' || head[i] == '\t' || head[i] == '\r' || head[i] == '\n')) i++;
            if (i >= head.Length || head[i] != '{') return false;
            int j = tail.Length - 1;
            while (j >= 0 && (tail[j] == ' ' || tail[j] == '\t' || tail[j] == '\r' || tail[j] == '\n')) j--;
            return j >= 0 && tail[j] == '}';
        }
    }

    /// <summary>FasterTextures: requests with the same key can share one file of VaM's texture cache, whose name holds the image's file name
    /// and options but no folder or package.</summary>
    internal static class TextureKey
    {
        private static readonly char[] Slashes = { '/', '\\' };

        /// <param name="signature">VaM's own: the path with the options behind it</param>
        public static string Of(string path, string signature) { return signature.Substring(path.LastIndexOfAny(Slashes) + 1); }
    }

    /// <summary>
    /// The recovered_ copies of crashed sessions (about 8 MB each): the newest five always stay; an older one goes two weeks after it was
    /// made, so a row of crashes never removes work nobody has looked at yet. One with a file beside it (the picture VaM writes when a
    /// scene is saved over it, a favourite) belongs to the user and is never touched.
    /// </summary>
    internal static class RecoveredCopies
    {
        public static string Name(DateTime autosaved) { return "recovered_" + autosaved.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".json"; }

        /// <returns>the names of the files it removed</returns>
        public static List<string> Prune(string folder, DateTime now)
        {
            var names = new List<string>();
            foreach (string f in Directory.GetFiles(folder, "recovered_*.json")) if (Regex.IsMatch(Path.GetFileName(f), @"^recovered_\d{8}_\d{6}\.json$")) names.Add(Path.GetFileName(f));
            names.Sort(StringComparer.Ordinal); // the time in the name: the newest last
            var gone = new List<string>();
            for (int i = 0; i < names.Count - 5; i++)
            {
                string f = Path.Combine(folder, names[i]);
                if ((now - File.GetLastWriteTime(f)).TotalDays <= 14 || Directory.GetFiles(folder, Path.GetFileNameWithoutExtension(f) + ".*").Length > 1) continue;
                try { File.Delete(f); gone.Add(names[i]); } catch { } // held by another program: next time
            }
            return gone;
        }
    }

    /// <summary>
    /// The hub's "Play scene" request: BepInEx\VamPerf\start_scene.txt = one line with the scene as VaM's Load() takes it
    /// ("Author.Pkg.N:/Saves/scene/x.json" or "Saves/scene/x.json"), optional second line "written=&lt;unix seconds&gt;"
    /// (else the file's own time). Any program can write that file, so only a relative scene path is taken.
    /// </summary>
    internal static class StartRequest
    {
        public const long MaxAgeSeconds = 300, MaxAheadSeconds = 60;

        public static bool Parse(string text, long fileUnix, long nowUnix, out string path, out string why)
        {
            path = null; why = null;
            var lines = (text ?? "").Replace("\uFEFF", "").Replace("\r", "").Split('\n');
            string p = lines[0].Trim();
            long written = fileUnix;
            for (int i = 1; i < lines.Length; i++)
            {
                string l = lines[i].Trim();
                if (!l.StartsWith("written=")) continue;
                if (!long.TryParse(l.Substring(8), out written)) { why = "unreadable line '" + l + "'"; return false; }
            }
            if (p.Length == 0) { why = "no scene named"; return false; }
            if (nowUnix - written > MaxAgeSeconds) { why = "written " + (nowUnix - written) + " s ago (more than " + MaxAgeSeconds + ")"; return false; }
            if (written - nowUnix > MaxAheadSeconds) { why = "written in the future"; return false; }
            p = p.Replace('\\', '/');
            // a ':' only as a package reference "Author.Name.Version:/..." (drive letters, "C:x" drive-relative paths and streams refused)
            bool pkg = Regex.IsMatch(p, @"^[^/:]+\.[^/:]+\.[^/:]+:/[^:]*$");
            if (p.StartsWith("/") || (p.Contains(":") && !pkg)) { why = "not a path inside VaM's folder or a package: " + p; return false; }
            if (("/" + p + "/").Contains("/../")) { why = "'..' in the path: " + p; return false; }
            if (!p.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) { why = "not a scene file (.json): " + p; return false; }
            path = p;
            return true;
        }
    }
    /// <summary>
    /// The hub's "download all missing packages" (get_missing.txt, written by the hub while VaM is closed): line 1 "download-all-missing",
    /// optional "written=<unix s>" (else the file's own time) and "quit=0|1" (quit VaM when done). Same age rules as StartRequest.
    /// </summary>
    internal static class GetMissingRequest
    {
        public static bool Parse(string text, long fileUnix, long nowUnix, out bool quit, out string why)
        {
            quit = false; why = null;
            var lines = (text ?? "").Replace("\uFEFF", "").Replace("\r", "").Split('\n');
            if (lines[0].Trim() != "download-all-missing") { why = "first line is not 'download-all-missing'"; return false; }
            long written = fileUnix;
            for (int i = 1; i < lines.Length; i++)
            {
                string l = lines[i].Trim();
                if (l.StartsWith("written=")) { if (!long.TryParse(l.Substring(8), out written)) { why = "unreadable line '" + l + "'"; return false; } }
                else if (l.StartsWith("quit=")) { string v = l.Substring(5); if (v != "0" && v != "1") { why = "unreadable line '" + l + "'"; return false; } quit = v == "1"; }
            }
            if (nowUnix - written > StartRequest.MaxAgeSeconds) { why = "written " + (nowUnix - written) + " s ago (more than " + StartRequest.MaxAgeSeconds + ")"; return false; }
            if (written - nowUnix > StartRequest.MaxAheadSeconds) { why = "written in the future"; return false; }
            return true;
        }
    }
}
