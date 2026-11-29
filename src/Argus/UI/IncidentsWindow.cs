using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace PresenceGuard
{
    internal sealed class IncidentsWindow : Window
    {
        private readonly IIncidentStore _store;
        private readonly StackPanel _rows = new();
        private readonly StackPanel _timeline = new();
        private readonly TextBlock _title = new() { FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _sub = new() { FontSize = 11.5, Foreground = Theme.Br("#8B93A1"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
        private readonly TextBlock _empty = new() { Text = "No incidents recorded", Foreground = Theme.Br("#8B93A1"), Margin = new Thickness(14), FontSize = 12.5 };
        private Button _play = null!, _pin = null!, _del = null!, _delAll = null!, _open = null!;
        private List<IncidentInfo> _items = new();
        private string? _sel;
        private bool _closed;

        public IncidentsWindow(IIncidentStore store)
        {
            _store = store;
            Resources = Theme.Styles();
            Title = "Cerberus - Incidents";
            WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize; Width = 860; Height = 560;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = Theme.Font; FontSize = 12.5; Foreground = Theme.Br("#E6E8EB"); UseLayoutRounding = true;

            _play = Btn("Play", "Accent"); _pin = Btn("Pin", "Flat"); _del = Btn("Delete", "Flat"); _delAll = Btn("Delete all (keep pinned)", "Flat"); _open = Btn("Open folder", "Flat");
            _del.Foreground = Theme.Br("#FF8A8A"); _delAll.Foreground = Theme.Br("#FF8A8A");
            _play.Click += (_, _) => PlaySelected();
            _pin.Click += (_, _) => Safe(() => { var i = Cur(); if (i != null) _store.SetPinned(i.Id, !i.Pinned); });
            _del.Click += (_, _) => Safe(DeleteSelected);
            _delAll.Click += (_, _) => Safe(DeleteAll);
            _open.Click += (_, _) => Safe(OpenFolder);

            var close = new Button { Content = "\u2715", Style = (Style)Resources["Flat"], Width = 30, Height = 28, HorizontalAlignment = HorizontalAlignment.Right };
            close.Click += (_, _) => Close();

            var head = new DockPanel { Margin = new Thickness(18, 14, 14, 8) };
            DockPanel.SetDock(close, Dock.Right);
            head.Children.Add(close);
            head.Children.Add(new TextBlock { Text = "Incidents", FontSize = 19, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

            // left: list
            var listHost = new StackPanel(); listHost.Children.Add(_rows); listHost.Children.Add(_empty);
            var left = new Border
            {
                Width = 360, Background = Theme.Br("#181B21"), CornerRadius = new CornerRadius(10), Margin = new Thickness(14, 0, 8, 14),
                Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = listHost, Padding = new Thickness(6) }
            };

            // right: detail
            var btns = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            foreach (var b in new[] { _play, _pin, _del, _open, _delAll }) { b.Margin = new Thickness(0, 0, 8, 8); btns.Children.Add(b); }
            var tl = new Border
            {
                Background = Theme.Br("#13161B"), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(10),
                Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _timeline }
            };
            var rightTop = new StackPanel();
            rightTop.Children.Add(_title); rightTop.Children.Add(_sub); rightTop.Children.Add(btns);
            rightTop.Children.Add(new TextBlock { Text = "TIMELINE", FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Theme.Br("#8B93A1"), Margin = new Thickness(0, 6, 0, 0) });
            var right = new DockPanel { Margin = new Thickness(8, 0, 18, 14) };
            DockPanel.SetDock(rightTop, Dock.Top);
            right.Children.Add(rightTop); right.Children.Add(tl);

            var body = new DockPanel();
            DockPanel.SetDock(left, Dock.Left);
            body.Children.Add(left); body.Children.Add(right);

            var dock = new DockPanel();
            DockPanel.SetDock(head, Dock.Top);
            dock.Children.Add(head); dock.Children.Add(body);
            head.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is not Button) { try { DragMove(); } catch { } } };

            Content = new Border
            {
                Margin = new Thickness(10), CornerRadius = new CornerRadius(14), Background = Theme.Br("#0F1115"),
                BorderBrush = Theme.Br("#262B33"), BorderThickness = new Thickness(1), Child = dock,
                Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 2, Opacity = 0.5, Color = Colors.Black }
            };
            PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };

            _store.Changed += OnChanged;
            Reload();
        }

        protected override void OnClosed(EventArgs e)
        {
            _closed = true;
            try { _store.Changed -= OnChanged; } catch { }
            base.OnClosed(e);
        }

        private void OnChanged() => Theme.UI(() => { if (!_closed) Reload(); });

        private Button Btn(string t, string style) =>
            new() { Content = t, Style = (Style)Resources[style], Padding = new Thickness(12, 6, 12, 6) };

        private static void Safe(Action a) { try { a(); } catch { } }

        private IncidentInfo? Cur() => _items.Find(i => i.Id == _sel);

        // ---------------- data ----------------
        private void Reload()
        {
            try
            {
                try { _items = new List<IncidentInfo>(_store.List()); } catch { _items = new List<IncidentInfo>(); }
                if (_sel == null || _items.Find(i => i.Id == _sel) == null) _sel = _items.Count > 0 ? _items[0].Id : null;
                BuildRows(); ShowDetail();
            }
            catch { }
        }

        private static string Size(long b) =>
            b >= 1L << 30 ? $"{b / (double)(1L << 30):0.0} GB" : b >= 1L << 20 ? $"{b / (double)(1L << 20):0.#} MB" : $"{Math.Max(1, b / 1024)} KB";

        private static string Dur(IncidentInfo i)
        {
            if (i.EndLocal == null) return "recording...";
            var d = i.EndLocal.Value - i.StartLocal; if (d < TimeSpan.Zero) d = TimeSpan.Zero;
            return d.TotalHours >= 1 ? $"{(int)d.TotalHours}:{d.Minutes:00}:{d.Seconds:00}" : $"{d.Minutes}:{d.Seconds:00}";
        }

        private void BuildRows()
        {
            _rows.Children.Clear();
            _empty.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var i in _items)
            {
                var inc = i;
                bool sel = inc.Id == _sel;
                var head = new DockPanel();
                var star = new TextBlock { Text = inc.Pinned ? "\u2605" : "", Foreground = Theme.Br("#FBBF24"), Margin = new Thickness(6, 0, 0, 0) };
                DockPanel.SetDock(star, Dock.Right);
                head.Children.Add(star);
                head.Children.Add(new TextBlock { Text = inc.StartLocal.ToString("ddd d MMM  HH:mm:ss"), FontWeight = FontWeights.SemiBold });
                var sub = new TextBlock
                {
                    Text = $"{Dur(inc)}  \u00B7  {Size(inc.Bytes)}  \u00B7  {inc.Reason}", FontSize = 11.5, Foreground = Theme.Br("#8B93A1"),
                    TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0)
                };
                var sp = new StackPanel(); sp.Children.Add(head); sp.Children.Add(sub);
                var row = new Border
                {
                    Child = sp, Padding = new Thickness(10, 8, 10, 8), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 0, 2), Cursor = Cursors.Hand,
                    Background = sel ? Theme.Br("#262B33") : Brushes.Transparent
                };
                row.MouseEnter += (_, _) => { if (inc.Id != _sel) row.Background = Theme.Br("#1E232A"); };
                row.MouseLeave += (_, _) => { if (inc.Id != _sel) row.Background = Brushes.Transparent; };
                row.MouseLeftButtonDown += (_, _) => { _sel = inc.Id; BuildRows(); ShowDetail(); };
                _rows.Children.Add(row);
            }
        }

        private void ShowDetail()
        {
            _timeline.Children.Clear();
            var i = Cur();
            bool has = i != null;
            foreach (var b in new[] { _play, _pin, _del, _open }) b.IsEnabled = has;
            _delAll.IsEnabled = _items.Count > 0;
            if (i == null) { _title.Text = "Select an incident"; _sub.Text = ""; _pin.Content = "Pin"; return; }

            _title.Text = i.StartLocal.ToString("dddd d MMMM yyyy, HH:mm:ss");
            _sub.Text = $"{i.Reason}  \u00B7  {Dur(i)}  \u00B7  {Size(i.Bytes)}  \u00B7  {i.ClipCount} clip(s)" + (i.Pinned ? "  \u00B7  pinned" : "");
            _pin.Content = i.Pinned ? "Unpin" : "Pin";

            IReadOnlyList<IncidentMarker> marks;
            try { marks = _store.MarkersOf(i.Id); } catch { marks = Array.Empty<IncidentMarker>(); }
            if (marks.Count == 0) { _timeline.Children.Add(new TextBlock { Text = "No markers", Foreground = Theme.Br("#8B93A1") }); return; }
            foreach (var m in marks)
            {
                var g = new Grid { Margin = new Thickness(0, 0, 0, 5) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var local = m.Utc.ToLocalTime();
                var rel = local - i.StartLocal; if (rel < TimeSpan.Zero) rel = TimeSpan.Zero;
                var t = new TextBlock { Text = local.ToString("HH:mm:ss"), Foreground = Theme.Br("#22D3EE"), FontFamily = new FontFamily("Consolas"), ToolTip = "+" + (int)rel.TotalSeconds + " s" };
                var x = new TextBlock { Text = m.Text, TextWrapping = TextWrapping.Wrap }; Grid.SetColumn(x, 1);
                g.Children.Add(t); g.Children.Add(x);
                _timeline.Children.Add(g);
            }
        }

        // ---------------- actions ----------------
        private async void PlaySelected()
        {
            try
            {
                var i = Cur(); if (i == null) return;
                string id = i.Id;
                _play.IsEnabled = false;
                IReadOnlyList<string> clips;
                try { clips = await Task.Run(() => _store.ClipsOf(id)); } catch { clips = Array.Empty<string>(); }   // may decrypt temp copies
                if (_closed) return;
                if (clips.Count == 0) { System.Windows.MessageBox.Show(this, "No playable clips for this incident.", "Cerberus", MessageBoxButton.OK, MessageBoxImage.Information); }
                foreach (var c in clips)
                {
                    try { Process.Start(new ProcessStartInfo(c) { UseShellExecute = true }); } catch { }
                }
            }
            catch { }
            finally { if (!_closed) _play.IsEnabled = Cur() != null; }
        }

        private void DeleteSelected()
        {
            var i = Cur(); if (i == null) return;
            var r = System.Windows.MessageBox.Show(this, "Delete this incident and its recordings?", "Cerberus", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (r == MessageBoxResult.Yes) _store.Delete(i.Id);
        }

        private void DeleteAll()
        {
            var r = System.Windows.MessageBox.Show(this, "Delete ALL incidents except pinned ones?", "Cerberus", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (r == MessageBoxResult.Yes) _store.DeleteAll(false);
        }

        private void OpenFolder()
        {
            var i = Cur(); if (i == null) return;
            string f = _store.FolderOf(i.Id);
            if (!string.IsNullOrWhiteSpace(f)) Process.Start(new ProcessStartInfo(f) { UseShellExecute = true });
        }
    }
}
