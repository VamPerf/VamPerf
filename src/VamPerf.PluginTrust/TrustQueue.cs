using System;
using System.Collections.Generic;
using System.Globalization;

namespace VamPerf.PluginTrust
{
    /// <summary>What to do with one of VaM's plugin requests. Once / Always = VaM's own "This Time" / "Always" buttons
    /// (Always = VaM's per-package pluginsAlwaysEnabled / pluginsAlwaysDisabled preference). ToVaM = VaM's own panel for it.</summary>
    public enum TrustAction { Ask, AllowOnce, AllowAlways, DenyOnce, DenyAlways, ToVaM }

    /// <summary>
    /// One decision for the plugin requests of a scene load (one permission list per load instead of one
    /// prompt per package). Requests wait until the user decides. A decision covers exactly the packages of the list the
    /// user saw (Publish's token); later in the SAME load a package that was shown gets the same answer, a package
    /// that was not shown is asked again (after a Deny it is denied this time only, after Choose Each VaM asks), and nothing
    /// carries past the end of the load or outside a load. AutoAcceptAll (off by default) allows once, never
    /// "always". Unity-free (unit tests: tests\VamPerf.PluginTrust.Tests); T = the request's callbacks.
    /// </summary>
    public sealed class TrustQueue<T>
    {
        // VaM 1.22's prompt (MVRPlugin.GetPrompt): "Allow load of plugins from addon <uid>? (you should only allow ...)"
        private const string PromptStart = "Allow load of plugins from addon ";
        public const int MaxShown = 10; // packages named in one list; the rest follows in the next one
        public int Fits = MaxShown;     // how many of them fit on the panel (PluginTrustPlugin measures it)

        public bool AutoAcceptAll;
        public readonly List<KeyValuePair<string, T>> Pending = new List<KeyValuePair<string, T>>();
        private readonly Dictionary<int, string[]> _lists = new Dictionary<int, string[]>();
        private readonly Dictionary<string, TrustAction> _answered = new Dictionary<string, TrustAction>();
        private TrustAction _unseen = TrustAction.Ask;
        private bool _inLoad;
        private int _token;

        public static string UidFromPrompt(string prompt)
        {
            if (prompt == null || !prompt.StartsWith(PromptStart, StringComparison.Ordinal)) return null;
            int q = prompt.IndexOf('?', PromptStart.Length);
            if (q <= PromptStart.Length) return null;
            return prompt.Substring(PromptStart.Length, q - PromptStart.Length);
        }

        /// <summary>The packages waiting, each once, in the order they asked.</summary>
        public List<string> PendingPackages
        {
            get
            {
                var l = new List<string>();
                foreach (var p in Pending) if (!l.Contains(p.Key)) l.Add(p.Key);
                return l;
            }
        }

        /// <summary>The list to show now (at most Fits packages) and its token; the token changes whenever the list does.
        /// A decision needs the token of the list it answers.</summary>
        public int Publish(out string[] shown)
        {
            var pk = PendingPackages;
            shown = (pk.Count > Fits ? pk.GetRange(0, Fits) : pk).ToArray();
            string[] cur;
            if (!_lists.TryGetValue(_token, out cur) || string.Join("\n", cur) != string.Join("\n", shown))
            {
                _token++;
                _lists[_token] = shown;
                _lists.Remove(_token - 8); // an answer to a list 8 versions old is dropped
            }
            return _token;
        }

        /// <summary>A load whose end is never seen (VaM's load coroutine died: isLoading stays true) stops carrying after this.</summary>
        public double MaxLoadSeconds = 300;
        private double _loadStart;

        /// <summary>A new request: the action to take now, or Ask (it waits in Pending). now = seconds (same clock as NewLoad).</summary>
        public TrustAction OnRequest(string uid, T request, double now = 0)
        {
            if (AutoAcceptAll) return TrustAction.AllowOnce;
            if (_inLoad && now - _loadStart > MaxLoadSeconds) LoadEnded();
            if (_inLoad)
            {
                TrustAction a;
                if (_answered.TryGetValue(uid, out a)) return a;
                if (_unseen != TrustAction.Ask) return _unseen;
            }
            Pending.Add(new KeyValuePair<string, T>(uid, request));
            return TrustAction.Ask;
        }

        /// <summary>The user's decision for the list with this token: its packages' waiting requests (others keep waiting).</summary>
        public List<KeyValuePair<T, TrustAction>> Decide(TrustAction action, int token)
        {
            if (action == TrustAction.Ask) throw new ArgumentException("Ask is not a decision");
            var done = new List<KeyValuePair<T, TrustAction>>();
            string[] list;
            if (!_lists.TryGetValue(token, out list)) return done;
            _lists.Remove(token); // used up: a second answer to it never reaches a request that came later
            var shown = new List<string>(list);
            for (int i = 0; i < Pending.Count; i++)
            {
                if (!shown.Contains(Pending[i].Key)) continue;
                done.Add(new KeyValuePair<T, TrustAction>(Pending[i].Value, action));
                if (_inLoad) _answered[Pending[i].Key] = action;
                Pending.RemoveAt(i--);
            }
            if (_inLoad && done.Count > 0)
                _unseen = action == TrustAction.ToVaM ? TrustAction.ToVaM : action == TrustAction.DenyOnce || action == TrustAction.DenyAlways ? TrustAction.DenyOnce : TrustAction.Ask;
            return done;
        }

        /// <summary>Every waiting request to VaM's own panel (switch-off, failure): never silently dropped.</summary>
        public List<KeyValuePair<T, TrustAction>> HandAllToVaM()
        {
            var done = new List<KeyValuePair<T, TrustAction>>();
            foreach (var p in Pending) done.Add(new KeyValuePair<T, TrustAction>(p.Value, TrustAction.ToVaM));
            Pending.Clear();
            return done;
        }

        /// <summary>Takes a request back out of the list (it goes to VaM's own prompt instead).</summary>
        public bool Withdraw(T request)
        {
            for (int i = 0; i < Pending.Count; i++)
                if (EqualityComparer<T>.Default.Equals(Pending[i].Value, request)) { Pending.RemoveAt(i); return true; }
            return false;
        }

        /// <summary>A scene load starts: decisions of this load carry to its later requests (see the class).</summary>
        public void NewLoad(double now = 0) { _inLoad = true; _loadStart = now; _answered.Clear(); _unseen = TrustAction.Ask; }

        /// <summary>Whether a decision is being carried right now (for the log).</summary>
        public bool Carrying { get { return _inLoad && (_answered.Count > 0 || _unseen != TrustAction.Ask); } }

        /// <summary>The scene load ended: nothing carries any more (a plugin added by hand later is asked again).</summary>
        public void LoadEnded() { _inLoad = false; _answered.Clear(); _unseen = TrustAction.Ask; }

        /// <summary>"AllowAlways@3" = action @ list token (the loading screen's answer). Names only (no numbers), never Ask.</summary>
        public static bool TryParseAnswer(string s, out TrustAction action, out int token)
        {
            action = TrustAction.Ask; token = 0;
            if (s == null) return false;
            int at = s.IndexOf('@');
            if (at <= 0 || !int.TryParse(s.Substring(at + 1), NumberStyles.None, CultureInfo.InvariantCulture, out token)) return false;
            string name = s.Substring(0, at);
            foreach (TrustAction a in Enum.GetValues(typeof(TrustAction)))
                if (a != TrustAction.Ask && a.ToString() == name) { action = a; return true; }
            return false;
        }

        public static string FormatAnswer(TrustAction action, int token) { return action + "@" + token.ToString(CultureInfo.InvariantCulture); }

        /// <summary>Test hooks (automatic answers) may never set VaM's remembered "always" preference.</summary>
        public static bool AllowedForTestHook(TrustAction a) { return a == TrustAction.AllowOnce || a == TrustAction.DenyOnce || a == TrustAction.ToVaM; }
    }
}

namespace VamPerf.PluginTrust
{
    /// <summary>
    /// Which list a click answers: the list on the panel changes the moment a request arrives, also inside a
    /// frozen frame, while the user still sees (and clicks) the old one. A click answers the current list only once it has
    /// been on screen for 2 rendered frames and 0.5 s; before that, the last list that was (-1 = none: the click is
    /// ignored). Show is called every frame while the panel is up. Unity-free.
    /// </summary>
    public sealed class ShownList
    {
        private int _current = -1, _previous = -1, _frame;
        private double _time;

        public void Show(int token, int frame, double time)
        {
            if (token != _current) { _previous = ForClick(frame, time); _current = token; _frame = frame; _time = double.PositiveInfinity; }
            else if (frame > _frame && double.IsPositiveInfinity(_time)) _time = time; // drawn now: a freeze before that does not count
        }

        /// <summary>The panel closed: no list is on screen.</summary>
        public void Clear() { _current = _previous = -1; }

        /// <summary>That list is answered: no later click is for it (shown again, it needs its time on screen again).</summary>
        public void Answered(int token) { if (token == _current) _current = -1; if (token == _previous) _previous = -1; }

        public int ForClick(int frame, double time) { return frame - _frame >= 2 && time - _time >= 0.5 ? _current : _previous; }
    }

    /// <summary>The record of "Trust all": one line per package it changed; "=uid" = was trusted before it, never undone. Unity-free.</summary>
    public static class TrustRecord
    {
        /// <summary>Whether Undo sets this trusted package back: a recorded one, or a newer version of one (VaM hands "always"
        /// on to a newer version it downloads).</summary>
        public static bool Undoes(ICollection<string> record, string uid)
        {
            if (record.Contains(uid)) return true;
            string group, g; int version, v;
            if (record.Contains("=" + uid) || !Split(uid, out group, out version)) return false;
            foreach (var line in record) if (Split(line, out g, out v) && g == group && v < version) return true;
            return false;
        }

        private static bool Split(string uid, out string group, out int version)
        {
            int dot = uid.LastIndexOf('.'); group = dot > 0 ? uid.Substring(0, dot) : ""; version = 0;
            return dot > 0 && int.TryParse(uid.Substring(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out version);
        }
    }
}
