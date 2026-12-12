using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace PresenceGuard
{
    public enum PicOutcome { Passed, Failed, LockedOut, Unavailable }

    public readonly record struct PicCheckResult(PicOutcome Outcome, float Score, string Detail)
    {
        public bool Passed => Outcome == PicOutcome.Passed;
    }

    /// <summary>
    /// Everything around <see cref="PicAuth"/> that guard, sentry and UI share: the effective method,
    /// the RGB burst capture, camera ownership (one check at a time, windows can hold checks off)
    /// and the lockout after repeated failures. Never shows a preview.
    /// </summary>
    public sealed class PicService : IDisposable
    {
        public const int MaxFailures = 5;
        public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(2);
        public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(2);

        private const int TargetFrames = 30, MinFrames = 12, BurstMs = 2000, MaxWaitMs = 4500;
        private const int WarmupMs = 500;          // let auto exposure settle on a freshly opened camera
        private const int CaptureFps = 15;

        private readonly IIrCamera _ir;
        private readonly Func<AuthMethod> _method;
        private readonly IActivityLog _log;
        private readonly object _g = new();
        private readonly SemaphoreSlim _one = new(1, 1);
        private readonly List<DateTime> _fails = new();
        private DateTime _lockedUntil = DateTime.MinValue;
        private CancellationTokenSource? _current;
        private int _holds;
        private volatile bool _disposed;

        public PicAuth Auth { get; }

        public PicService(PicAuth auth, IIrCamera ir, Func<AuthMethod> method, IActivityLog log)
        {
            Auth = auth; _ir = ir; _method = method; _log = log;
            try { SystemEvents.SessionSwitch += OnSession; } catch { }
        }

        /// <summary>The configured method, but Face while no picture is enrolled (choosing Pic can't switch protection off).</summary>
        public AuthMethod Effective
        {
            get
            {
                try
                {
                    var m = _method();
                    return m != AuthMethod.Face && Auth.HasEnrollment ? m : AuthMethod.Face;
                }
                catch { return AuthMethod.Face; }
            }
        }

        public bool Active => Effective != AuthMethod.Face;
        public bool Held => Volatile.Read(ref _holds) > 0;
        public bool LockedOut { get { lock (_g) return DateTime.UtcNow < _lockedUntil; } }

        public void ResetFailures()
        {
            lock (_g) { _fails.Clear(); _lockedUntil = DateTime.MinValue; }
        }

        /// <summary>Holds automatic picture checks off (and cancels a running one) until disposed.</summary>
        public IDisposable Hold()
        {
            Interlocked.Increment(ref _holds);
            // CancelAfter(0): cancel on a pool thread, so no continuation runs on the caller's (UI) thread
            lock (_g) _current?.CancelAfter(0);
            return new Release(this);
        }

        private sealed class Release : IDisposable
        {
            private PicService? _s;
            public Release(PicService s) { _s = s; }
            public void Dispose()
            {
                var s = Interlocked.Exchange(ref _s, null);
                if (s != null) Interlocked.Decrement(ref s._holds);
            }
        }

        /// <summary>A private camera hub. Only ever started with RgbOnly, so it never touches the IR gate.</summary>
        public ICameraHub CreateCamera() => new CameraHub(_ir, null, _log);

        /// <summary>
        /// One verification attempt, entirely off the calling thread. Pass the sentry's hub as <paramref name="shared"/>
        /// so its RGB stream is reused instead of opening the camera twice. Never throws.
        /// </summary>
        public Task<PicCheckResult> CheckAsync(ICameraHub? shared, CancellationToken ct) => Task.Run(() => CheckCoreAsync(shared, ct));

        private async Task<PicCheckResult> CheckCoreAsync(ICameraHub? shared, CancellationToken ct)
        {
            var busy = new PicCheckResult(PicOutcome.Unavailable, 0f, "Picture camera busy");
            if (_disposed || Held) return busy;
            if (LockedOut) return new PicCheckResult(PicOutcome.LockedOut, 0f, "picture locked out after failed attempts");
            if (!await _one.WaitAsync(0).ConfigureAwait(false)) return busy;

            CancellationTokenSource? link = null;
            try
            {
                link = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lock (_g) _current = link;
                if (Held) return busy;

                var frames = await CaptureAsync(shared, link.Token).ConfigureAwait(false);
                link.Token.ThrowIfCancellationRequested();
                if (frames.Count == 0) return new PicCheckResult(PicOutcome.Unavailable, 0f, "RGB camera unavailable");

                var r = Auth.Evaluate(frames);
                link.Token.ThrowIfCancellationRequested();
                if (r.Matched)
                {
                    ResetFailures();
                    _log.Add(LogKind.CheckOk, "Picture matched: " + r.Detail);
                    return new PicCheckResult(PicOutcome.Passed, r.Score, r.Detail);
                }
                _log.Add(LogKind.Info, "Picture not matched: " + r.Detail);
                RecordFailure();
                return new PicCheckResult(PicOutcome.Failed, r.Score, "picture not matched");
            }
            catch (OperationCanceledException) { return new PicCheckResult(PicOutcome.Unavailable, 0f, "Picture check cancelled"); }
            catch (Exception ex)
            {
                _log.Add(LogKind.Warning, "Picture check failed: " + ex.Message);
                return new PicCheckResult(PicOutcome.Unavailable, 0f, "Picture check error");
            }
            finally
            {
                lock (_g) _current = null;
                link?.Dispose();
                _one.Release();
            }
        }

        private void RecordFailure()
        {
            bool locked = false;
            lock (_g)
            {
                var now = DateTime.UtcNow;
                _fails.RemoveAll(t => now - t > FailureWindow);
                _fails.Add(now);
                if (_fails.Count >= MaxFailures) { _lockedUntil = now + Cooldown; _fails.Clear(); locked = true; }
            }
            if (locked) _log.Add(LogKind.Warning, $"Picture unlock paused for {Cooldown.TotalMinutes:0} min after {MaxFailures} failed attempts");
        }

        private async Task<List<CamFrame>> CaptureAsync(ICameraHub? shared, CancellationToken ct)
        {
            if (shared != null && shared.Running && shared.Health(CamKind.Rgb) != CamHealth.Off)
                return await CollectAsync(shared, 0, ct).ConfigureAwait(false);

            using var own = CreateCamera();   // Dispose() closes the device (LED off)
            if (!await own.StartAsync(CamSource.RgbOnly, CaptureFps, ct).ConfigureAwait(false)) return new List<CamFrame>();
            return await CollectAsync(own, WarmupMs, ct).ConfigureAwait(false);
        }

        /// <summary>Collects a short burst of RGB frames (about 2 s, at most 30) from a running hub.</summary>
        public static async Task<List<CamFrame>> CollectAsync(ICameraHub hub, int warmupMs, CancellationToken ct)
        {
            var list = new List<CamFrame>();
            var sync = new object();
            long start = Environment.TickCount64, first = -1;

            void OnFrame(CamFrame f)   // camera thread: only store
            {
                if (f.Kind != CamKind.Rgb) return;
                long now = Environment.TickCount64;
                if (now - start < warmupMs) return;
                lock (sync)
                {
                    if (list.Count >= TargetFrames) return;
                    if (first < 0) first = now;
                    list.Add(f);
                }
            }

            hub.Frame += OnFrame;
            try
            {
                while (true)
                {
                    await Task.Delay(50, ct).ConfigureAwait(false);
                    long now = Environment.TickCount64;
                    lock (sync)
                    {
                        if (list.Count >= TargetFrames) break;
                        if (first >= 0 && now - first >= BurstMs && list.Count >= MinFrames) break;
                    }
                    if (now - start >= warmupMs + MaxWaitMs) break;
                }
            }
            finally { hub.Frame -= OnFrame; }
            lock (sync) return new List<CamFrame>(list);
        }

        // A Windows sign-in is a stronger proof than the picture: clear the lockout.
        private void OnSession(object? sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock) ResetFailures();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { SystemEvents.SessionSwitch -= OnSession; } catch { }
            lock (_g) _current?.CancelAfter(0);
        }
    }
}
