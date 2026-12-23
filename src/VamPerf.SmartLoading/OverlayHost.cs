using System;
using System.Diagnostics;
using System.IO;
using BepInEx.Logging;

namespace VamPerf.SmartLoading
{
    /// <summary>
    /// Starts and feeds the desktop loading screen, VamPerf.LoadingOverlay.exe (next to this DLL): its own process, so it
    /// keeps animating while VaM is frozen. Started once (hidden) and kept; it exits by itself when VaM exits. State goes
    /// out as a file (OverlayState), PluginTrust answers come back as a file with the load's nonce. If the exe is missing
    /// or keeps dying (3 starts), Failed = true and SmartLoading falls back to its panel inside VaM.
    /// </summary>
    internal sealed class OverlayHost : IDisposable
    {
        private readonly ManualLogSource _log;
        private readonly string _exe, _dir, _stateFile, _answerFile, _escapeFile, _dumpDir, _dumpAt, _answerAt;
        private Process _proc;
        private int _seq, _starts;
        public bool Failed { get; private set; }
        public string Dir { get { return _dir; } }

        public OverlayHost(ManualLogSource log, string pluginDir, string dataDir, string dumpDir, string dumpAt, string answerAt)
        {
            _log = log; _dir = dataDir; _dumpDir = dumpDir; _dumpAt = dumpAt; _answerAt = answerAt;
            _exe = Path.Combine(pluginDir, "VamPerf.LoadingOverlay.exe");
            _stateFile = Path.Combine(dataDir, "state.txt"); _answerFile = Path.Combine(dataDir, "answer.txt"); _escapeFile = Path.Combine(dataDir, "escape.txt");
            Directory.CreateDirectory(dataDir);
            if (!File.Exists(_exe)) { Failed = true; _log.LogWarning("SmartLoading: " + _exe + " missing: loading screen inside VaM instead"); }
        }

        public bool Running { get { try { return _proc != null && !_proc.HasExited; } catch (Exception) { return false; } } }

        public bool EnsureRunning()
        {
            if (Failed) return false;
            if (Running) return true;
            if (_starts >= 3) { Failed = true; _log.LogWarning("SmartLoading: the overlay process stopped 3 times: loading screen inside VaM instead"); return false; }
            try
            {
                Write(new OverlayState { Mode = "hidden" });
                string args = "--dir \"" + _dir + "\" --pid " + Process.GetCurrentProcess().Id + (string.IsNullOrEmpty(_dumpDir) ? "" : " --dump \"" + _dumpDir + "\" --dumpAt \"" + _dumpAt + "\"") + (string.IsNullOrEmpty(_answerAt) ? "" : " --answerAt \"" + _answerAt + "\"");
                var psi = new ProcessStartInfo(_exe, args) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(_exe) };
                _proc = Process.Start(psi);
                _starts++;
                _log.LogInfo("SmartLoading: overlay process started (pid " + (_proc != null ? _proc.Id.ToString() : "?") + ")");
                return _proc != null;
            }
            catch (Exception e) { _starts++; _log.LogWarning("SmartLoading: overlay process did not start: " + e.Message); return false; }
        }

        private OverlayState _unsent; // a write the file was busy for: written again by Flush (never lose "fadeout" / "hidden")

        public void Write(OverlayState s)
        {
            s.Seq = ++_seq;
            try { _unsent = s.TrySave(_stateFile) ? null : s; }
            catch (Exception e) { _unsent = s; _log.LogWarning("SmartLoading: overlay state not written: " + e.Message); }
        }

        /// <summary>Every frame: a write the overlay's read blocked goes out now (the newest state only).</summary>
        public void Flush()
        {
            if (_unsent == null) return;
            var s = _unsent;
            try { if (s.TrySave(_stateFile)) _unsent = null; } catch (Exception) { }
        }

        /// <summary>The overlay's answer for this load: "Action@listToken", or null.</summary>
        public string TakeAnswer(string nonce) { return AnswerFile.Take(_answerFile, nonce); }

        /// <summary>Esc was pressed on the overlay during this load (its own file).</summary>
        public bool TakeEscape(string nonce) { return AnswerFile.Take(_escapeFile, nonce) == AnswerFile.Escape; }

        public void Dispose()
        {
            try { Write(new OverlayState { Mode = "hidden" }); } catch (Exception) { }
            try { if (Running) _proc.Kill(); } catch (Exception) { }
            _proc = null;
        }
    }
}
