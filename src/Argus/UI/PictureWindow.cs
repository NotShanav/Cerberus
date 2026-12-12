using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace PresenceGuard
{
    /// <summary>
    /// Enroll / remove / test the picture. The preview is shown for enrollment only and is hidden while testing
    /// (testing behaves like real verification). Camera captures are cropped to the guide box so the room
    /// around the picture does not become part of the reference.
    /// </summary>
    internal sealed class PictureWindow : Window
    {
        private const double BoxW = 0.6, BoxH = 0.8;   // guide box as a fraction of the camera frame

        private readonly PicService _pic;
        private readonly IDisposable _hold;
        private readonly ICameraHub _hub;
        private readonly CancellationTokenSource _cts = new();
        private CancellationTokenSource? _testCts;

        private readonly Image _img = new() { Stretch = Stretch.Fill };
        private readonly Grid _stage = new() { Width = 640, Height = 480, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(-1, 1) };
        private readonly Rectangle _box = new() { Stroke = Theme.Br("#22D3EE"), StrokeThickness = 3, RadiusX = 12, RadiusY = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _cover = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20, 0, 20, 0), Foreground = Theme.Br("#8B93A1") };
        private readonly TextBlock _count = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0) };
        private readonly TextBlock _msg = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, MinHeight = 56, Margin = new Thickness(0, 6, 0, 0) };
        private Button _capture = null!, _file = null!, _test = null!, _remove = null!;

        private volatile CamFrame? _latest;
        private int _painting;
        private bool _camOk, _busy, _testing, _wantTest, _closed;

        public PictureWindow(PicService pic, bool startTest)
        {
            _pic = pic; _wantTest = startTest;
            _hold = pic.Hold();                 // keeps guard/sentry off the camera while we are open
            _hub = pic.CreateCamera();

            Resources = Theme.Styles();
            WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize; Topmost = true; Width = 440; SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = Theme.Font; FontSize = 13; Foreground = Theme.Br("#E6E8EB"); UseLayoutRounding = true;
            Content = BuildUi();

            Loaded += async (_, _) => await StartCamera();
            RefreshState();
        }

        private UIElement BuildUi()
        {
            _stage.Children.Add(_img);
            _stage.Children.Add(_box);
            SizeBox();
            _cover.Text = "Starting RGB camera...";
            var view = new Grid();
            view.Children.Add(new Viewbox { Child = _stage, Stretch = Stretch.Uniform });
            view.Children.Add(_cover);
            var frame = new Border { Width = 372, Height = 279, CornerRadius = new CornerRadius(12), Background = Theme.Br("#181B21"), Child = view, ClipToBounds = true };

            _capture = Btn("Capture", "Accent", () => _ = CaptureAsync());
            _file = Btn("Choose image file...", "Flat", () => _ = ChooseFileAsync());
            _test = Btn("Test picture", "Flat", ToggleTest);
            _remove = Btn("Remove picture", "Flat", Remove);
            _remove.Foreground = Theme.Br("#FF8A8A");
            var close = Btn("Close", "Flat", Close);

            var col = new StackPanel { Margin = new Thickness(24, 22, 24, 22) };
            col.Children.Add(new TextBlock { Text = "Picture authentication", FontSize = 20, FontWeight = FontWeights.SemiBold });
            col.Children.Add(new TextBlock
            {
                Text = "Use a detailed image (not a plain one). With the camera, hold it so it FILLS the box - anything else inside the box is learned as part of the picture.",
                FontSize = 12, Foreground = Theme.Br("#8B93A1"), Margin = new Thickness(0, 2, 0, 14), TextWrapping = TextWrapping.Wrap
            });
            col.Children.Add(frame);
            col.Children.Add(_count);
            col.Children.Add(_msg);
            col.Children.Add(Row(_capture, _file));
            col.Children.Add(Row(_test, _remove, close));

            var shell = new Border
            {
                Margin = new Thickness(10), CornerRadius = new CornerRadius(14), Background = Theme.Br("#0F1115"),
                BorderBrush = Theme.Br("#262B33"), BorderThickness = new Thickness(1), Child = col,
                Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 2, Opacity = 0.5, Color = Colors.Black }
            };
            shell.MouseLeftButtonDown += (_, _) => { try { DragMove(); } catch { } };
            return shell;
        }

        private Button Btn(string text, string style, Action click)
        {
            var b = new Button { Content = text, Style = (Style)Resources[style], Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0) };
            b.Click += (_, _) => { try { click(); } catch (Exception ex) { Say(ex.Message, false); } };
            return b;
        }

        private static StackPanel Row(params UIElement[] items)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            foreach (var i in items) p.Children.Add(i);
            return p;
        }

        private void SizeBox() { _box.Width = _stage.Width * BoxW; _box.Height = _stage.Height * BoxH; }

        private void Say(string text, bool? good)
        {
            _msg.Text = text;
            _msg.Foreground = Theme.Br(good == null ? "#E6E8EB" : good.Value ? "#34D399" : "#FF8A8A");
        }

        private void RefreshState()
        {
            int n = _pic.Auth.ReferenceCount;
            _count.Text = $"{n} / {PicAuth.MaxViews} views enrolled";
            _capture.IsEnabled = _camOk && !_busy && !_testing && n < PicAuth.MaxViews;
            _file.IsEnabled = !_busy && !_testing && n < PicAuth.MaxViews;
            _test.IsEnabled = _camOk && !_busy && (_testing || n > 0);
            _test.Content = _testing ? "Stop test" : "Test picture";
            _remove.IsEnabled = !_busy && !_testing && n > 0;
        }

        // ------------------------------------------------------------------ camera
        private async Task StartCamera()
        {
            try
            {
                _hub.Frame += OnFrame;
                bool ok = await Task.Run(() => _hub.StartAsync(CamSource.RgbOnly, 15, _cts.Token));
                if (_closed) { _ = Task.Run(() => _hub.Stop()); return; }
                _camOk = ok;
                if (!ok) _cover.Text = "Couldn't open the RGB camera. Check Windows camera privacy (desktop apps) and close other camera apps. You can still choose an image file.";
                else if (!_testing) _cover.Text = "";
                RefreshState();
                if (ok && _wantTest) StartTest();
            }
            catch (Exception ex) { if (!_closed) Say(ex.Message, false); }
        }

        private void OnFrame(CamFrame f)   // camera thread
        {
            if (f.Kind != CamKind.Rgb || f.Bgr24 == null) return;
            _latest = f;
            if (Interlocked.Exchange(ref _painting, 1) == 1) return;
            Theme.UI(() =>
            {
                try
                {
                    if (_closed || _testing) return;
                    if (_stage.Width != f.Width || _stage.Height != f.Height) { _stage.Width = f.Width; _stage.Height = f.Height; SizeBox(); }
                    var bs = BitmapSource.Create(f.Width, f.Height, 96, 96, PixelFormats.Bgr24, null, f.Bgr24!, f.Width * 3);
                    bs.Freeze();
                    _img.Source = bs;
                    _cover.Text = "";
                }
                finally { Volatile.Write(ref _painting, 0); }
            });
        }

        // ------------------------------------------------------------------ enroll / remove
        private async Task CaptureAsync()
        {
            var f = _latest;
            if (f == null || f.Bgr24 == null || (DateTime.UtcNow - f.Utc).TotalSeconds > 1)
            {
                Say("No fresh camera frame - try again.", false);
                return;
            }
            await Enroll(() =>
            {
                var (w, h, bgr, gray) = Crop(f);
                return _pic.Auth.EnrollFromFrame(w, h, bgr, gray);
            });
        }

        private async Task ChooseFileAsync()
        {
            var dlg = new OpenFileDialog { Title = "Choose a picture", Filter = "Pictures|*.jpg;*.jpeg;*.png;*.bmp;*.webp", CheckFileExists = true };
            if (dlg.ShowDialog(this) != true) return;
            var path = dlg.FileName;
            await Enroll(() => _pic.Auth.EnrollFromFile(path));
        }

        private async Task Enroll(Func<bool> add)
        {
            try
            {
                _busy = true; RefreshState(); Say("Reading the picture...", null);
                bool ok = await Task.Run(add);
                if (_closed) return;
                if (ok)
                {
                    _pic.ResetFailures();
                    Say("View added. Now press Test picture: it must match with the picture shown and NOT match with it put away.", true);
                }
                else Say(_pic.Auth.LastError ?? "Couldn't enroll that picture.", false);
            }
            catch (Exception ex) { if (!_closed) Say(ex.Message, false); }
            finally { _busy = false; if (!_closed) RefreshState(); }
        }

        private static (int W, int H, byte[] Bgr, byte[] Gray) Crop(CamFrame f)
        {
            int w = (int)(f.Width * BoxW), h = (int)(f.Height * BoxH);
            int x = (f.Width - w) / 2, y = (f.Height - h) / 2;
            var bgr = new byte[w * h * 3];
            var gray = new byte[w * h];
            for (int row = 0; row < h; row++)
            {
                int src = (y + row) * f.Width + x;
                Buffer.BlockCopy(f.Bgr24!, src * 3, bgr, row * w * 3, w * 3);
                Buffer.BlockCopy(f.Gray8, src, gray, row * w, w);
            }
            return (w, h, bgr, gray);
        }

        private void Remove()
        {
            var r = System.Windows.MessageBox.Show(this, "Remove the enrolled picture (all views)?", "Cerberus",
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (r != MessageBoxResult.Yes) return;
            _pic.Auth.Clear();
            _pic.ResetFailures();
            Say("Picture removed. Face authentication is used until you add a new one.", null);
            RefreshState();
        }

        // ------------------------------------------------------------------ test (no preview, no lockout, no side effects)
        public void StartTest()
        {
            if (_testing || _closed) return;
            if (!_camOk) { _wantTest = true; return; }
            if (_busy || !_pic.Auth.HasEnrollment) { Say("Enroll a picture first.", null); return; }
            _wantTest = false;
            _ = TestLoop();
        }

        private void ToggleTest()
        {
            if (_testing) { _testCts?.Cancel(); return; }
            StartTest();
        }

        private async Task TestLoop()
        {
            var test = _testCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            _testing = true;
            _img.Source = null; _box.Visibility = Visibility.Collapsed;
            _cover.Text = "Testing - the preview is hidden, as during a real check. Show your picture to the camera.";
            Say("Looking...", null);
            RefreshState();
            try
            {
                while (!test.IsCancellationRequested)
                {
                    var frames = await PicService.CollectAsync(_hub, 0, test.Token);
                    var r = await Task.Run(() => _pic.Auth.Evaluate(frames));
                    if (test.IsCancellationRequested) break;
                    Say($"{(r.Matched ? "MATCHED" : "Not matched")}  -  score {r.Score:0.00}, {r.FramesUsed} frames used\n{r.Detail}", r.Matched);
                    await Task.Delay(300, test.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!_closed) Say(ex.Message, false); }
            finally
            {
                _testing = false;
                _testCts = null;
                test.Dispose();
                if (!_closed)
                {
                    _box.Visibility = Visibility.Visible;
                    _cover.Text = "";
                    RefreshState();
                }
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _closed = true;
            try { _cts.Cancel(); } catch { }
            _hub.Frame -= OnFrame;
            var hub = _hub; var hold = _hold;
            // Stop() can block for a few seconds; release the hold only after the camera is closed.
            _ = Task.Run(() => { try { hub.Dispose(); } finally { hold.Dispose(); } });
            base.OnClosed(e);
        }
    }
}
