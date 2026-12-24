using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Effects;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;
using System.Windows.Threading;
using VamPerf.PluginTrust;
using VamPerf.SmartLoading;

namespace VamPerf.LoadingOverlay
{
    /// <summary>
    /// The loading screen (cinematic, AAA-game feel, our own style): full-window artwork (scene shots from
    /// the last time it was played, else the thumbnail upscaled + blurred) with a slow Ken Burns zoom/pan, crossfades
    /// between shots, colour grading, vignette and grain; big condensed title bottom-left + creator; a thin progress line
    /// along the bottom; spinner + time left in the corner; one small warning icon when packages are missing; details on I
    /// or a click on the icon; PluginTrust's list as a card when it waits. Fades in, and to black when the scene is ready.
    /// </summary>
    internal sealed class OverlayWindow : Window
    {
        private const double ShotSeconds = 9, Crossfade = 1.6;
        private readonly string _stateFile, _answerFile, _escapeFile, _fontDir;
        private readonly Grid _root = new Grid { ClipToBounds = true, Background = Brushes.Black };
        private readonly Image[] _art = { new Image { Stretch = Stretch.UniformToFill }, new Image { Stretch = Stretch.UniformToFill } };
        private readonly ScaleTransform[] _zoom = { new ScaleTransform(), new ScaleTransform() };
        private readonly TranslateTransform[] _pan = { new TranslateTransform(), new TranslateTransform() };
        private readonly Rectangle _grain = new Rectangle { IsHitTestVisible = false, Opacity = 0.055 };
        private readonly TranslateTransform _grainShift = new TranslateTransform();
        private readonly TextBlock _title = new TextBlock(), _creator = new TextBlock(), _time = new TextBlock(), _details = new TextBlock();
        private readonly Rectangle _bar = new Rectangle(), _track = new Rectangle(), _black = new Rectangle { Fill = Brushes.Black, IsHitTestVisible = false };
        private readonly Path _spinner = new Path();
        private readonly RotateTransform _spin = new RotateTransform();
        private readonly Border _warn = new Border(), _detailsBox = new Border(), _trustBox = new Border();
        private readonly TextBlock _trustText = new TextBlock();
        private readonly List<Button> _trustButtons = new List<Button>();
        private DateTime _trustShownAt = DateTime.MinValue;
        private readonly ProgressEase _ease = new ProgressEase();
        private readonly Random _rnd = new Random();
        private readonly List<BitmapSource> _shots = new List<BitmapSource>();
        private OverlayState _st;
        private IntPtr _hwnd, _vam;
        private DateTime _shownAt, _fadeAt, _lastFrame;
        private bool _shown, _fading, _detailsOn, _keyWasDown, _escWasDown, _music, _rendering, _ghost;
        private int _lastSeq = -1, _dumpNext, _frames;
        private readonly ShownList _card = new ShownList(); // which plugin list a click answers
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private string _artKey = "", _nonce = "", _escapedNonce;
        private double[] _dumpAt = new double[0];
        private bool _dumpEnd;

        public OverlayWindow()
        {
            _stateFile = System.IO.Path.Combine(Program.Dir, "state.txt");
            _answerFile = System.IO.Path.Combine(Program.Dir, "answer.txt"); _escapeFile = System.IO.Path.Combine(Program.Dir, "escape.txt");
            _fontDir = AppDomain.CurrentDomain.BaseDirectory; // BebasNeue-Regular.ttf (SIL OFL, BebasNeue-OFL.txt) next to the exe
            WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false; ShowActivated = false; Topmost = false;
            Background = Brushes.Black; Title = "VamPerf loading";
            var ds = new List<double>();
            foreach (var p in Program.DumpAt.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (p.Trim() == "end") { _dumpEnd = true; continue; }
                double d; if (double.TryParse(p.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) ds.Add(d);
            }
            _dumpAt = ds.ToArray();
            BuildUi();
            Content = _root;
            // the window handle now (not at the first Show): it is placed over VaM BEFORE it is ever shown
            _hwnd = new WindowInteropHelper(this).EnsureHandle();
            int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
            SetWindowLong(_hwnd, GWL_EXSTYLE, ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW); // no focus, no taskbar / Alt+Tab entry
            var poll = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
            poll.Tick += (s, e) => Poll();
            poll.Start();
            _lastFrame = DateTime.UtcNow;
        }

        // ---- layout ----
        private void BuildUi()
        {
            for (int i = 0; i < 2; i++)
            {
                var g = new TransformGroup(); g.Children.Add(_zoom[i]); g.Children.Add(_pan[i]);
                _art[i].RenderTransform = g; _art[i].RenderTransformOrigin = new Point(0.5, 0.5); _art[i].Opacity = 0;
                _root.Children.Add(_art[i]);
            }
            // vignette + a darker bottom for the title, then grain
            var vig = new RadialGradientBrush { RadiusX = 0.75, RadiusY = 0.75 };
            vig.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.45)); vig.GradientStops.Add(new GradientStop(Color.FromArgb(200, 0, 0, 0), 1.0));
            _root.Children.Add(new Rectangle { Fill = vig, IsHitTestVisible = false });
            var bottom = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            bottom.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.55)); bottom.GradientStops.Add(new GradientStop(Color.FromArgb(185, 0, 0, 0), 1.0));
            _root.Children.Add(new Rectangle { Fill = bottom, IsHitTestVisible = false });
            _grain.Fill = new ImageBrush(Noise(256)) { TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 256, 256), Transform = _grainShift };
            _root.Children.Add(_grain);

            var title = new FontFamily(new Uri(_fontDir.TrimEnd('\\') + "\\"), "./#Bebas Neue");
            _title.FontFamily = title; _title.Foreground = Brushes.White; _title.HorizontalAlignment = HorizontalAlignment.Left; _title.VerticalAlignment = VerticalAlignment.Bottom;
            _title.Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 0, Opacity = 0.65 };
            _creator.FontFamily = new FontFamily("Segoe UI Light"); _creator.Foreground = new SolidColorBrush(Color.FromArgb(220, 235, 235, 240));
            _creator.HorizontalAlignment = HorizontalAlignment.Left; _creator.VerticalAlignment = VerticalAlignment.Bottom;
            _root.Children.Add(_title); _root.Children.Add(_creator);

            _track.Fill = new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)); _track.VerticalAlignment = VerticalAlignment.Bottom;
            _bar.Fill = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)); _bar.VerticalAlignment = VerticalAlignment.Bottom; _bar.HorizontalAlignment = HorizontalAlignment.Left;
            _bar.Effect = new DropShadowEffect { BlurRadius = 8, ShadowDepth = 0, Color = Colors.White, Opacity = 0.6 };
            _root.Children.Add(_track); _root.Children.Add(_bar);

            // spinner: a quarter arc, turning
            _spinner.Stroke = new SolidColorBrush(Color.FromArgb(230, 255, 255, 255)); _spinner.StrokeThickness = 2.2;
            _spinner.Data = Geometry.Parse("M 0,0 M 20,20 M 10,1 A 9,9 0 1 1 1,10"); _spinner.Stretch = Stretch.Uniform; _spinner.Width = 20; _spinner.Height = 20; // a 3/4 ring; the moves give it a full-circle box
            _spinner.RenderTransform = _spin; _spinner.RenderTransformOrigin = new Point(0.5, 0.5);
            _spinner.HorizontalAlignment = HorizontalAlignment.Right; _spinner.VerticalAlignment = VerticalAlignment.Bottom;
            _time.FontFamily = new FontFamily("Segoe UI"); _time.Foreground = new SolidColorBrush(Color.FromArgb(225, 255, 255, 255));
            _time.HorizontalAlignment = HorizontalAlignment.Right; _time.VerticalAlignment = VerticalAlignment.Bottom;
            _time.MouseLeftButtonUp += (s, e) => { if (_ghost && !_fading) Escape("click"); };
            _root.Children.Add(_spinner); _root.Children.Add(_time);

            // one small warning icon (missing packages): click or key I = details
            _warn.Background = new SolidColorBrush(Color.FromArgb(230, 245, 165, 60)); _warn.CornerRadius = new CornerRadius(20);
            _warn.HorizontalAlignment = HorizontalAlignment.Right; _warn.VerticalAlignment = VerticalAlignment.Bottom; _warn.Visibility = Visibility.Collapsed; _warn.Cursor = Cursors.Hand;
            _warn.Child = new TextBlock { Text = "!", FontWeight = FontWeights.Bold, Foreground = Brushes.Black, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            _warn.MouseLeftButtonUp += (s, e) => { _detailsOn = !_detailsOn; UpdateDetails(); };
            _root.Children.Add(_warn);

            _detailsBox.Background = new SolidColorBrush(Color.FromArgb(205, 10, 12, 18)); _detailsBox.CornerRadius = new CornerRadius(6); _detailsBox.Padding = new Thickness(18, 14, 18, 14);
            _detailsBox.HorizontalAlignment = HorizontalAlignment.Right; _detailsBox.VerticalAlignment = VerticalAlignment.Bottom; _detailsBox.Visibility = Visibility.Collapsed;
            _details.Foreground = Brushes.White; _details.FontFamily = new FontFamily("Segoe UI"); _details.TextWrapping = TextWrapping.Wrap;
            _detailsBox.Child = _details;
            _root.Children.Add(_detailsBox);

            BuildTrustCard();
            _root.Children.Add(_black);
            SizeChanged += (s, e) => Relayout();
        }

        private void BuildTrustCard()
        {
            _trustBox.Background = new SolidColorBrush(Color.FromArgb(230, 14, 16, 24)); _trustBox.CornerRadius = new CornerRadius(8); _trustBox.Padding = new Thickness(26, 22, 26, 20);
            _trustBox.HorizontalAlignment = HorizontalAlignment.Center; _trustBox.VerticalAlignment = VerticalAlignment.Center; _trustBox.Visibility = Visibility.Collapsed;
            _trustBox.BorderBrush = new SolidColorBrush(Color.FromArgb(120, 245, 165, 60)); _trustBox.BorderThickness = new Thickness(1);
            var sp = new StackPanel();
            _trustText.Foreground = Brushes.White; _trustText.FontFamily = new FontFamily("Segoe UI"); _trustText.TextWrapping = TextWrapping.Wrap; _trustText.Margin = new Thickness(0, 0, 0, 16);
            sp.Children.Add(_trustText);
            var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
            foreach (var b in new[] { new[] { "Allow all this time", "AllowOnce" }, new[] { "Always allow these", "AllowAlways" }, new[] { "Deny all", "DenyOnce" }, new[] { "Choose each", "ToVaM" } })
            {
                string action = b[1];
                var btn = new Button { Content = b[0], Margin = new Thickness(6), Padding = new Thickness(16, 8, 16, 8), Background = new SolidColorBrush(Color.FromArgb(255, 40, 44, 58)), Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)) };
                btn.Click += (s, e) => Answer(action);
                row.Children.Add(btn); _trustButtons.Add(btn);
            }
            sp.Children.Add(row);
            _trustBox.Child = sp;
            _root.Children.Add(_trustBox);
        }

        private void Relayout()
        {
            double h = ActualHeight, w = ActualWidth;
            if (h < 10) return;
            double m = h * 0.055;
            _title.FontSize = Math.Max(28, h * 0.1); _title.Margin = new Thickness(m, 0, w * 0.3, m + h * 0.045);
            _creator.FontSize = Math.Max(13, h * 0.026); _creator.Margin = new Thickness(m + h * 0.004, 0, 0, m);
            double line = Math.Max(2, Math.Round(h * 0.0035));
            _track.Height = line; _bar.Height = line;
            _spinner.Width = _spinner.Height = Math.Max(16, h * 0.022); _spinner.Margin = new Thickness(0, 0, m, m * 0.9);
            _time.FontSize = Math.Max(13, h * 0.022); _time.Margin = new Thickness(0, 0, m + _spinner.Width + h * 0.012, m * 0.9 - h * 0.004);
            _warn.Width = _warn.Height = Math.Max(18, h * 0.026); _warn.Margin = new Thickness(0, 0, m, m * 0.9 + _spinner.Height + h * 0.018);
            ((TextBlock)_warn.Child).FontSize = _warn.Height * 0.7;
            _details.FontSize = Math.Max(12, h * 0.018); _detailsBox.Margin = new Thickness(0, 0, m, m * 2.4 + _spinner.Height); _detailsBox.MaxWidth = w * 0.42;
            _trustText.FontSize = Math.Max(13, h * 0.021); _trustBox.MaxWidth = Math.Min(w * 0.6, 900);
            foreach (var b in _trustButtons) { b.FontSize = Math.Max(12, h * 0.016); b.Padding = new Thickness(h * 0.014, h * 0.007, h * 0.014, h * 0.007); }
        }

        // ---- state from SmartLoading ----
        private void Poll()
        {
            if (_vam == IntPtr.Zero || !IsWindow(_vam)) _vam = FindVamWindow(Program.VamPid);
            bool exited = true;
            try { exited = Program.Vam == null || Program.Vam.HasExited; } catch (Exception) { }
            if (exited) { Program.Log("VaM exited"); StopMusic(); Application.Current.Shutdown(); return; }
            var s = OverlayState.Load(_stateFile);
            if (s != null && s.Seq != _lastSeq)
            {
                _lastSeq = s.Seq;
                bool newLoad = _st == null || s.Nonce != _nonce;
                _st = s;
                if (newLoad) { _nonce = s.Nonce; _ease.Reset(); _detailsOn = false; _card.Clear(); }
                Apply(newLoad);
            }
            if (_shown) { Track(); PollKey(); }
            if (_shown && !_fading && Elapsed() > _st.MaxSeconds) TakeDown("time limit"); // SmartLoading's own runs inside VaM: a dead VaM never reaches it
        }

        private void Apply(bool newLoad)
        {
            bool escaped = _escapedNonce != null && _escapedNonce == _st.Nonce; // the user took this load's screen down with Esc
            if (_st.Mode == "show" && !_shown && !escaped) Show2();
            else if (_st.Mode == "show" && _shown && _fading && !escaped) { _fading = false; _shownAt = DateTime.UtcNow; Program.Log("fade out cancelled: shown again"); }
            else if (_st.Mode == "fadeout" && _shown && !_fading) { _fading = true; _fadeAt = DateTime.UtcNow; Program.Log("fade out"); if (_dumpEnd) DumpLater(0.05, "end"); }
            else if (_st.Mode == "hidden" && _shown) Hide2();
            _title.Text = (_st.Title ?? "").ToUpperInvariant();
            _creator.Text = string.IsNullOrEmpty(_st.Creator) ? "" : "by " + _st.Creator;
            _warn.Visibility = _st.Missing.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            string key = string.Join("|", _st.Shots) + "#" + _st.Thumb;
            if (key != _artKey) { _artKey = key; LoadArt(); }
            if (_st.Trust.Length > 0 && _st.TrustToken > 0)
            {
                // the buttons answer exactly this list: its token goes back with the answer
                _card.Show(_st.TrustToken, _frames, _clock.Elapsed.TotalSeconds);
                _trustText.Text = "This scene wants to run plugins from " + _st.Trust.Length + (_st.Trust.Length == 1 ? " package:" : " packages:") + "\n  " +
                    string.Join("\n  ", _st.Trust) + (_st.TrustMore > 0 ? "\n  (" + _st.TrustMore + " more package(s) asked next)" : "") +
                    "\n\nOnly allow plugins from sources you trust. 'Always' is remembered per package (VaM's own setting).";
                if (_trustBox.Visibility != Visibility.Visible) _trustShownAt = DateTime.UtcNow;
                _trustBox.Visibility = Visibility.Visible;
            }
            else { _trustBox.Visibility = Visibility.Collapsed; _card.Clear(); }
            UpdateDetails();
            if (newLoad && _shown) StartMusic();
        }

        private void Show2()
        {
            _shown = true; _fading = false; _shownAt = DateTime.UtcNow; _dumpNext = 0;
            GetAsyncKeyState(0x1B); // clears the "pressed since the last call" bit: an old Esc does not count
            _black.Opacity = 1;
            Track(); // placed over VaM, then shown
            if (!_rendering) { CompositionTarget.Rendering += OnFrame; _rendering = true; _lastFrame = DateTime.UtcNow; }
            Program.Log("shown over VaM window 0x" + _vam.ToInt64().ToString("X"));
            StartMusic();
        }

        private void Hide2()
        {
            _shown = false; _fading = false;
            Hide();
            if (_rendering) { CompositionTarget.Rendering -= OnFrame; _rendering = false; } // no per-frame work while hidden
            StopMusic();
            Program.Log("hidden");
        }

        // cover VaM's client area exactly (physical pixels), directly above VaM's window and below whatever lies over VaM.
        // Never owned by VaM's window: Windows then joins both input queues (a click here waits until a frozen VaM reads its
        // own keys) and showing the overlay raises VaM above the program in use
        private void Track()
        {
            if (_hwnd == IntPtr.Zero || _vam == IntPtr.Zero) return;
            var vam = VamOnScreen();
            RECT r; POINT o = new POINT();
            if (!GetClientRect(vam, out r) || !ClientToScreen(vam, ref o)) return;
            int cloaked; // VaM is on another virtual desktop (a window like ours, without an owner or a taskbar entry, is on all of them)
            if (IsIconic(vam) || DwmGetWindowAttribute(vam, DWMWA_CLOAKED, out cloaked, 4) == 0 && cloaked != 0) { if (IsVisible) Hide(); return; }
            Place(vam, o, r);
            if (!IsVisible && _shown) { Show(); Place(vam, o, r); }
        }

        private void Place(IntPtr vam, POINT o, RECT r)
        {
            var above = GetWindow(vam, 3 /* GW_HWNDPREV; none = the top */);
            SetWindowPos(_hwnd, above, o.X, o.Y, r.Right - r.Left, r.Bottom - r.Top, SWP_NOACTIVATE | SWP_NOOWNERZORDER | (above == _hwnd ? SWP_NOZORDER : 0));
        }

        // VaM's window, or the "Not Responding" window Windows shows in its place (undocumented user32 call: without it VaM's own)
        private IntPtr VamOnScreen()
        {
            var g = IntPtr.Zero;
            try { g = GhostWindowFromHungWindow(_vam); } catch (EntryPointNotFoundException) { }
            _ghost = g != IntPtr.Zero;
            return _ghost ? g : _vam;
        }

        private void PollKey()
        {
            var fg = GetForegroundWindow();
            bool ours = fg == _vam || fg == _hwnd; // the "Not Responding" window is a system process's: Windows gives us no key state while it is in front (OnFrame offers a click instead)
            bool down = ours && (GetAsyncKeyState(0x49) & 0x8000) != 0; // I
            if (down && !_keyWasDown) { _detailsOn = !_detailsOn; UpdateDetails(); }
            _keyWasDown = down;
            // Esc: the way out that always works, also while VaM is frozen: tell SmartLoading, fade away now
            // a plain Esc only (Ctrl+Esc, Ctrl+Shift+Esc, Alt+Esc, Win are Windows' own keys); the low bit catches a
            // short tap between two 50 ms polls (cleared when the screen is shown, so an old press does not count)
            short es = GetAsyncKeyState(0x1B);
            bool mods = (GetAsyncKeyState(0x11) & 0x8000) != 0 || (GetAsyncKeyState(0x12) & 0x8000) != 0 || (GetAsyncKeyState(0x5B) & 0x8000) != 0 || (GetAsyncKeyState(0x5C) & 0x8000) != 0;
            bool esc = ours && !mods && ((es & 0x8000) != 0 || (es & 1) != 0);
            if (esc && !_escWasDown && !_fading) Escape("Esc");
            _escWasDown = esc;
        }

        private void Escape(string why)
        {
            // its own file: never overwrites a card answer that SmartLoading has not read yet
            try { AnswerFile.Write(_escapeFile, _nonce, AnswerFile.Escape, 0); } catch (Exception e) { Program.Log("escape not sent: " + e.Message); }
            TakeDown(why);
        }

        private void TakeDown(string why)
        {
            _trustBox.Visibility = Visibility.Collapsed; // no card click can follow
            _escapedNonce = _nonce; _fading = true; _fadeAt = DateTime.UtcNow;
            Program.Log(why + ": taken down");
        }

        // seconds since the load started
        private double Elapsed() { return _st.LoadStartMs > 0 ? (DateTime.UtcNow - Epoch).TotalSeconds - _st.LoadStartMs / 1000.0 : (DateTime.UtcNow - _shownAt).TotalSeconds; }

        private void UpdateDetails()
        {
            if (_st == null) return;
            _detailsBox.Visibility = _detailsOn ? Visibility.Visible : Visibility.Collapsed;
            if (!_detailsOn) return;
            var names = new[] { "Packages", "Scene", "People", "Textures", "Physics" };
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(_st.Step)) sb.Append(_st.Step).Append("\n\n");
            for (int i = 0; i < 5; i++) sb.Append(_st.Phases[i] >= 0.999f ? "✓  " : _st.Phases[i] > 0f ? "▸  " : "·  ").Append(names[i]).Append(_st.Phases[i] > 0f && _st.Phases[i] < 0.999f ? "  " + Math.Round(_st.Phases[i] * 100) + " %" : "").Append('\n');
            if (_st.Missing.Length > 0) { sb.Append("\nMissing packages (").Append(_st.Missing.Length).Append("):\n"); foreach (var m in _st.Missing) sb.Append("  ").Append(m).Append('\n'); }
            sb.Append("\nEsc: hide the loading screen");
            _details.Text = sb.ToString().TrimEnd();
        }

        // ---- per frame: Ken Burns, crossfades, progress, spinner, grain, fades ----
        private void OnFrame(object sender, EventArgs e)
        {
            var now = DateTime.UtcNow;
            double dt = Math.Min(0.1, (now - _lastFrame).TotalSeconds); _lastFrame = now;
            if (!_shown || _st == null) return;
            double t = (now - _shownAt).TotalSeconds;
            _frames++;
            if (_trustBox.Visibility == Visibility.Visible) _card.Show(_st.TrustToken, _frames, _clock.Elapsed.TotalSeconds);
            // artwork: shot k for ShotSeconds each (crossfade); zoom 1.04 -> 1.14 and a slow pan per shot
            int n = Math.Max(1, _shots.Count);
            // one picture: one slow motion over the whole load, no restart; several: each its own motion + crossfade
            double span = _shots.Count > 1 ? ShotSeconds * 2 : 45;
            int k = _shots.Count > 1 ? (int)(t / ShotSeconds) : 0; double f = _shots.Count > 1 ? t - k * ShotSeconds : 0;
            for (int i = 0; i < 2; i++)
            {
                int shot = i == 0 ? k : k + 1; double u = _shots.Count > 1 ? (i == 0 ? f + ShotSeconds : f) : t; // seconds into that shot's own motion
                double a = Math.Min(1, u / span);
                double z = 1.04 + 0.10 * a; _zoom[i].ScaleX = _zoom[i].ScaleY = z;
                int dir = (shot % 4); double pan = (z - 1) * 0.5 * ActualWidth * 0.6;
                _pan[i].X = (dir == 0 || dir == 3 ? -1 : 1) * pan * a; _pan[i].Y = (dir < 2 ? -0.4 : 0.4) * pan * a;
                _art[i].Source = _shots.Count > 0 ? _shots[shot % n] : null;
            }
            double cross = _shots.Count > 1 && f > ShotSeconds - Crossfade ? (f - (ShotSeconds - Crossfade)) / Crossfade : 0;
            _art[0].Opacity = 1; _art[1].Opacity = Smooth(cross);
            if (_shots.Count > 1 && f > ShotSeconds - Crossfade && cross >= 0.999) { } // next frame k advances
            // progress: real steps + time-based creep (never stuck, never back)
            double elapsed = Elapsed();
            float p = _ease.Step((float)dt, _st.Progress, (float)elapsed, _st.LastSeconds, _st.Mode == "fadeout");
            _track.Width = ActualWidth; _bar.Width = ActualWidth * p;
            _spin.Angle = (_spin.Angle + dt * 280) % 360;
            _time.Cursor = _ghost ? Cursors.Hand : null;
            if (_ghost) _time.Text = "VaM does not respond right now. Click here to hide this screen.";
            else if (_st.LastSeconds > 0)
            {
                double left = _st.LastSeconds - elapsed;
                _time.Text = left > 1.5 ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", (int)(left / 60), (int)left % 60) : "almost there";
            }
            else _time.Text = "";
            _grainShift.X = _rnd.Next(0, 256); _grainShift.Y = _rnd.Next(0, 256);
            // fades: in from black over 0.35 s; on ready to black over 0.4 s, then hide (VaM fades in from its own black)
            if (_fading)
            {
                double ft = (now - _fadeAt).TotalSeconds;
                _black.Opacity = Smooth(Math.Min(1, ft / 0.4));
                SetMusicVolume(1 - Math.Min(1, ft / 0.4));
                if (ft > 0.45) Hide2();
            }
            else _black.Opacity = 1 - Smooth(Math.Min(1, t / 0.35));
            if (_trustBox.Visibility == Visibility.Visible && Program.AnswerAfter > 0 && (now - _trustShownAt).TotalSeconds >= Program.AnswerAfter) { Program.Log("test: answering the card with " + Program.AnswerWith); Answer(Program.AnswerWith); Program.AnswerAfter = 0; }
            while (_dumpNext < _dumpAt.Length && t >= _dumpAt[_dumpNext]) Dump((_dumpNext < _dumpAt.Length ? _dumpAt[_dumpNext++] : 0).ToString("0.#", CultureInfo.InvariantCulture) + "s");
        }

        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static double Smooth(double x) { x = Math.Max(0, Math.Min(1, x)); return x * x * (3 - 2 * x); }

        // ---- artwork: scene shots (graded), else the thumbnail upscaled + blurred; decoded off the UI thread ----
        private void LoadArt()
        {
            var shots = _st.Shots; var thumb = _st.Thumb; int w = Math.Max(640, (int)ActualWidth);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var list = new List<BitmapSource>();
                foreach (var f in shots) { var b = Decode(f, w, false); if (b != null) list.Add(b); }
                if (list.Count == 0 && !string.IsNullOrEmpty(thumb)) { var b = Decode(thumb, 0, true); if (b != null) list.Add(b); }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _shots.Clear(); _shots.AddRange(list);
                    foreach (var a in _art) a.Effect = list.Count > 0 && shots.Length == 0 ? new BlurEffect { Radius = Math.Max(12, ActualHeight * 0.018), KernelType = KernelType.Gaussian } : null;
                    _art[0].Opacity = list.Count > 0 ? 1 : 0;
                    Program.Log("artwork: " + list.Count + (shots.Length == 0 ? " (thumbnail, blurred)" : " shot(s)"));
                }));
            });
        }

        // decode + grade: gentle S-curve, slight warm highlights / cool shadows, a touch more saturation, a little darker
        private static BitmapSource Decode(string file, int width, bool thumb)
        {
            try
            {
                if (!File.Exists(file)) return null;
                var bi = new BitmapImage();
                // IgnoreImageCache: thumb_0/1.jpg are rewritten per load; WPF's cache would show the old picture
                bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.CreateOptions = BitmapCreateOptions.IgnoreImageCache; bi.UriSource = new Uri(file); if (width > 0) bi.DecodePixelWidth = width; bi.EndInit(); bi.Freeze();
                var src = new FormatConvertedBitmap(bi, PixelFormats.Bgra32, null, 0);
                int w = src.PixelWidth, h = src.PixelHeight, stride = w * 4;
                var px = new byte[stride * h]; src.CopyPixels(px, stride, 0);
                var lut = new byte[256];
                for (int i = 0; i < 256; i++) { double x = i / 255.0; double y = x + 0.18 * (x - 0.5) * (1 - Math.Abs(2 * x - 1)) * 2; lut[i] = (byte)Math.Max(0, Math.Min(255, y * 255 * 0.9)); }
                for (int i = 0; i < px.Length; i += 4)
                {
                    double b = lut[px[i]], g = lut[px[i + 1]], r = lut[px[i + 2]];
                    double l = 0.2126 * r + 0.7152 * g + 0.0722 * b, s = 1.12, warm = (l / 255.0 - 0.5) * 10;
                    r = l + (r - l) * s + warm; g = l + (g - l) * s; b = l + (b - l) * s - warm;
                    px[i] = (byte)Math.Max(0, Math.Min(255, b)); px[i + 1] = (byte)Math.Max(0, Math.Min(255, g)); px[i + 2] = (byte)Math.Max(0, Math.Min(255, r));
                }
                var wb = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride); wb.Freeze();
                return wb;
            }
            catch (Exception e) { Program.Log("art " + file + ": " + e.Message); return null; }
        }

        private static BitmapSource Noise(int n)
        {
            var px = new byte[n * n * 4]; var r = new Random(7);
            for (int i = 0; i < px.Length; i += 4) { byte v = (byte)r.Next(0, 256); px[i] = px[i + 1] = px[i + 2] = v; px[i + 3] = 255; }
            var b = BitmapSource.Create(n, n, 96, 96, PixelFormats.Bgra32, null, px, n * 4); b.Freeze();
            return b;
        }

        // ---- PluginTrust: the answer goes back to SmartLoading (with this load's nonce) ----
        private void Answer(string action)
        {
            // the list that has been on the card for 0.5 s; a card that changed under the pointer: the list before it
            int token = _card.ForClick(_frames, _clock.Elapsed.TotalSeconds);
            if (token <= 0) { Program.Log("plugin answer ignored: the card had just changed"); return; }
            try
            {
                AnswerFile.Write(_answerFile, _nonce, action, token); // bound to this load AND to the list on the card
                _card.Answered(token);
                if (token == _st.TrustToken) _trustBox.Visibility = Visibility.Collapsed; // else the list on the card still waits
                Program.Log("plugin answer: " + action + " for list " + token + (token != _st.TrustToken ? " (the card changed just before the click)" : ""));
            }
            catch (Exception e) { Program.Log("answer failed: " + e.Message); }
        }

        // ---- test: frames as PNG ----
        private void DumpLater(double s, string tag)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(s) };
            t.Tick += (o, e) => { t.Stop(); Dump(tag); };
            t.Start();
        }

        private void Dump(string tag)
        {
            if (string.IsNullOrEmpty(Program.DumpDir)) return;
            try
            {
                Directory.CreateDirectory(Program.DumpDir);
                int w = (int)ActualWidth, h = (int)ActualHeight;
                if (w < 2 || h < 2) return;
                var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(_root);
                var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb));
                string file = System.IO.Path.Combine(Program.DumpDir, "overlay_" + DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture) + "_" + tag + ".png");
                using (var fs = File.Create(file)) enc.Save(fs);
                Program.Log("dump " + file + " (" + w + "x" + h + ")");
            }
            catch (Exception e) { Program.Log("dump failed: " + e.Message); }
        }

        // ---- optional music: the user's own file, Windows MCI, faded ----
        private void StartMusic()
        {
            if (_music || _st == null || string.IsNullOrEmpty(_st.Music) || !File.Exists(_st.Music)) return;
            try
            {
                mciSendString("close vpmusic", null, 0, IntPtr.Zero);
                if (mciSendString("open \"" + _st.Music + "\" type mpegvideo alias vpmusic", null, 0, IntPtr.Zero) != 0) { Program.Log("music: cannot open " + _st.Music); return; }
                mciSendString("play vpmusic repeat", null, 0, IntPtr.Zero);
                _music = true; SetMusicVolume(1);
            }
            catch (Exception e) { Program.Log("music: " + e.Message); }
        }

        private void SetMusicVolume(double f)
        {
            if (!_music || _st == null) return;
            int v = (int)(Math.Max(0, Math.Min(1, f)) * Math.Max(0, Math.Min(1, _st.MusicVolume)) * 1000);
            mciSendString("setaudio vpmusic volume to " + v, null, 0, IntPtr.Zero);
        }

        private void StopMusic()
        {
            if (!_music) return;
            mciSendString("stop vpmusic", null, 0, IntPtr.Zero); mciSendString("close vpmusic", null, 0, IntPtr.Zero);
            _music = false;
        }

        // ---- Win32 ----
        private static IntPtr FindVamWindow(int pid)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, l) =>
            {
                uint p; GetWindowThreadProcessId(h, out p);
                if (p != pid || !IsWindowVisible(h) || GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero) return true;
                var cls = new StringBuilder(64); GetClassName(h, cls, 64);
                if (cls.ToString() == "UnityWndClass") { found = h; return false; }
                if (found == IntPtr.Zero) found = h;
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private delegate bool EnumProc(IntPtr h, IntPtr l);
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        private const int GWL_EXSTYLE = -20, DWMWA_CLOAKED = 14, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x00000080;
        private const uint SWP_NOACTIVATE = 0x0010, SWP_NOZORDER = 0x0004, SWP_NOOWNERZORDER = 0x0200;
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr h, ref POINT p);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint flags);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] private static extern IntPtr GhostWindowFromHungWindow(IntPtr h);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern int mciSendString(string cmd, StringBuilder ret, int n, IntPtr cb);
    }
}
