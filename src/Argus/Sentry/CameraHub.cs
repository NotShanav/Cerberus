using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace PresenceGuard
{
    /// <summary>
    /// Opens the IR and/or RGB camera independently, throttles frames, restarts stalled cameras (watchdog + backoff)
    /// and re-opens them after resume/unlock. Frame handlers must be fast (enqueue, do not process inline).
    /// </summary>
    public sealed class CameraHub : ICameraHub
    {
        private static readonly int[] BackoffMs = { 1000, 2000, 4000, 8000, 15000, 30000 };
        private static readonly Regex IrName = new(@"\bIR\b|infrared|windows hello", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly IIrCamera _ir;
        private readonly ISentryConfigStore? _cfg;
        private readonly IActivityLog _log;
        private readonly object _gate = new();
        private readonly CamHealth[] _health = new CamHealth[2];
        private readonly bool[] _found = new bool[2];
        private readonly long[] _lockedFrames = new long[2];

        private CancellationTokenSource? _master;
        private List<Runner> _runners = new();
        private Timer? _watchdog;
        private volatile bool _running;
        private volatile bool _suspended;
        private volatile bool _locked;
        private bool _subscribed;
        private int _fps = 8;
        private long _lockStartTicks;

        public event Action<CamFrame>? Frame;
        public bool Running => _running;

        public CameraHub(IIrCamera ir, ISentryConfigStore? cfg, IActivityLog log)
        { _ir = ir; _cfg = cfg; _log = log; }

        public bool Available(CamKind kind) => _found[(int)kind];
        public CamHealth Health(CamKind kind) => _health[(int)kind];
        private void SetHealth(CamKind k, CamHealth h) { _health[(int)k] = h; }

        // ------------------------------------------------------------------ start / stop
        public async Task<bool> StartAsync(CamSource source, int fps, CancellationToken ct)
        {
            try
            {
                Stop();
                _fps = Math.Clamp(fps <= 0 ? (_cfg?.Current.Fps ?? 8) : fps, 1, 30);
                var master = new CancellationTokenSource();
                var list = new List<Runner>();
                if (source == CamSource.IrOnly || source == CamSource.Both) list.Add(new IrRunner(this, _fps));
                if (source == CamSource.RgbOnly || source == CamSource.Both) list.Add(new RgbRunner(this, _fps));
                lock (_gate)
                {
                    _master = master; _runners = list; _running = true; _suspended = false;
                    if (!_subscribed)
                    {
                        try
                        {
                            SystemEvents.SessionSwitch += OnSession;
                            SystemEvents.PowerModeChanged += OnPower;
                            _subscribed = true;
                        }
                        catch { }
                    }
                }
                foreach (var r in list) { var rr = r; rr.Loop = Task.Run(() => rr.RunAsync(master.Token)); }
                _watchdog = new Timer(_ => WatchdogTick(), null, 1000, 1000);

                var all = Task.WhenAll(list.Select(r => r.Opened.Task));
                try { await Task.WhenAny(all, Task.Delay(8000, ct)).ConfigureAwait(false); } catch { }
                return list.Any(r => r.Opened.Task.IsCompletedSuccessfully && r.Opened.Task.Result);
            }
            catch (Exception ex)
            {
                _log.Add(LogKind.Error, "CameraHub start failed: " + ex.Message);
                return false;
            }
        }

        public void Stop()
        {
            CancellationTokenSource? master; List<Runner> runners; Timer? wd;
            lock (_gate)
            {
                master = _master; runners = _runners; wd = _watchdog;
                _master = null; _runners = new List<Runner>(); _watchdog = null; _running = false;
                if (_subscribed)
                {
                    try { SystemEvents.SessionSwitch -= OnSession; SystemEvents.PowerModeChanged -= OnPower; } catch { }
                    _subscribed = false;
                }
            }
            try { wd?.Dispose(); } catch { }
            if (master == null) return;
            try { master.Cancel(); } catch { }
            try { Task.WaitAll(runners.Where(r => r.Loop != null).Select(r => r.Loop!).ToArray(), 5000); } catch { }
            try { master.Dispose(); } catch { }
            _health[0] = CamHealth.Off; _health[1] = CamHealth.Off;
        }

        public void Dispose() { Stop(); }

        // ------------------------------------------------------------------ frames
        private void Emit(CamFrame f)
        {
            if (_locked) Interlocked.Increment(ref _lockedFrames[(int)f.Kind]);
            var h = Frame;
            if (h == null) return;
            foreach (var d in h.GetInvocationList())
            {
                try { ((Action<CamFrame>)d)(f); } catch { }
            }
        }

        // ------------------------------------------------------------------ watchdog + system events
        private void WatchdogTick()
        {
            try
            {
                if (_suspended) return;
                long now = Environment.TickCount64;
                List<Runner> rs; lock (_gate) rs = _runners;
                foreach (var r in rs)
                    if (r.Attempting && now - r.LastFrame > 5000)
                    {
                        _log.Add(LogKind.Warning, r.Kind + " camera: no frames for 5 s, restarting");
                        r.Kick(false);
                    }
            }
            catch { }
        }

        private void KickAll(bool fast)
        {
            List<Runner> rs; lock (_gate) rs = _runners;
            foreach (var r in rs) r.Kick(fast);
        }

        private void OnSession(object? s, SessionSwitchEventArgs e)
        {
            try
            {
                switch (e.Reason)
                {
                    case SessionSwitchReason.SessionLock:
                        _lockedFrames[0] = 0; _lockedFrames[1] = 0;
                        _lockStartTicks = Environment.TickCount64;
                        _locked = true;
                        _ = Task.Delay(10000).ContinueWith(_ =>
                        {
                            if (_locked) _log.Add(LogKind.Info, $"Lock probe: 10 s after lock, frames IR={Interlocked.Read(ref _lockedFrames[0])} RGB={Interlocked.Read(ref _lockedFrames[1])}");
                        });
                        break;
                    case SessionSwitchReason.SessionUnlock:
                        if (_locked)
                        {
                            _locked = false;
                            long secs = (Environment.TickCount64 - _lockStartTicks) / 1000;
                            _log.Add(LogKind.Info, $"Lock probe: locked {secs} s, frames received while locked IR={Interlocked.Read(ref _lockedFrames[0])} RGB={Interlocked.Read(ref _lockedFrames[1])}");
                        }
                        _log.Add(LogKind.Info, "Session unlocked: re-opening cameras");
                        KickAll(true);
                        break;
                    case SessionSwitchReason.ConsoleConnect:
                    case SessionSwitchReason.RemoteConnect:
                        KickAll(true);
                        break;
                }
            }
            catch { }
        }

        private void OnPower(object? s, PowerModeChangedEventArgs e)
        {
            try
            {
                if (e.Mode == PowerModes.Suspend)
                {
                    _suspended = true;
                    KickAll(true);          // closes devices before sleep
                }
                else if (e.Mode == PowerModes.Resume)
                {
                    _suspended = false;
                    _log.Add(LogKind.Info, "Resumed from sleep: re-opening cameras");
                    _ = Task.Delay(3000).ContinueWith(_ =>
                    {
                        List<Runner> rs; lock (_gate) rs = _runners;
                        foreach (var r in rs) if (_health[(int)r.Kind] != CamHealth.Ok) r.Kick(true);
                    });
                }
            }
            catch { }
        }

        // ------------------------------------------------------------------ runners
        private abstract class Runner
        {
            protected readonly CameraHub H;
            public readonly CamKind Kind;
            public readonly TaskCompletionSource<bool> Opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Task? Loop;
            private readonly long _minTicks;
            private long _nextEmit;
            private long _lastFrame = Environment.TickCount64;
            private CancellationTokenSource? _attempt;
            private bool _fast;
            private readonly object _g = new();

            protected Runner(CameraHub h, CamKind k, int fps)
            { H = h; Kind = k; _minTicks = Stopwatch.Frequency / Math.Max(1, fps); }

            public long LastFrame => Volatile.Read(ref _lastFrame);
            public bool Attempting { get { lock (_g) return _attempt != null; } }
            protected void Alive() { Volatile.Write(ref _lastFrame, Environment.TickCount64); }

            /// <summary>True when a frame may be emitted now (average rate = fps).</summary>
            protected bool Due()
            {
                long now = Stopwatch.GetTimestamp();
                long next = Volatile.Read(ref _nextEmit);
                if (now < next) return false;
                next += _minTicks;
                if (next < now - _minTicks) next = now;   // we fell behind: do not burst
                Volatile.Write(ref _nextEmit, next);
                return true;
            }

            public void Kick(bool fast)
            {
                CancellationTokenSource? c;
                lock (_g) { c = _attempt; _fast = fast; }
                try { c?.Cancel(); } catch { }
            }

            protected abstract Task<int> Attempt(CancellationToken ct);

            public async Task RunAsync(CancellationToken master)
            {
                int bi = 0;
                try
                {
                    while (!master.IsCancellationRequested)
                    {
                        if (H._suspended)
                        {
                            H.SetHealth(Kind, CamHealth.Off);
                            try { await Task.Delay(500, master).ConfigureAwait(false); } catch { }
                            continue;
                        }
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(master);
                        lock (_g) { _attempt = cts; _fast = false; }
                        Alive();
                        long t0 = Environment.TickCount64;
                        int got = 0;
                        try { got = await Attempt(cts.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { }
                        catch (Exception ex)
                        {
                            H.SetHealth(Kind, CamHealth.Error);
                            H._log.Add(LogKind.Warning, Kind + " camera error: " + ex.Message);
                        }
                        bool fast;
                        lock (_g) { _attempt = null; fast = _fast; }
                        if (master.IsCancellationRequested) break;
                        if (H._suspended) continue;
                        if (got > 0 && Environment.TickCount64 - t0 > 10000) bi = 0;
                        if (got > 0 && H._health[(int)Kind] == CamHealth.Ok && !fast) H.SetHealth(Kind, CamHealth.Error);
                        int delay;
                        if (fast) { delay = 1500; bi = 0; }
                        else delay = BackoffMs[Math.Min(bi++, BackoffMs.Length - 1)];
                        try { await Task.Delay(delay, master).ConfigureAwait(false); } catch { }
                    }
                }
                finally { H.SetHealth(Kind, CamHealth.Off); }
            }
        }

        // ---------------- IR ----------------
        private sealed class IrRunner : Runner
        {
            public IrRunner(CameraHub h, int fps) : base(h, CamKind.Ir, fps) { }

            private static float SampleMean(byte[] g)
            {
                long sum = 0; int n = 0;
                for (int i = 0; i < g.Length; i += 7) { sum += g[i]; n++; }
                return n == 0 ? 0 : (float)sum / n;
            }

            protected override async Task<int> Attempt(CancellationToken ct)
            {
                int got = 0;
                var win = new float[8]; int wi = 0, wn = 0;
                try
                {
                    await foreach (var f in H._ir.StreamAsync(ct).WithCancellation(ct).ConfigureAwait(false))
                    {
                        got++; Alive();
                        if (got == 1)
                        {
                            H._found[0] = true;
                            H.SetHealth(CamKind.Ir, CamHealth.Ok);
                            Opened.TrySetResult(true);
                        }
                        float mean = SampleMean(f.Gray8);
                        win[wi] = mean; wi = (wi + 1) % 8; if (wn < 8) wn++;
                        float max = 0; for (int i = 0; i < wn; i++) if (win[i] > max) max = win[i];
                        if (mean < 0.6f * max) continue;          // IR emitter-off frame
                        if (!Due()) continue;
                        H.Emit(new CamFrame(CamKind.Ir, f.Width, f.Height, f.Gray8, null, f.Utc));
                    }
                }
                catch (OperationCanceledException) { }

                if (got == 0 && !ct.IsCancellationRequested)
                {
                    // The stream ended without a frame: probe once to learn why.
                    var r = await H._ir.CaptureBurstAsync(1, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                    switch (r.Status)
                    {
                        case IrCameraStatus.NotFound: H._found[0] = false; H.SetHealth(CamKind.Ir, CamHealth.NotFound); break;
                        case IrCameraStatus.AccessDenied: H.SetHealth(CamKind.Ir, CamHealth.AccessDenied); break;
                        case IrCameraStatus.Busy: H.SetHealth(CamKind.Ir, CamHealth.Busy); break;
                        default: H.SetHealth(CamKind.Ir, CamHealth.Error); break;
                    }
                    Opened.TrySetResult(false);
                }
                return got;
            }
        }

        // ---------------- RGB ----------------
        private sealed class RgbRunner : Runner
        {
            private int _busy;
            private int _got;

            public RgbRunner(CameraHub h, int fps) : base(h, CamKind.Rgb, fps) { }

            private static CamHealth Map(Exception ex)
            {
                if (ex is UnauthorizedAccessException) return CamHealth.AccessDenied;
                uint hr = (uint)ex.HResult;
                if (hr == 0x80070020 || hr == 0xC00D3704 || hr == 0xC00D3EA3 || hr == 0x800700AA
                    || ex.Message.Contains("in use", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("exclusive", StringComparison.OrdinalIgnoreCase)) return CamHealth.Busy;
                return CamHealth.Error;
            }

            protected override async Task<int> Attempt(CancellationToken ct)
            {
                _got = 0;
                MediaCapture? cap = null;
                MediaFrameReader? reader = null;
                Windows.Foundation.TypedEventHandler<MediaFrameReader, MediaFrameArrivedEventArgs>? handler = null;
                try
                {
                    var groups = await MediaFrameSourceGroup.FindAllAsync();
                    MediaFrameSourceGroup? grp = null; MediaFrameSourceInfo? info = null;
                    foreach (var g in groups)
                    {
                        if (IrName.IsMatch(g.DisplayName ?? "")) continue;
                        var i = g.SourceInfos.FirstOrDefault(x => x.SourceKind == MediaFrameSourceKind.Color
                                                                  && !IrName.IsMatch(x.DeviceInformation?.Name ?? ""));
                        if (i != null) { grp = g; info = i; break; }
                    }
                    if (grp == null || info == null)
                    {
                        H._found[1] = false;
                        H.SetHealth(CamKind.Rgb, CamHealth.NotFound);
                        Opened.TrySetResult(false);
                        return 0;
                    }
                    H._found[1] = true;

                    cap = new MediaCapture();
                    await cap.InitializeAsync(new MediaCaptureInitializationSettings
                    {
                        SourceGroup = grp,
                        SharingMode = MediaCaptureSharingMode.SharedReadOnly,
                        MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                        StreamingCaptureMode = StreamingCaptureMode.Video
                    });
                    if (!cap.FrameSources.TryGetValue(info.Id, out var src))
                    {
                        H.SetHealth(CamKind.Rgb, CamHealth.Error);
                        Opened.TrySetResult(false);
                        return 0;
                    }

                    // Prefer a modest resolution (~640 wide) to keep CPU low.
                    try
                    {
                        var best = src.SupportedFormats
                            .Where(x => x.VideoFormat.Width >= 320 && x.VideoFormat.Width <= 1280)
                            .OrderBy(x => Math.Abs((int)x.VideoFormat.Width - 640))
                            .FirstOrDefault();
                        if (best != null) await src.SetFormatAsync(best);
                    }
                    catch { }

                    try { reader = await cap.CreateFrameReaderAsync(src, MediaEncodingSubtypes.Bgra8); }
                    catch { reader = await cap.CreateFrameReaderAsync(src); }
                    reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
                    handler = (r, _) => OnArrived(r);
                    reader.FrameArrived += handler;
                    var st = await reader.StartAsync();
                    if (st != MediaFrameReaderStartStatus.Success)
                    {
                        H.SetHealth(CamKind.Rgb, st == MediaFrameReaderStartStatus.DeviceNotAvailable
                                                  || st == MediaFrameReaderStartStatus.ExclusiveControlNotAvailable
                                                  ? CamHealth.Busy : CamHealth.Error);
                        Opened.TrySetResult(false);
                        return 0;
                    }
                    Alive();
                    Opened.TrySetResult(true);
                    try { await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    return _got;
                }
                catch (OperationCanceledException) { return _got; }
                catch (Exception ex)
                {
                    H.SetHealth(CamKind.Rgb, Map(ex));
                    Opened.TrySetResult(false);
                    return _got;
                }
                finally
                {
                    // Always close the device so the camera LED goes off.
                    try { if (reader != null && handler != null) reader.FrameArrived -= handler; } catch { }
                    try { if (reader != null) await reader.StopAsync(); } catch { }
                    try { reader?.Dispose(); } catch { }
                    try { cap?.Dispose(); } catch { }
                }
            }

            private void OnArrived(MediaFrameReader r)
            {
                if (Interlocked.Exchange(ref _busy, 1) == 1) return;
                try
                {
                    using var fr = r.TryAcquireLatestFrame();
                    var bmp = fr?.VideoMediaFrame?.SoftwareBitmap;
                    if (bmp == null) return;
                    try
                    {
                        Alive();
                        if (++_got == 1) H.SetHealth(CamKind.Rgb, CamHealth.Ok);
                        if (!Due()) return;
                        var f = ConvertBgra(bmp);
                        if (f != null) H.Emit(f);
                    }
                    finally { bmp.Dispose(); }
                }
                catch { }
                finally { Volatile.Write(ref _busy, 0); }
            }

            private static CamFrame? ConvertBgra(SoftwareBitmap bmp)
            {
                SoftwareBitmap? tmp = null;
                try
                {
                    var b = bmp;
                    if (bmp.BitmapPixelFormat != BitmapPixelFormat.Bgra8)
                    {
                        tmp = SoftwareBitmap.Convert(bmp, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
                        b = tmp;
                    }
                    int w = b.PixelWidth, h = b.PixelHeight;
                    if (w <= 0 || h <= 0) return null;
                    int stride;
                    using (var lk = b.LockBuffer(BitmapBufferAccessMode.Read))
                        stride = lk.GetPlaneDescription(0).Stride;
                    var raw = new byte[stride * h];
                    b.CopyToBuffer(raw.AsBuffer());
                    var gray = new byte[w * h];
                    var bgr = new byte[w * h * 3];
                    for (int y = 0; y < h; y++)
                    {
                        int ri = y * stride, k = y * w;
                        for (int x = 0; x < w; x++, ri += 4, k++)
                        {
                            byte B = raw[ri], G = raw[ri + 1], R = raw[ri + 2];
                            int o = k * 3;
                            bgr[o] = B; bgr[o + 1] = G; bgr[o + 2] = R;
                            gray[k] = (byte)((114 * B + 587 * G + 299 * R) / 1000);
                        }
                    }
                    return new CamFrame(CamKind.Rgb, w, h, gray, bgr, DateTime.UtcNow);
                }
                catch { return null; }
                finally { try { tmp?.Dispose(); } catch { } }
            }
        }
    }
}
