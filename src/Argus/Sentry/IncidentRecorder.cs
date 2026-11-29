using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using OpenCvSharp;

namespace PresenceGuard
{
    /// <summary>
    /// Keeps a JPEG pre-roll ring buffer, and on Start writes one MJPG .avi per camera (constant frame rate, real-time
    /// resampled). All work happens on one worker thread; camera threads only enqueue.
    /// Extra (not in the contract): Detach(). Start() flushes the pre-roll synchronously (a few hundred ms).
    /// </summary>
    public sealed class IncidentRecorder : IIncidentRecorder
    {
        private sealed record Ring(DateTime Utc, byte[] Jpg);

        private sealed class ClipWriter : IDisposable
        {
            private readonly VideoWriter _w;
            private readonly Size _size;
            private readonly double _fps;
            private readonly DateTime _t0;
            private long _written;
            private Mat? _last;

            private ClipWriter(VideoWriter w, Size s, double fps, DateTime t0) { _w = w; _size = s; _fps = fps; _t0 = t0; }

            public static ClipWriter? Open(string path, double fps, Size size, DateTime t0)
            {
                try
                {
                    var w = new VideoWriter(path, FourCC.MJPG, fps, size, true);
                    if (!w.IsOpened()) { w.Dispose(); return null; }
                    return new ClipWriter(w, size, fps, t0);
                }
                catch { return null; }
            }

            public void Write(Mat m, DateTime utc)
            {
                Mat? rs = null;
                try
                {
                    var src = m;
                    if (m.Width != _size.Width || m.Height != _size.Height)
                    {
                        rs = new Mat();
                        Cv2.Resize(m, rs, _size);
                        src = rs;
                    }
                    long target = (long)Math.Round((utc - _t0).TotalSeconds * _fps);
                    if (target < _written) return;                       // arrived early: drop
                    int fill = 0, maxFill = (int)(_fps * 2);
                    if (_last != null)
                        while (_written < target && fill++ < maxFill) { _w.Write(_last); _written++; }   // gap: repeat last frame
                    _w.Write(src);
                    _written++;
                    _last?.Dispose();
                    _last = src.Clone();
                }
                finally { rs?.Dispose(); }
            }

            public void Dispose()
            {
                try { _last?.Dispose(); } catch { }
                try { _w.Release(); } catch { }
                try { _w.Dispose(); } catch { }
            }
        }

        private readonly IncidentStore _store;
        private readonly ISentryConfigStore _cfg;
        private readonly IActivityLog _log;
        private readonly object _lock = new();
        private readonly Queue<Ring>[] _ring = { new Queue<Ring>(), new Queue<Ring>() };
        private readonly double[] _ema = { 0, 0 };            // smoothed seconds between frames, per camera
        private readonly DateTime[] _lastUtc = new DateTime[2];
        private readonly ClipWriter?[] _writers = new ClipWriter?[2];
        private readonly Channel<CamFrame> _ch = Channel.CreateBounded<CamFrame>(new BoundedChannelOptions(24) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _worker;

        private ICameraHub? _hub;
        private volatile bool _rec;
        private volatile string? _id;
        private string _reason = "";
        private DateTime _startUtc;
        private List<IncidentMarker> _markers = new();
        private bool _thumbDone, _thumbRefresh, _dirty;
        private DateTime _lastFlush = DateTime.UtcNow;
        private bool _disposed;

        public bool Recording => _rec;
        public string? CurrentId => _id;
        public event Action<IncidentInfo>? Started;
        public event Action<IncidentInfo>? Ended;

        public IncidentRecorder(IncidentStore store, ISentryConfigStore cfg, IActivityLog log)
        {
            _store = store; _cfg = cfg; _log = log;
            _worker = Task.Run(() => Work(_cts.Token));
        }

        // ------------------------------------------------------------------ attach / frames
        public void Attach(ICameraHub hub)
        {
            try
            {
                Detach();
                _hub = hub;
                hub.Frame += OnFrame;
            }
            catch (Exception ex) { _log.Add(LogKind.Error, "Recorder attach failed: " + ex.Message); }
        }

        public void Detach()
        {
            try { if (_hub != null) _hub.Frame -= OnFrame; } catch { }
            _hub = null;
        }

        private void OnFrame(CamFrame f) { _ch.Writer.TryWrite(f); }

        private async Task Work(CancellationToken ct)
        {
            try
            {
                await foreach (var f in _ch.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    try { Process(f); }
                    catch (Exception ex) { _log.Add(LogKind.Warning, "Recorder frame error: " + ex.Message); }
                }
            }
            catch (OperationCanceledException) { }
        }

        private void Process(CamFrame f)
        {
            List<Action>? post = null;
            lock (_lock)
            {
                int k = (int)f.Kind;
                if (_lastUtc[k] != default)
                {
                    double dt = (f.Utc - _lastUtc[k]).TotalSeconds;
                    if (dt > 0.01 && dt < 5) _ema[k] = _ema[k] <= 0 ? dt : _ema[k] * 0.9 + dt * 0.1;
                }
                _lastUtc[k] = f.Utc;

                var c = _cfg.Current;
                if (_rec)
                {
                    if ((f.Utc - _startUtc).TotalMinutes >= c.MaxSessionMinutes) post = Rollover();
                    if (_rec)
                    {
                        WriteLive(f);
                        if (_dirty && (DateTime.UtcNow - _lastFlush).TotalSeconds >= 3) SyncMeta();
                    }
                }
                else if (c.PreRollSec > 0)
                {
                    AddRing(f, c.PreRollSec);
                }
            }
            Fire(post);
        }

        private static void Fire(List<Action>? post)
        {
            if (post == null) return;
            foreach (var a in post) { try { a(); } catch { } }
        }

        // ------------------------------------------------------------------ image helpers
        private static Mat ToBgr(CamFrame f)
        {
            int w = f.Width, h = f.Height;
            if (f.Bgr24 != null && f.Bgr24.Length >= w * h * 3)
            {
                var m = new Mat(h, w, MatType.CV_8UC3);
                Marshal.Copy(f.Bgr24, 0, m.Data, w * h * 3);
                return m;
            }
            using var g = new Mat(h, w, MatType.CV_8UC1);
            Marshal.Copy(f.Gray8, 0, g.Data, w * h);
            var bgr = new Mat();
            Cv2.CvtColor(g, bgr, ColorConversionCodes.GRAY2BGR);
            return bgr;
        }

        private static void Stamp(Mat m, DateTime utc)
        {
            string text = utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            double scale = Math.Max(0.5, m.Width / 960.0);
            var org = new Point(8, m.Height - 10);
            Cv2.PutText(m, text, org, HersheyFonts.HersheySimplex, scale, Scalar.All(0), 3, LineTypes.AntiAlias);
            Cv2.PutText(m, text, org, HersheyFonts.HersheySimplex, scale, Scalar.All(255), 1, LineTypes.AntiAlias);
        }

        private void AddRing(CamFrame f, int preRollSec)
        {
            using var m = ToBgr(f);
            Stamp(m, f.Utc);
            if (!Cv2.ImEncode(".jpg", m, out byte[] jpg, new int[] { (int)ImwriteFlags.JpegQuality, 70 })) return;
            var q = _ring[(int)f.Kind];
            q.Enqueue(new Ring(f.Utc, jpg));
            var cutoff = f.Utc.AddSeconds(-preRollSec);
            while (q.Count > 0 && (q.Peek().Utc < cutoff || q.Count > preRollSec * 30 + 10)) q.Dequeue();
        }

        private double FpsFor(int k, Ring[]? items)
        {
            double fps = _cfg.Current.Fps;
            if (items != null && items.Length >= 3)
            {
                double span = (items[^1].Utc - items[0].Utc).TotalSeconds;
                if (span > 0.2) fps = (items.Length - 1) / span;
            }
            else if (_ema[k] > 0) fps = 1.0 / _ema[k];
            return Math.Clamp(fps, 2, 30);
        }

        private string ClipPath(int k) => Path.Combine(_store.FolderOf(_id!), k == 0 ? "ir.avi" : "rgb.avi");

        private void WritePlaced(int k, Mat m, DateTime utc, double fps, DateTime t0)
        {
            var w = _writers[k];
            if (w == null)
            {
                w = ClipWriter.Open(ClipPath(k), fps, m.Size(), t0);
                if (w == null) { _log.Add(LogKind.Error, "Cannot open video writer for " + (k == 0 ? "IR" : "RGB") + " clip"); return; }
                _writers[k] = w;
            }
            w.Write(m, utc);
        }

        private void WriteLive(CamFrame f)
        {
            int k = (int)f.Kind;
            using var m = ToBgr(f);
            Stamp(m, f.Utc);
            WritePlaced(k, m, f.Utc, FpsFor(k, null), f.Utc);
            if (!_thumbDone || _thumbRefresh)
            {
                _thumbDone = true; _thumbRefresh = false;
                try
                {
                    if (Cv2.ImEncode(".jpg", m, out byte[] jpg, new int[] { (int)ImwriteFlags.JpegQuality, 85 }))
                        File.WriteAllBytes(Path.Combine(_store.FolderOf(_id!), "thumb.jpg"), jpg);
                }
                catch { }
            }
        }

        // ------------------------------------------------------------------ start / mark / stop
        public string Start(string reason)
        {
            List<Action> post = new();
            string id;
            try
            {
                lock (_lock)
                {
                    if (_rec && _id != null) return _id;
                    var info = StartLocked(string.IsNullOrWhiteSpace(reason) ? "Incident" : reason);
                    id = _id ?? "";
                    if (info != null) post.Add(() => Started?.Invoke(info));
                }
            }
            catch (Exception ex)
            {
                _log.Add(LogKind.Error, "Recorder start failed: " + ex.Message);
                return _id ?? "";
            }
            Fire(post);
            return id;
        }

        private IncidentInfo? StartLocked(string reason)
        {
            var c = _cfg.Current;
            var id = _store.NewId();
            _store.Create(id, reason, c.EncryptClips);
            _id = id; _reason = reason; _startUtc = DateTime.UtcNow;
            _markers = new List<IncidentMarker>();
            _thumbDone = false; _thumbRefresh = false; _dirty = false; _lastFlush = DateTime.UtcNow;
            _writers[0] = null; _writers[1] = null;
            _rec = true;
            _log.Add(LogKind.Info, "Recording started: " + reason + " (" + id + ")");

            for (int k = 0; k < 2; k++)
            {
                var items = _ring[k].ToArray();
                _ring[k].Clear();
                if (items.Length == 0) continue;
                double fps = FpsFor(k, items);
                foreach (var it in items)
                {
                    try
                    {
                        using var m = Cv2.ImDecode(it.Jpg, ImreadModes.Color);
                        if (m == null || m.Empty()) continue;
                        WritePlaced(k, m, it.Utc, fps, items[0].Utc);
                    }
                    catch { }
                }
            }
            return _store.Info(id);
        }

        public void Mark(string text)
        {
            lock (_lock)
            {
                if (!_rec || string.IsNullOrWhiteSpace(text)) return;
                _markers.Add(new IncidentMarker(DateTime.UtcNow, text));
                if (_markers.Count == 1) _thumbRefresh = true;     // first marker ~ first subject: refresh the thumbnail once
                _dirty = true;
            }
        }

        private void SyncMeta()
        {
            var id = _id;
            if (id == null) return;
            var copy = _markers.Select(x => new MetaMarker { Utc = x.Utc, Text = x.Text }).ToList();
            _store.Update(id, m => m.Markers = copy);
            _dirty = false; _lastFlush = DateTime.UtcNow;
        }

        private IncidentInfo? FinalizeLocked()
        {
            var id = _id;
            if (id == null) return null;
            var cams = new List<string>();
            for (int k = 0; k < 2; k++)
            {
                if (_writers[k] != null) cams.Add(k == 0 ? "ir" : "rgb");
                try { _writers[k]?.Dispose(); } catch { }
                _writers[k] = null;
            }
            var markers = _markers.Select(x => new MetaMarker { Utc = x.Utc, Text = x.Text }).ToList();
            _store.Update(id, m => { m.End = DateTime.UtcNow; m.Markers = markers; m.Cameras = cams; });
            if (_cfg.Current.EncryptClips) _store.EncryptIncident(id);
            _store.EndLive(id);
            _rec = false; _id = null; _dirty = false;
            _log.Add(LogKind.Info, "Recording finished: " + id);
            return _store.Info(id);
        }

        private List<Action> Rollover()
        {
            var post = new List<Action>();
            var reason = _reason;
            var ended = FinalizeLocked();
            if (ended != null) post.Add(() => Ended?.Invoke(ended));
            post.Add(() => { try { _store.ApplyRetention(); } catch { } });
            var started = StartLocked(reason + " (continued)");
            if (started != null) post.Add(() => Started?.Invoke(started));
            return post;
        }

        public void Stop()
        {
            IncidentInfo? info;
            try
            {
                lock (_lock)
                {
                    if (!_rec) return;
                    info = FinalizeLocked();
                }
            }
            catch (Exception ex) { _log.Add(LogKind.Error, "Recorder stop failed: " + ex.Message); return; }
            if (info != null) { try { Ended?.Invoke(info); } catch { } }
            try { _store.ApplyRetention(); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Detach();
            try { Stop(); } catch { }
            try { _cts.Cancel(); } catch { }
            try { _ch.Writer.TryComplete(); } catch { }
            try { _worker.Wait(2000); } catch { }
        }
    }
}
