using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Win32;
using WF = System.Windows.Forms;

namespace PresenceGuard
{
    public sealed partial class TrayHost : IDisposable
    {
        private readonly IGuardController _guard;
        private readonly IConfigStore _cfg;
        private readonly IActivityLog _log;
        private readonly IEnrollmentService _enroll;
        private readonly IEnrollmentStore _store;
        private readonly ISentryBrain _brain;
        private readonly WatchingEye _eye;
        private readonly ISentryConfigStore _sCfg;
        private readonly IIncidentStore _incidents;
        private readonly IIncidentRecorder _rec;
        private readonly IModalEnrollment _modal;
        private readonly Action _exit;

        private WF.NotifyIcon? _ni;
        private Icon? _icon;
        private IntPtr _hIcon;
        private string? _shownHex;
        private WF.ToolStripMenuItem _status = null!, _pause = null!, _resume = null!, _arm = null!, _mode = null!, _check = null!;
        private WF.ToolStripMenuItem _mOff = null!, _mGuard = null!, _mSentry = null!;
        private DispatcherTimer? _timer;
        private SettingsWindow? _win;
        private IncidentsWindow? _incWin;
        private EnrollmentWindow? _rgbWin;
        private HotKeyWindow? _hotkey;
        private int _pending;
        private bool _balloonIsIncident;
        private bool _disposed;

        private static readonly Color Fg = Color.FromArgb(0xE6, 0xE8, 0xEB);
        private static readonly Color Bg = Color.FromArgb(0x18, 0x1B, 0x21);

        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);

        public TrayHost(IGuardController guard, IConfigStore cfg, IActivityLog log,
                        IEnrollmentService enroll, IEnrollmentStore store,
                        ISentryBrain brain, WatchingEye eye, ISentryConfigStore sCfg,
                        IIncidentStore incidents, IIncidentRecorder rec, IModalEnrollment modal, Action exitApp)
        {
            _guard = guard; _cfg = cfg; _log = log; _enroll = enroll; _store = store;
            _brain = brain; _eye = eye; _sCfg = sCfg; _incidents = incidents; _rec = rec; _modal = modal; _exit = exitApp;
        }

        public void Show() => Theme.UI(ShowCore);

        private void ShowCore()
        {
            if (_ni != null || _disposed) return;
            _ni = new WF.NotifyIcon { Visible = false, Text = "Cerberus" };
            ApplyIcon(Hex());
            _ni.ContextMenuStrip = BuildMenu();
            _ni.MouseUp += (_, e) => { if (e.Button == WF.MouseButtons.Left) Safe(() => Win().TogglePopup()); };
            _ni.BalloonTipClicked += (_, _) => Safe(() => { if (_balloonIsIncident) OpenIncidents(); else Win().OpenPopup(); });
            _ni.Visible = true;
            _guard.StateChanged += OnGuardState;
            _brain.StateChanged += OnBrainState;
            _rec.Ended += OnIncidentEnded;
            _sCfg.Changed += OnSentryCfg;
            try { SystemEvents.SessionSwitch += OnSession; } catch { }
            try
            {
                _hotkey = new HotKeyWindow(() => Theme.UI(ToggleArm));
                if (!_hotkey.Registered) _log.Add(LogKind.Info, "Hotkey Ctrl+Alt+S is already used by another app");
            }
            catch { }
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _timer.Tick += (_, _) => Refresh();
            _timer.Start();
            Refresh();
            if (!_store.HasEnrollment && Picture?.Active != true)
            {
                _ni.ShowBalloonTip(4000, "Cerberus", "Enroll your face to start", WF.ToolTipIcon.Info);
                _balloonIsIncident = false;
                Win().OpenPopup();
            }
        }

        private SettingsWindow Win() => _win ??= WithPicture(new SettingsWindow(_guard, _cfg, _log, _enroll, _store, _brain, _eye, _sCfg, _modal, EnrollRgb));

        private static void Safe(Action a) { try { a(); } catch { } }

        // ---------------- actions ----------------
        private void ToggleArm()
        {
            var s = _brain.State;
            if (s == SentryState.Disarmed || s == SentryState.CameraProblem)
            {
                if (_sCfg.Current.Mode != ProtectMode.Sentry) SentryCfgUtil.SetMode(_sCfg, ProtectMode.Sentry);
                _brain.Arm();
            }
            else _brain.Disarm();
            Refresh();
        }

        private void OpenIncidents()
        {
            if (_incWin != null) { try { _incWin.Activate(); } catch { } return; }
            var w = new IncidentsWindow(_incidents);
            _incWin = w;
            w.Closed += (_, _) => _incWin = null;
            w.Show(); w.Activate();
            _pending = 0;
        }

        private void EnrollRgb()
        {
            try
            {
                if (_rgbWin != null) { _rgbWin.Activate(); return; }
                if (_picWin != null) { _picWin.Activate(); return; }
                _brain.Disarm();   // free the cameras for the enrollment
                var hold = Picture?.Hold();
                var w = new EnrollmentWindow(_modal, CamKind.Rgb);
                _rgbWin = w;
                w.Closed += (_, _) => { _rgbWin = null; hold?.Dispose(); Refresh(); };
                w.Show();
            }
            catch { }
        }

        // ---------------- menu ----------------
        private WF.ToolStripMenuItem Item(string text, Action act)
        {
            var i = new WF.ToolStripMenuItem(text) { ForeColor = Fg, BackColor = Bg };
            i.Click += (_, _) => Safe(act);
            return i;
        }

        private WF.ContextMenuStrip BuildMenu()
        {
            var m = new WF.ContextMenuStrip { ForeColor = Fg, BackColor = Bg, Renderer = new WF.ToolStripProfessionalRenderer(new DarkColors()) { RoundedEdges = false } };
            _status = new WF.ToolStripMenuItem("Cerberus") { Enabled = false };
            _arm = Item("Arm Sentry", ToggleArm);
            _mOff = Item("Off", () => SentryCfgUtil.SetMode(_sCfg, ProtectMode.Off));
            _mGuard = Item("Guard (lock on stranger)", () => SentryCfgUtil.SetMode(_sCfg, ProtectMode.Guard));
            _mSentry = Item("Sentry (watch + record)", () => SentryCfgUtil.SetMode(_sCfg, ProtectMode.Sentry));
            _mode = new WF.ToolStripMenuItem("Mode") { ForeColor = Fg, BackColor = Bg };
            _mode.DropDownItems.Add(_mOff); _mode.DropDownItems.Add(_mGuard); _mode.DropDownItems.Add(_mSentry);
            _check = Item("Check now", async () => { try { await _guard.CheckNowAsync(); } catch { } });
            _pause = new WF.ToolStripMenuItem("Pause") { ForeColor = Fg, BackColor = Bg };
            _pause.DropDownItems.Add(Item("15 minutes", () => _guard.PauseFor(TimeSpan.FromMinutes(15))));
            _pause.DropDownItems.Add(Item("1 hour", () => _guard.PauseFor(TimeSpan.FromHours(1))));
            _pause.DropDownItems.Add(Item("Until I resume", () => _guard.PauseFor(null)));
            _resume = Item("Resume", () => _guard.Resume());
            m.Items.Add(_status);
            m.Items.Add(Item("Open Cerberus", () => Win().OpenPopup()));
            m.Items.Add(_arm);
            m.Items.Add(_mode);
            m.Items.Add(Item("Incidents...", OpenIncidents));
            m.Items.Add(Item("Enroll RGB camera", EnrollRgb));
            m.Items.Add(Item("Enroll picture", () => OpenPicture(false)));
            m.Items.Add(new WF.ToolStripSeparator());
            m.Items.Add(_check);
            m.Items.Add(_pause);
            m.Items.Add(_resume);
            m.Items.Add(new WF.ToolStripSeparator());
            m.Items.Add(Item("Exit", _exit));
            m.Opening += (_, _) => Safe(UpdateMenu);
            return m;
        }

        private void UpdateMenu()
        {
            _status.Text = Cut(StatusLine(), 80);
            var mode = _sCfg.Current.Mode;
            _mOff.Checked = mode == ProtectMode.Off; _mGuard.Checked = mode == ProtectMode.Guard; _mSentry.Checked = mode == ProtectMode.Sentry;
            var s = _brain.State;
            bool armed = mode == ProtectMode.Sentry && (s == SentryState.Armed || s == SentryState.Alert || s == SentryState.Recording);
            _arm.Text = armed ? "Disarm Sentry" : "Arm Sentry";
            bool guardMode = mode == ProtectMode.Guard;
            bool paused = _guard.State == GuardState.Paused;
            _check.Visible = guardMode; _pause.Visible = guardMode && !paused; _resume.Visible = guardMode && paused;
        }

        private sealed class DarkColors : WF.ProfessionalColorTable
        {
            private static readonly Color Hi = Color.FromArgb(0x2A, 0x2F, 0x38);
            public override Color ToolStripDropDownBackground => Bg;
            public override Color ImageMarginGradientBegin => Bg;
            public override Color ImageMarginGradientMiddle => Bg;
            public override Color ImageMarginGradientEnd => Bg;
            public override Color MenuBorder => Hi;
            public override Color MenuItemBorder => Hi;
            public override Color MenuItemSelected => Hi;
            public override Color MenuItemSelectedGradientBegin => Hi;
            public override Color MenuItemSelectedGradientEnd => Hi;
            public override Color MenuItemPressedGradientBegin => Hi;
            public override Color MenuItemPressedGradientMiddle => Hi;
            public override Color MenuItemPressedGradientEnd => Hi;
            public override Color SeparatorDark => Hi;
            public override Color SeparatorLight => Hi;
        }

        // ---------------- status ----------------
        private bool RgbMissing()
        {
            try { return _sCfg.Current.Source != CamSource.IrOnly && !_modal.HasEnrollment(CamKind.Rgb); }
            catch { return false; }
        }

        private string StatusLine()
        {
            var mode = _sCfg.Current.Mode;
            if (mode == ProtectMode.Off) return "Off - not protecting";
            if (mode == ProtectMode.Guard) return _guard.StatusText;
            var t = _brain.StatusText;
            var s = _brain.State;
            if ((s == SentryState.Disarmed || s == SentryState.Armed) && RgbMissing()) t += " - RGB camera not enrolled";
            return t;
        }

        private string Hex()
        {
            var mode = _sCfg.Current.Mode;
            if (mode == ProtectMode.Off) return "#8B93A1";
            if (mode == ProtectMode.Guard) return Theme.StateHex(_guard.State);
            var s = _brain.State;
            if ((s == SentryState.Disarmed || s == SentryState.Armed) && RgbMissing()) return "#3B82F6";   // blue = RGB not enrolled
            return Theme.SentryHex(s);
        }

        private void OnGuardState(GuardState s) => Theme.UI(Refresh);

        private void OnBrainState(SentryState s)
        {
            Theme.UI(() =>
            {
                Refresh();
                if (s == SentryState.Disarmed) FlushIncidentBalloon();
            });
        }

        private void OnSentryCfg() => Theme.UI(Refresh);

        private void OnSession(object? sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock) Theme.UI(FlushIncidentBalloon);   // I'm back: tell me what happened
        }

        private void OnIncidentEnded(IncidentInfo info)
        {
            Theme.UI(() =>
            {
                _pending++;
                if (_brain.State == SentryState.Disarmed) FlushIncidentBalloon();
            });
        }

        private void FlushIncidentBalloon()
        {
            if (_ni == null || _disposed || _pending <= 0) return;
            if (_incWin != null) { _pending = 0; return; }
            int n = _pending; _pending = 0;
            _balloonIsIncident = true;
            _ni.ShowBalloonTip(6000, "Cerberus", $"{n} incident(s) while you were away", WF.ToolTipIcon.Warning);
        }

        private void Refresh()
        {
            try
            {
                if (_ni == null || _disposed) return;
                var hex = Hex();
                if (_shownHex != hex) ApplyIcon(hex);
                _ni.Text = Cut(StatusLine(), 63);
            }
            catch { }
        }

        private static string Cut(string? s, int max)
        {
            if (string.IsNullOrWhiteSpace(s)) return "Cerberus";
            return s.Length <= max ? s : s.Substring(0, max - 3) + "...";
        }

        private void ApplyIcon(string hex)
        {
            if (_ni == null) return;
            var h = Draw(hex, out var ic);
            var oldIcon = _icon; var oldH = _hIcon;
            _icon = ic; _hIcon = h; _shownHex = hex;
            _ni.Icon = ic;
            oldIcon?.Dispose();
            if (oldH != IntPtr.Zero) DestroyIcon(oldH);
        }

        private static Bitmap? _base;
        private static Bitmap? Base()
        {
            if (_base != null) return _base;
            try
            {
                using var st = typeof(TrayHost).Assembly.GetManifestResourceStream("Argus.tray.png");
                if (st != null) { using var tmp = new Bitmap(st); _base = new Bitmap(tmp); }
            }
            catch { }
            return _base;
        }

        private static IntPtr Draw(string hex, out Icon icon)
        {
            int s = Math.Max(16, WF.SystemInformation.SmallIconSize.Width);
            using var bmp = new Bitmap(s, s, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                var b = Base();
                if (b != null) g.DrawImage(b, new Rectangle(0, 0, s, s));
                else using (var f = new SolidBrush(Color.FromArgb(0x18, 0x1B, 0x21))) g.FillEllipse(f, 1, 1, s - 2, s - 2);
                // status dot, bottom-right
                float d = s * 0.46f, x = s - d, y = s - d;
                using var ring = new SolidBrush(Color.FromArgb(0xFF, 0x0F, 0x11, 0x15));
                g.FillEllipse(ring, x - 1f, y - 1f, d + 2f, d + 2f);
                using var dot = new SolidBrush(ColorTranslator.FromHtml(hex));
                g.FillEllipse(dot, x + 0.5f, y + 0.5f, d - 1f, d - 1f);
            }
            IntPtr h = bmp.GetHicon();
            icon = Icon.FromHandle(h);
            return h;
        }

        // ---------------- Ctrl+Alt+S ----------------
        private sealed class HotKeyWindow : WF.NativeWindow, IDisposable
        {
            [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
            [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr h, int id);
            private const int WM_HOTKEY = 0x0312;
            private readonly Action _fire;
            public bool Registered { get; }

            public HotKeyWindow(Action fire)
            {
                _fire = fire;
                CreateHandle(new WF.CreateParams());
                Registered = RegisterHotKey(Handle, 1, 0x0002 | 0x0001 | 0x4000, (uint)'S');   // Ctrl+Alt+S, no repeat
            }

            protected override void WndProc(ref WF.Message m)
            {
                if (m.Msg == WM_HOTKEY) { try { _fire(); } catch { } return; }
                base.WndProc(ref m);
            }

            public void Dispose()
            {
                try { if (Handle != IntPtr.Zero) { UnregisterHotKey(Handle, 1); DestroyHandle(); } } catch { }
            }
        }

        // ---------------- dispose ----------------
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                var d = System.Windows.Application.Current?.Dispatcher;
                if (d == null || d.CheckAccess()) DisposeCore(); else d.Invoke(new Action(DisposeCore));
            }
            catch { }
        }

        private void DisposeCore()
        {
            Safe(() => _guard.StateChanged -= OnGuardState);
            Safe(() => _brain.StateChanged -= OnBrainState);
            Safe(() => _rec.Ended -= OnIncidentEnded);
            Safe(() => _sCfg.Changed -= OnSentryCfg);
            Safe(() => SystemEvents.SessionSwitch -= OnSession);
            Safe(() => { _hotkey?.Dispose(); _hotkey = null; });
            Safe(() => { _timer?.Stop(); _timer = null; });
            Safe(() => { _win?.Shutdown(); _win = null; });
            Safe(() => { _incWin?.Close(); _incWin = null; });
            Safe(() => { _rgbWin?.Close(); _rgbWin = null; });
            Safe(() => { _picWin?.Close(); _picWin = null; });
            Safe(() =>
            {
                if (_ni != null) { _ni.Visible = false; _ni.ContextMenuStrip?.Dispose(); _ni.Dispose(); _ni = null; }
                _icon?.Dispose(); _icon = null;
                if (_hIcon != IntPtr.Zero) { DestroyIcon(_hIcon); _hIcon = IntPtr.Zero; }
            });
        }
    }
}
