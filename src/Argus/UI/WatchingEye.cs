using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using WF = System.Windows.Forms;

namespace PresenceGuard
{
    /// <summary>
    /// The big watching eye: click-through topmost overlay(s) drawn with WPF vector shapes.
    /// Feed it with OnVisual(state, observation) from any thread. Renders ~30 fps only while visible.
    /// </summary>
    public sealed class WatchingEye : IDisposable
    {
        // ---------------------------------------------------------------- native (same recipe as SealOverlay)
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
        private const uint SWP_NOACTIVATE = 0x10;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr h);

        private readonly ISentryConfigStore _cfg;
        private readonly IActivityLog _log;

        // written from any thread, read on the UI thread
        private volatile SentryState _state = SentryState.Disarmed;
        private Observation? _obs;
        private long _obsStamp;

        // UI-thread only
        private readonly List<Scene> _scenes = new();
        private DispatcherTimer? _timer;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _last;
        private bool _disposed, _shown;
        private readonly Random _rng = new();

        // simulation state
        private double _t, _open = 0.5, _ix, _iy, _vix, _viy, _vopen, _pupil = 1, _vpupil, _inten = 0.6;
        private double _jx, _jy, _jtx, _jty, _vjx, _vjy, _nextSacc, _nextBlink = 3, _blinkT = -1;
        private double _aimX, _aimY, _lostFor = 99, _size;
        private double _cr = 0x22, _cg = 0xD3, _cb = 0xEE;
        private double _recPulse;

        // demo ("Test the eye")
        private bool _demo; private double _demoT;
        private Action? _demoDone;

        public WatchingEye(ISentryConfigStore cfg, IActivityLog log)
        {
            _cfg = cfg; _log = log;
            _cfg.Changed += OnCfg;
        }

        /// <summary>Hook for SentryBrain's onVisual. Any thread.</summary>
        public void OnVisual(SentryState state, Observation? obs)
        {
            try
            {
                var old = _state;
                _state = state;
                if (obs != null) { _obs = obs; _obsStamp = Stopwatch.GetTimestamp(); }
                if (state != old) Theme.UI(Sync);
            }
            catch { }
        }

        /// <summary>Armed -> Alert -> Recording with a fake subject sweeping left to right (8 s). Any thread.</summary>
        public void Demo(Action? done = null)
        {
            Theme.UI(() => { _demo = true; _demoT = 0; _demoDone = done; Sync(); });
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cfg.Changed -= OnCfg; } catch { }
            Theme.UI(Teardown);
        }

        // ---------------------------------------------------------------- show / hide
        private void OnCfg() => Theme.UI(() => { if (_shown) { Teardown(); Sync(); } });

        private bool Wanted()
        {
            if (_disposed) return false;
            if (_demo) return true;
            if (!_cfg.Current.ShowEye || _cfg.Current.Mode != ProtectMode.Sentry) return false;
            var s = _state;
            return s == SentryState.Armed || s == SentryState.Alert || s == SentryState.Recording;
        }

        private void Sync()
        {
            try
            {
                if (Wanted()) { if (!_shown) Build(); }
                else if (_shown) Teardown();
            }
            catch (Exception ex) { try { _log.Add(LogKind.Error, "Eye: " + ex.Message); } catch { } Teardown(); }
        }

        private void Build()
        {
            var c = _cfg.Current;
            var screens = c.EyeAllMonitors ? WF.Screen.AllScreens : new[] { WF.Screen.PrimaryScreen ?? WF.Screen.AllScreens[0] };
            foreach (var s in screens)
            {
                try { _scenes.Add(MakeWindow(s.Bounds, c)); } catch { }
            }
            if (_scenes.Count == 0) return;
            _shown = true;
            _last = _clock.Elapsed.TotalSeconds;
            _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            _timer.Tick += (_, _) => Step();
            _timer.Start();
        }

        private void Teardown()
        {
            try { _timer?.Stop(); _timer = null; } catch { }
            foreach (var s in _scenes) { try { s.Win.Close(); } catch { } }
            _scenes.Clear();
            _shown = false;
        }

        private static Scene MakeWindow(System.Drawing.Rectangle b, SentryConfig c)
        {
            var w = new Window
            {
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, AllowsTransparency = true,
                Background = Brushes.Transparent, Topmost = true, ShowInTaskbar = false, ShowActivated = false,
                Focusable = false, WindowStartupLocation = WindowStartupLocation.Manual
            };
            IntPtr hwnd = new WindowInteropHelper(w).EnsureHandle();
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_LAYERED);
            SetWindowPos(hwnd, HWND_TOPMOST, b.X, b.Y, b.Width, b.Height, SWP_NOACTIVATE);
            double k = GetDpiForWindow(hwnd) / 96.0; if (k < 0.5) k = 1;
            w.Left = b.X / k; w.Top = b.Y / k; w.Width = b.Width / k; w.Height = b.Height / k;
            var sc = new Scene(w, b.Width / k, b.Height / k, c);
            w.Content = sc.Root;
            w.Show();
            SetWindowPos(hwnd, HWND_TOPMOST, b.X, b.Y, b.Width, b.Height, SWP_NOACTIVATE);
            return sc;
        }

        // ---------------------------------------------------------------- simulation
        private static double SmoothDamp(double cur, double target, ref double vel, double smoothTime, double dt)
        {
            smoothTime = Math.Max(0.0001, smoothTime);
            double omega = 2.0 / smoothTime, x = omega * dt;
            double e = 1.0 / (1.0 + x + 0.48 * x * x + 0.235 * x * x * x);
            double change = cur - target;
            double temp = (vel + omega * change) * dt;
            vel = (vel - omega * temp) * e;
            return target + (change + temp) * e;
        }

        private void Step()
        {
            try
            {
                double now = _clock.Elapsed.TotalSeconds;
                double dt = Math.Clamp(now - _last, 0.001, 0.1);
                _last = now; _t += dt;

                SentryState st = _state;
                Observation? obs = _obs;
                bool stale = (Stopwatch.GetTimestamp() - _obsStamp) / (double)Stopwatch.Frequency > 1.0;
                Subject? tgt = null;

                if (_demo)
                {
                    _demoT += dt;
                    st = _demoT < 2 ? SentryState.Armed : _demoT < 3.2 ? SentryState.Alert : SentryState.Recording;
                    if (_demoT >= 2)
                    {
                        double u = Math.Clamp((_demoT - 2.0) / 6.0, 0, 1);
                        tgt = new Subject(1, SubjectKind.Face, Identity.Unknown, (float)(-0.85 + 1.7 * u), (float)(-0.05 + 0.1 * Math.Sin(u * 9)), 0.22f, true, 0.9f, CamKind.Rgb);
                    }
                    if (_demoT >= 8) { _demo = false; var d = _demoDone; _demoDone = null; try { d?.Invoke(); } catch { } Sync(); if (!_shown) return; st = _state; tgt = null; }
                }
                else if (!stale && _cfg.Current.EyeFollowsSubject) tgt = SubjectMath.PickTarget(obs);

                if (st == SentryState.Disarmed || st == SentryState.CameraProblem) { Sync(); return; }

                var c = _cfg.Current;

                // ---- aim
                double smoothAim;
                if (tgt != null)
                {
                    _aimX = tgt.X; _aimY = tgt.Y; _size = tgt.Size; _lostFor = 0; smoothAim = 0.12;
                }
                else
                {
                    _lostFor += dt;
                    if (_lostFor < 1.5) smoothAim = 0.35;                       // hold where the subject vanished
                    else { _aimX = 0.8 * Math.Sin(_t * 2 * Math.PI / 9.0); _aimY = 0.08 * Math.Sin(_t * 0.7); smoothAim = 0.8; _size = 0; }  // calm idle scan
                }
                bool following = tgt != null || _lostFor < 1.5;

                // tiny saccades while following
                if (_t >= _nextSacc)
                {
                    _nextSacc = _t + 0.3 + _rng.NextDouble() * 0.9;
                    _jtx = (_rng.NextDouble() - 0.5) * 0.05; _jty = (_rng.NextDouble() - 0.5) * 0.05;
                }
                _jx = SmoothDamp(_jx, following ? _jtx : 0, ref _vjx, 0.05, dt);
                _jy = SmoothDamp(_jy, following ? _jty : 0, ref _vjy, 0.05, dt);

                _ix = SmoothDamp(_ix, Math.Clamp(_aimX, -1, 1), ref _vix, smoothAim, dt);
                _iy = SmoothDamp(_iy, Math.Clamp(_aimY, -1, 1), ref _viy, smoothAim, dt);

                // ---- lids / pupil / colour per state
                double openT, pupilT, inten, tr, tg, tb, reticle = 0, snap = 0.22;
                switch (st)
                {
                    case SentryState.Alert:     openT = 1.0;  pupilT = 0.62; inten = 1.0; (tr, tg, tb) = (0xFB, 0xBF, 0x24); snap = 0.04; break;
                    case SentryState.Recording: openT = 0.95; pupilT = 0.88; inten = 1.0; (tr, tg, tb) = (0xFF, 0x3B, 0x3B); reticle = 1; snap = 0.12; break;
                    default:                    openT = following ? 0.75 : 0.5; pupilT = 1.0; inten = 0.62; (tr, tg, tb) = (0x22, 0xD3, 0xEE); break;
                }
                if (following && _size > 0) pupilT += Math.Clamp((_size - 0.15) * 1.6, -0.15, 0.4);   // person is close -> wider pupil

                // calm slow blink while armed
                double blink = 0;
                if (st == SentryState.Armed && !following)
                {
                    if (_blinkT < 0 && _t >= _nextBlink) { _blinkT = 0; _nextBlink = _t + 4 + _rng.NextDouble() * 5; }
                    if (_blinkT >= 0)
                    {
                        _blinkT += dt;
                        double p = _blinkT / 0.45;
                        blink = p >= 1 ? 0 : 1 - Math.Abs(2 * p - 1);
                        if (p >= 1) _blinkT = -1;
                    }
                }
                else _blinkT = -1;

                _open = SmoothDamp(_open, openT, ref _vopen, snap, dt);
                _pupil = SmoothDamp(_pupil, pupilT, ref _vpupil, snap + 0.05, dt);
                _inten += (inten - _inten) * (1 - Math.Exp(-dt * 5));
                double kc = 1 - Math.Exp(-dt * 8);
                _cr += (tr - _cr) * kc; _cg += (tg - _cg) * kc; _cb += (tb - _cb) * kc;
                _recPulse = 0.5 + 0.5 * Math.Sin(_t * 2 * Math.PI * 1.2);

                var f = new Frame
                {
                    Lid = Math.Clamp(_open * (1 - blink), 0.02, 1),
                    X = Math.Clamp(_ix + _jx, -1.05, 1.05), Y = Math.Clamp(_iy + _jy, -1.05, 1.05),
                    Pupil = _pupil, Inten = _inten, Reticle = reticle, Pulse = _recPulse, T = _t,
                    R = (byte)Math.Clamp(_cr, 0, 255), G = (byte)Math.Clamp(_cg, 0, 255), B = (byte)Math.Clamp(_cb, 0, 255),
                    Rec = st == SentryState.Recording && c.EyeShowRecDot,
                    Dim = st == SentryState.Armed
                };
                foreach (var s in _scenes) s.Apply(f);
            }
            catch (Exception ex) { try { _log.Add(LogKind.Error, "Eye frame: " + ex.Message); } catch { } }
        }

        private struct Frame
        {
            public double Lid, X, Y, Pupil, Inten, Reticle, Pulse, T;
            public byte R, G, B;
            public bool Rec, Dim;
        }

        // ---------------------------------------------------------------- one overlay window's visual tree
        private sealed class Scene
        {
            private const double EW = 400, EH = 240, CX = 200, CY = 120;

            public readonly Window Win;
            public readonly Grid Root;
            private readonly Grid _eye;
            private readonly PathGeometry _lid = new();
            private readonly QuadraticBezierSegment _top, _bot;
            private readonly TranslateTransform _irisT = new();
            private readonly ScaleTransform _pupilS = new(1, 1);
            private readonly RotateTransform _ret = new();
            private readonly TranslateTransform _scanT = new();
            private readonly SolidColorBrush _stroke = new(), _glow = new(), _dot = new();
            private readonly GradientStop _g1 = new(), _g2 = new(), _g3 = new();
            private readonly Ellipse _recDot, _retRing, _glint;
            private readonly TextBlock _recTx;
            private readonly Path _ticks;
            private readonly double _baseOpacity;
            private readonly Rectangle _scan;

            public Scene(Window w, double W, double H, SentryConfig c)
            {
                Win = w;
                Root = new Grid { Width = W, Height = H, IsHitTestVisible = false };
                if (c.EyeLayout == EyeLayout.Center && c.EyeScrimPercent > 0)
                {
                    Root.Children.Add(new Rectangle { Fill = new SolidColorBrush(Color.FromArgb((byte)(Math.Clamp(c.EyeScrimPercent, 0, 90) * 255 / 100), 3, 5, 9)), IsHitTestVisible = false });
                }

                // ---- almond lid geometry (shared by outline, sclera and clip)
                var fig = new PathFigure { StartPoint = new Point(10, CY), IsClosed = true };
                _top = new QuadraticBezierSegment(new Point(CX, CY - 40), new Point(390, CY), true);
                _bot = new QuadraticBezierSegment(new Point(CX, CY + 40), new Point(10, CY), true);
                fig.Segments.Add(_top); fig.Segments.Add(_bot);
                _lid.Figures.Add(fig);

                var cv = new Canvas { Width = EW, Height = EH };
                var sclera = new Path
                {
                    Data = _lid,
                    Fill = new RadialGradientBrush(new GradientStopCollection
                    {
                        new GradientStop(Color.FromRgb(0x1C, 0x24, 0x2E), 0), new GradientStop(Color.FromRgb(0x0B, 0x0F, 0x14), 1)
                    })
                };
                cv.Children.Add(new Path { Data = _lid, Stroke = _glow, StrokeThickness = 14, StrokeLineJoin = PenLineJoin.Round });
                cv.Children.Add(sclera);

                // clipped content: hex texture, scan line, iris
                var clipHost = new Canvas { Width = EW, Height = EH, Clip = _lid };
                clipHost.Children.Add(new Rectangle { Width = EW, Height = EH, Fill = HexBrush(), Opacity = 0.55 });
                _scan = new Rectangle
                {
                    Width = EW, Height = 36, RenderTransform = _scanT, Opacity = 0.5,
                    Fill = new LinearGradientBrush(new GradientStopCollection
                    {
                        new GradientStop(Color.FromArgb(0, 255, 255, 255), 0), new GradientStop(Color.FromArgb(0x30, 255, 255, 255), 0.5), new GradientStop(Color.FromArgb(0, 255, 255, 255), 1)
                    }, 90)
                };
                clipHost.Children.Add(_scan);

                var iris = new Canvas { RenderTransform = _irisT };
                var irisBrush = new RadialGradientBrush();
                irisBrush.GradientStops.Add(_g1); irisBrush.GradientStops.Add(_g2); irisBrush.GradientStops.Add(_g3);
                _g1.Offset = 0.30; _g2.Offset = 0.75; _g3.Offset = 1.0;
                var irisE = new Ellipse { Width = 136, Height = 136, Fill = irisBrush, Stroke = new SolidColorBrush(Color.FromArgb(0xC0, 4, 6, 9)), StrokeThickness = 3 };
                Canvas.SetLeft(irisE, -68); Canvas.SetTop(irisE, -68);
                iris.Children.Add(irisE);
                var pupil = new Ellipse
                {
                    Width = 58, Height = 58, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = _pupilS,
                    Fill = new RadialGradientBrush(Color.FromRgb(0x10, 0x12, 0x16), Color.FromRgb(0x00, 0x00, 0x00))
                };
                Canvas.SetLeft(pupil, -29); Canvas.SetTop(pupil, -29);
                iris.Children.Add(pupil);
                _glint = new Ellipse { Width = 17, Height = 17, Fill = new SolidColorBrush(Color.FromArgb(0xE0, 255, 255, 255)) };
                Canvas.SetLeft(_glint, -30); Canvas.SetTop(_glint, -32);
                iris.Children.Add(_glint);
                var g2 = new Ellipse { Width = 7, Height = 7, Fill = new SolidColorBrush(Color.FromArgb(0x90, 255, 255, 255)) };
                Canvas.SetLeft(g2, 12); Canvas.SetTop(g2, 14);
                iris.Children.Add(g2);

                // tracking reticle ring (recording only)
                var retHost = new Canvas { RenderTransform = _ret };
                _retRing = new Ellipse { Width = 176, Height = 176, Stroke = _stroke, StrokeThickness = 2, StrokeDashArray = new DoubleCollection { 3, 5 }, Opacity = 0 };
                Canvas.SetLeft(_retRing, -88); Canvas.SetTop(_retRing, -88);
                retHost.Children.Add(_retRing);
                iris.Children.Add(retHost);
                _ticks = new Path { Data = Geometry.Parse("M-96,0 H-80 M96,0 H80 M0,-96 V-80 M0,80 V96"), Stroke = _stroke, StrokeThickness = 2, Opacity = 0 };
                iris.Children.Add(_ticks);

                clipHost.Children.Add(iris);
                cv.Children.Add(clipHost);
                cv.Children.Add(new Path { Data = _lid, Stroke = _stroke, StrokeThickness = 4, StrokeLineJoin = PenLineJoin.Round });

                // REC dot
                _recDot = new Ellipse { Width = 14, Height = 14, Fill = _dot, Opacity = 0 };
                Canvas.SetLeft(_recDot, 12); Canvas.SetTop(_recDot, 208);
                _recTx = new TextBlock { Text = "REC", Foreground = _dot, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 15, Opacity = 0 };
                Canvas.SetLeft(_recTx, 32); Canvas.SetTop(_recTx, 205);
                cv.Children.Add(_recDot); cv.Children.Add(_recTx);

                // size + position
                double ew, eh;
                if (c.EyeLayout == EyeLayout.Center)
                {
                    ew = Math.Min(W * 0.55, H * 0.62 * EW / EH);
                }
                else ew = Math.Clamp(W * 0.12, 170, 300);
                eh = ew * EH / EW;
                _eye = new Grid { Width = ew, Height = eh, IsHitTestVisible = false };
                _eye.Children.Add(new Viewbox { Stretch = Stretch.Uniform, Child = cv });
                if (c.EyeLayout == EyeLayout.Center) { _eye.HorizontalAlignment = HorizontalAlignment.Center; _eye.VerticalAlignment = VerticalAlignment.Center; }
                else { _eye.HorizontalAlignment = HorizontalAlignment.Right; _eye.VerticalAlignment = VerticalAlignment.Bottom; _eye.Margin = new Thickness(0, 0, 28, 28); }
                _baseOpacity = Math.Clamp(c.EyeOpacityPercent, 5, 100) / 100.0;
                _eye.Opacity = _baseOpacity;
                Root.Children.Add(_eye);
            }

            public void Apply(Frame f)
            {
                var col = Color.FromRgb(f.R, f.G, f.B);
                _stroke.Color = col;
                _glow.Color = Color.FromArgb(0x26, f.R, f.G, f.B);
                _dot.Color = Color.FromRgb(0xFF, 0x3B, 0x3B);
                _g1.Color = Color.FromRgb((byte)(f.R / 5), (byte)(f.G / 5), (byte)(f.B / 5));
                _g2.Color = Color.FromRgb((byte)(f.R * 0.8), (byte)(f.G * 0.8), (byte)(f.B * 0.8));
                _g3.Color = Color.FromRgb((byte)(f.R / 3), (byte)(f.G / 3), (byte)(f.B / 3));

                double h = 190 * f.Lid;
                _top.Point1 = new Point(CX, CY - h);
                _bot.Point1 = new Point(CX, CY + h);

                // iris travels with the subject; |X|=1 reaches the corners. Vertical travel shrinks with the lid opening.
                _irisT.X = CX + f.X * 104;
                _irisT.Y = CY + f.Y * 34 * f.Lid;
                _pupilS.ScaleX = _pupilS.ScaleY = Math.Clamp(f.Pupil, 0.4, 1.5);
                _ret.Angle = f.T * 25;
                _retRing.Opacity = f.Reticle;
                _ticks.Opacity = f.Reticle * 0.8;
                _scanT.Y = (EH - 36) * (0.5 + 0.5 * Math.Sin(f.T * 0.8));
                _recDot.Opacity = f.Rec ? 0.35 + 0.65 * f.Pulse : 0;
                _recTx.Opacity = f.Rec ? 0.55 + 0.45 * f.Pulse : 0;
                _eye.Opacity = _baseOpacity * f.Inten;
            }

            private static Brush HexBrush()
            {
                var g = Geometry.Parse("M0,16 L27.71,0 L55.43,16 L55.43,48 L27.71,64 L0,48 Z M27.71,64 L27.71,96");
                var d = new GeometryDrawing(null, new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0x22, 0xD3, 0xEE)), 1), g);
                var b = new DrawingBrush(d)
                {
                    TileMode = TileMode.Tile,
                    Viewbox = new Rect(0, 0, 55.43, 96), ViewboxUnits = BrushMappingMode.Absolute,
                    Viewport = new Rect(0, 0, 36, 62.4), ViewportUnits = BrushMappingMode.Absolute
                };
                b.Freeze();
                return b;
            }
        }
    }
}
