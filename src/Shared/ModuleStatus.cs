using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace VamPerf.Shared
{
    /// <summary>
    /// Per-module status file for the hub's Modules screen (contract format 1):
    /// BepInEx\VamPerf\status\[Module].json { format, module, version, pid, started, updated, state, reason, parts, notes },
    /// written through .tmp + rename whenever the state, the reason or a part changes (never per frame, never kept open).
    /// State: running | off | failed | stoodDown. Any failure to write is swallowed: status must never break a module.
    /// </summary>
    internal sealed class ModuleStatus
    {
        public const string Running = "running", Off = "off", Failed = "failed", StoodDown = "stoodDown";

        private readonly string _module, _version, _file;
        private readonly long _started = Now();
        private readonly Dictionary<string, string> _parts = new Dictionary<string, string>();
        private readonly Dictionary<string, string> _partReasons = new Dictionary<string, string>();
        private readonly List<string> _partOrder = new List<string>();
        private readonly List<string> _notes = new List<string>();
        private string _state = Off, _reason = "";
        private bool _written;

        public ModuleStatus(string module, string version)
        {
            _module = module; _version = version;
            try { _file = Path.Combine(Path.Combine(Path.Combine(BepInEx.Paths.BepInExRootPath, "VamPerf"), "status"), module + ".json"); }
            catch { _file = null; }
        }

        /// <summary>Module state; written when it (or the reason) changes, and always the first time.</summary>
        public void Set(string state, string reason = "")
        {
            reason = reason ?? "";
            if (_written && state == _state && reason == _reason) return;
            _state = state; _reason = reason;
            Write();
        }

        /// <summary>A part's state, with an optional reason (partReasons; "" = none).</summary>
        public void Part(string name, string state, string reason = "")
        {
            string had, hadWhy;
            reason = reason ?? "";
            _partReasons.TryGetValue(name, out hadWhy);
            if (_parts.TryGetValue(name, out had) && had == state && (hadWhy ?? "") == reason) return;
            if (reason.Length > 0) _partReasons[name] = reason; else _partReasons.Remove(name);
            if (had == null) _partOrder.Add(name);
            _parts[name] = state;
            if (_written) Write();
        }

        public void Note(string note)
        {
            if (string.IsNullOrEmpty(note) || _notes.Contains(note)) return;
            if (_notes.Count == 5) _notes.RemoveAt(0);
            _notes.Add(note);
            if (_written) Write();
        }

        public string State { get { return _state; } }

        private void Write()
        {
            _written = true;
            if (_file == null) return;
            try
            {
                var sb = new StringBuilder("{\"format\":1,\"module\":").Append(Q(_module)).Append(",\"version\":").Append(Q(_version));
                int pid; try { pid = System.Diagnostics.Process.GetCurrentProcess().Id; } catch { pid = 0; }
                sb.Append(",\"pid\":").Append(pid).Append(",\"started\":").Append(_started).Append(",\"updated\":").Append(Now());
                sb.Append(",\"state\":").Append(Q(_state)).Append(",\"reason\":").Append(Q(_reason));
                if (_partOrder.Count > 0)
                {
                    sb.Append(",\"parts\":{");
                    for (int i = 0; i < _partOrder.Count; i++) sb.Append(i > 0 ? "," : "").Append(Q(_partOrder[i])).Append(':').Append(Q(_parts[_partOrder[i]]));
                    sb.Append('}');
                }
                if (_partReasons.Count > 0)
                {
                    sb.Append(",\"partReasons\":{"); bool first = true;
                    foreach (var p in _partOrder) { string r; if (!_partReasons.TryGetValue(p, out r)) continue; sb.Append(first ? "" : ",").Append(Q(p)).Append(':').Append(Q(r)); first = false; }
                    sb.Append('}');
                }
                if (_notes.Count > 0)
                {
                    sb.Append(",\"notes\":[");
                    for (int i = 0; i < _notes.Count; i++) sb.Append(i > 0 ? "," : "").Append(Q(_notes[i]));
                    sb.Append(']');
                }
                sb.Append('}');
                Directory.CreateDirectory(Path.GetDirectoryName(_file));
                string tmp = _file + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(_file)) File.Delete(_file); // Mono 2.0 has no File.Replace on every volume; delete + move
                File.Move(tmp, _file);
            }
            catch { }
        }

        private static long Now() { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; }

        private static string Q(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in s ?? "")
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }
    }
}
