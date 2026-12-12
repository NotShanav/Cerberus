using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace PresenceGuard
{
    /// <summary>
    /// Cerberus policy: when to arm, when to record, when to stand down.
    /// Disarmed -> Armed -> Alert -> Recording -> (Armed) / CameraProblem.
    /// Everything touching the camera/recorder is serialised on one background queue, so event threads never block.
    /// </summary>
    public sealed partial class SentryBrain : ISentryBrain
    {
        private static readonly DateTime None = DateTime.MinValue;

        private readonly ICameraHub _hub;
        private readonly ISubjectTracker _tracker;
        private readonly IIncidentRecorder _rec;
        private readonly IIncidentStore _store;
        private readonly IPresenceSensor _presence;
        private readonly ISentryConfigStore _cfg;
        private readonly IActivityLog _log;
        private readonly Action<SentryState, Observation?> _onVisual;

        private readonly object _gate = new();
        private readonly object _qLock = new();
        private Task _chain = Task.CompletedTask;
        private Timer? _timer;
        private int _ticking;

        private SentryState _state = SentryState.Disarmed;
        private string _status = "Disarmed";
        private bool _started, _disposed;
        private int _gen;
        private CancellationTokenSource? _armCts;
        private volatile bool _camsUp;
        private int _badTicks;

        private bool _armedManually, _sawNoOwner, _sessionLocked, _suppressUntilInput;
        private DateTime _armedUtc = None, _unlockUtc = None, _watchUntil = None, _noAutoArmUntil = None, _retryAt = None;
        private DateTime _lastOwnerSeen = None, _ownerSince = None, _lastNonOwner = None, _nonOwnerSince = None;
        private DateTime _lastHit = None, _lastTrigger = None, _lastMark = None, _lastLock = None, _camsUpUtc = None;
        private int _streak;
        private string? _lastSide, _pendingMark;
        private int _lastCount;
        private CamSource _usedSource;
        private int _usedFps;
        private Observation? _latest;

        public event Action<SentryState>? StateChanged;

        public SentryBrain(ICameraHub hub, ISubjectTracker tracker, IIncidentRecorder rec, IIncidentStore store,
                           IPresenceSensor presence, ISentryConfigStore cfg, IActivityLog log,
                           Action<SentryState, Observation?> onVisual)
        {
            _hub = hub; _tracker = tracker; _rec = rec; _store = store; _presence = presence;
            _cfg = cfg; _log = log; _onVisual = onVisual;
        }

        public SentryState State => _state;
        public string StatusText => _status;

        // ------------------------------------------------------------------ lifecycle
        public void Start()
        {
            lock (_gate)
            {
                if (_started || _disposed) return;
                _started = true;
            }
            try { SystemEvents.SessionSwitch += OnSession; } catch (Exception ex) { L(LogKind.Warning, "Session events unavailable: " + ex.Message); }
            _cfg.Changed += OnCfg;
            _tracker.Observed += OnObserved;
            _timer = new Timer(Tick, null, 1000, 1000);
            Visual();
        }

        public void Stop()
        {
            bool was;
            lock (_gate) { was = _started; _started = false; }
            if (!was) return;
            try { _timer?.Dispose(); _timer = null; } catch { }
            try { SystemEvents.SessionSwitch -= OnSession; } catch { }
            try { _cfg.Changed -= OnCfg; } catch { }
            try { _tracker.Observed -= OnObserved; } catch { }
            DisarmCore("Brain stopped", false, 0);
        }

        public void Dispose()
        {
            if (_disposed) return;
            Stop();
            _disposed = true;
        }

        // ------------------------------------------------------------------ arm / disarm
        public void Arm() => ArmCore("manual", true);

        public void Disarm() => DisarmCore("manual", true, 0);

        private void ArmCore(string why, bool manual)
        {
            int g;
            lock (_gate)
            {
                if (!_started || _disposed || _cfg.Current.Mode != ProtectMode.Sentry) return;
                if (_state == SentryState.CameraProblem) { if (manual) _retryAt = None; return; }   // manual Arm = retry now
                if (_state != SentryState.Disarmed) return;
                g = ++_gen;
                _armedManually = manual; _sawNoOwner = false; _armedUtc = DateTime.UtcNow;
                ResetRuntime();
                _armCts?.Dispose(); _armCts = new CancellationTokenSource();
                _status = "Armed - starting cameras";
            }
            L(LogKind.Info, "Sentry armed (" + why + ")");
            Go(SentryState.Armed, "Armed - starting cameras");
            Enqueue(() => StartCameras(g));
        }

        private void ResetRuntime()
        {
            _streak = 0; _lastHit = None; _lastTrigger = None; _lastMark = None; _pendingMark = null;
            _lastOwnerSeen = None; _ownerSince = None; _lastNonOwner = None; _nonOwnerSince = None;
            _lastSide = null; _lastCount = 0; _badTicks = 0; _camsUp = false; _watchUntil = _sessionLocked ? None : _watchUntil;
            _latest = null;
        }

        private void StartCameras(int g)
        {
            var c = _cfg.Current;
            bool ok = false;
            CancellationToken ct;
            try { ct = _armCts?.Token ?? CancellationToken.None; } catch { ct = CancellationToken.None; }
            try { ok = _hub.StartAsync(c.Source, Math.Clamp(c.Fps, 1, 30), ct).GetAwaiter().GetResult(); }
            catch (Exception ex) { L(LogKind.Warning, "Camera start failed: " + ex.Message); }

            if (g != _gen) { StopCameras(); return; }           // disarmed (or re-armed) while starting
            if (!ok || CamsBad(c.Source)) { EnterCameraProblem(g, "cameras unavailable"); return; }

            try { _tracker.Start(_hub); } catch (Exception ex) { L(LogKind.Warning, "Tracker start failed: " + ex.Message); }
            try { _rec.Attach(_hub); } catch (Exception ex) { L(LogKind.Warning, "Recorder attach failed: " + ex.Message); }
            _usedSource = c.Source; _usedFps = c.Fps;
            _camsUpUtc = DateTime.UtcNow; _badTicks = 0; _camsUp = true;
            RefreshArmedText();
        }

        private void StopCameras()
        {
            try { _tracker.Stop(); } catch { }
            try { _hub.Stop(); } catch { }
            _camsUp = false;
        }

        private void EnterCameraProblem(int g, string why)
        {
            lock (_gate) { if (g != _gen || _state == SentryState.Disarmed) return; _retryAt = DateTime.UtcNow.AddMinutes(5); }
            if (SafeRecording()) Enqueue(() => _rec.Stop());
            StopCameras();
            L(LogKind.Warning, "Sentry camera problem: " + why + " - retrying in 5 min");
            Go(SentryState.CameraProblem, "Camera problem - retrying in 5 min");
        }

        private void DisarmCore(string why, bool manual, int cooldownSec)
        {
            SentryState prev;
            lock (_gate)
            {
                prev = _state;
                _gen++;
                try { _armCts?.Cancel(); } catch { }
                if (manual) _suppressUntilInput = true;
                if (cooldownSec > 0) _noAutoArmUntil = DateTime.UtcNow.AddSeconds(cooldownSec);
                _watchUntil = None; _armedManually = false;
                _latest = null;
            }
            if (prev == SentryState.Disarmed && !_camsUp) { return; }
            StopCameras();                                       // synchronous: the LED must go off now
            if (prev == SentryState.Recording || SafeRecording()) Enqueue(() => _rec.Stop());
            if (prev != SentryState.Disarmed) L(LogKind.Info, "Sentry disarmed (" + why + ")");
            Go(SentryState.Disarmed, "Disarmed");
        }

        // ------------------------------------------------------------------ session + config events
        private void OnSession(object? sender, SessionSwitchEventArgs e)
        {
            try
            {
                var c = _cfg.Current;
                if (e.Reason == SessionSwitchReason.SessionLock)
                {
                    lock (_gate) { _sessionLocked = true; _watchUntil = None; }
                    Mark("Session locked", true);
                    if (c.ArmOnLock) ArmCore("session locked", false);
                }
                else if (e.Reason == SessionSwitchReason.SessionUnlock)
                {
                    lock (_gate)
                    {
                        _sessionLocked = false; _unlockUtc = DateTime.UtcNow;
                        if (_state != SentryState.Disarmed) _watchUntil = DateTime.UtcNow.AddSeconds(Math.Max(0, c.WatchAfterUnlockSec));
                    }
                    Mark("Session unlocked", true);
                    RefreshArmedText();
                }
            }
            catch (Exception ex) { L(LogKind.Error, "Session event: " + ex.Message); }
        }

        private void OnCfg()
        {
            try
            {
                var c = _cfg.Current;
                if (c.Mode != ProtectMode.Sentry) { if (_state != SentryState.Disarmed) DisarmCore("mode changed", false, 0); return; }
                if (_state == SentryState.Armed && _camsUp && (c.Source != _usedSource || c.Fps != _usedFps))
                {
                    int g;
                    lock (_gate) { g = ++_gen; _camsUp = false; _status = "Armed - restarting cameras"; }
                    Enqueue(() => { StopCameras(); StartCameras(g); });
                }
            }
            catch (Exception ex) { L(LogKind.Error, "Config change: " + ex.Message); }
        }

        // ------------------------------------------------------------------ observations (any thread, <=10 Hz)
        private void OnObserved(Observation o)
        {
            try
            {
                var st = _state;
                if (st == SentryState.Disarmed || st == SentryState.CameraProblem) return;
                var c = _cfg.Current;
                var now = DateTime.UtcNow;
                _latest = o;

                var clusters = SubjectMath.Cluster(o.Subjects);
                bool owner = false;
                SubjectCluster? firstNon = null;
                int nonCount = 0;
                foreach (var cl in clusters)
                {
                    if (cl.Owner) owner = true;
                    else { nonCount++; firstNon ??= cl; }
                }

                lock (_gate)
                {
                    if (owner)
                    {
                        if (_lastOwnerSeen == None || (now - _lastOwnerSeen).TotalSeconds > 1.5) _ownerSince = now;
                        _lastOwnerSeen = now;
                    }
                    else _sawNoOwner = true;
                    if (nonCount > 0) { _lastNonOwner = now; if (_nonOwnerSince == None) _nonOwnerSince = now; }
                }

                // ---- triggers (owner clusters never trigger)
                string? reason = null; bool strong = false; SubjectCluster? hitCl = null;
                foreach (var cl in clusters)
                {
                    if (cl.Owner) continue;
                    if (c.TriggerOnUnknownFace && cl.HasUnknownFace) { reason = "Unknown face, " + SubjectMath.Side(cl.X); strong = true; hitCl = cl; break; }
                }
                if (reason == null)
                {
                    foreach (var cl in clusters)
                    {
                        if (cl.Owner) continue;
                        string side = SubjectMath.Side(cl.X);
                        if (c.TriggerOnLookingAtScreen && cl.HasFace && cl.Looking) { reason = "Looking at screen, " + side; hitCl = cl; break; }
                        if (c.TriggerOnAnyFace && cl.HasFace) { reason = "Face, " + side; hitCl = cl; break; }
                        if (c.TriggerOnMotion && cl.HasMotion) { reason = "Motion, " + side; hitCl = cl; break; }
                    }
                }
                // Global motion level: ignored while the owner is in view (it would be mostly the owner's own movement).
                if (reason == null && c.TriggerOnMotion && !owner && o.MotionLevel >= c.MotionThreshold)
                    reason = "Motion";

                if (reason != null) OnHit(reason, strong, 0.4);

                // ---- notable changes while recording -> timeline marks
                if (_state == SentryState.Recording && firstNon != null)
                {
                    string side = SubjectMath.Side((hitCl ?? firstNon).X);
                    if (_lastSide == null) _lastSide = side;
                    else if (side != _lastSide && Mark("Moved to " + side, false)) _lastSide = side;
                    if (nonCount != _lastCount)
                    {
                        if (_lastCount > 0 && Mark(nonCount + (nonCount == 1 ? " person" : " people") + " in view", false)) _lastCount = nonCount;
                        else if (_lastCount == 0) _lastCount = nonCount;
                    }
                }
                Visual();
            }
            catch (Exception ex) { L(LogKind.Error, "Observation: " + ex.Message); }
        }

        private void OnHit(string reason, bool strong, double windowSec)
        {
            bool toAlert = false, toRecord = false;
            var now = DateTime.UtcNow;
            lock (_gate)
            {
                _lastTrigger = now;
                _streak = (_lastHit != None && (now - _lastHit).TotalSeconds <= windowSec) ? _streak + 1 : 1;
                _lastHit = now;
                if (_state == SentryState.Armed) toAlert = true;
                if ((_state == SentryState.Armed || _state == SentryState.Alert) && (strong || _streak >= 2)) toRecord = true;
            }
            if (toAlert) Go(SentryState.Alert, "Alert: " + reason, SentryState.Armed);
            if (toRecord)
            {
                string r = reason;
                if (Go(SentryState.Recording, "Recording: " + Lower(r), SentryState.Armed, SentryState.Alert))
                {
                    lock (_gate) { _lastSide = null; _lastCount = 0; _lastMark = now; }
                    L(LogKind.Warning, "Sentry recording started: " + r);
                    Enqueue(() => { try { _rec.Start(r); } catch (Exception ex) { L(LogKind.Error, "Recorder start: " + ex.Message); } });
                }
            }
            else if (_state == SentryState.Recording)
            {
                lock (_gate) _status = "Recording: " + Lower(reason);
                if (!SafeRecording()) { string r = reason; Enqueue(() => { try { _rec.Start(r); } catch { } }); }   // recorder hit its max length
            }
        }

        // ------------------------------------------------------------------ 1 Hz housekeeping
        private void Tick(object? _)
        {
            if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
            try { TickCore(); }
            catch (Exception ex) { L(LogKind.Error, "Brain tick: " + ex.Message); }
            finally { Interlocked.Exchange(ref _ticking, 0); }
        }

        private void TickCore()
        {
            if (!_started) return;
            var c = _cfg.Current;
            var now = DateTime.UtcNow;
            double idle = Native.IdleSeconds();
            if (idle < 2) _suppressUntilInput = false;

            var st = _state;
            if (c.Mode != ProtectMode.Sentry) { if (st != SentryState.Disarmed) DisarmCore("mode changed", false, 0); return; }

            if (st == SentryState.Disarmed)
            {
                if (c.AutoArmWhenAway && !PictureHeld && !_suppressUntilInput && now >= _noAutoArmUntil && idle >= c.AwayAfterSec && !PresenceHere())
                    ArmCore("away", false);
                return;
            }

            if (_nonOwnerSince != None && (now - _lastNonOwner).TotalSeconds > 2.5) _nonOwnerSince = None;

            if (st == SentryState.CameraProblem)
            {
                if (WatchOver(now)) { DisarmCore("watch window over", false, 0); return; }
                if (now >= _retryAt)
                {
                    int g; lock (_gate) { g = ++_gen; _armCts?.Dispose(); _armCts = new CancellationTokenSource(); _armedUtc = now; }
                    Go(SentryState.Armed, "Armed - retrying cameras");
                    Enqueue(() => StartCameras(g));
                }
                return;
            }

            // ---- camera health (after a short settle time)
            if (_camsUp && (now - _camsUpUtc).TotalSeconds > 8)
            {
                if (CamsBad(c.Source)) { if (++_badTicks >= 3) { int g = _gen; EnterCameraProblem(g, "camera lost"); return; } }
                else _badTicks = 0;
            }

            // ---- keyboard / mouse while the owner is not verified
            if (c.TriggerOnInputWhileAway && idle < 1.5 && _camsUp
                && (now - _lastOwnerSeen).TotalSeconds > 10 && (now - _unlockUtc).TotalSeconds > 4)
            {
                Mark("Input while away", false);
                OnHit("Input while away", false, 1.3);
            }

            TryPictureProbe(now, idle);

            st = _state;
            if (st == SentryState.Alert)
            {
                if ((now - _lastTrigger).TotalSeconds > 1.2) { _streak = 0; Go(SentryState.Armed, "Armed - watching", SentryState.Alert); }
            }
            else if (st == SentryState.Recording)
            {
                FlushPendingMark(now);
                if ((now - _lastTrigger).TotalSeconds >= Math.Max(1, c.PostRollSec))
                {
                    if (Go(SentryState.Armed, "Armed - watching", SentryState.Recording))
                    {
                        _streak = 0;
                        Enqueue(() => { try { _rec.Stop(); } catch (Exception ex) { L(LogKind.Error, "Recorder stop: " + ex.Message); } });
                    }
                }
                else if (c.LockOnIntruder && _nonOwnerSince != None
                         && (now - _lastOwnerSeen).TotalSeconds > 3
                         && (now - _nonOwnerSince).TotalSeconds >= Math.Max(1, c.LockAfterIntruderSec)
                         && (now - _lastLock).TotalSeconds > 30)
                {
                    _lastLock = now;
                    Mark("Locking the PC (non-owner present)", false);
                    L(LogKind.Lock, "Sentry: locking - non-owner present for " + c.LockAfterIntruderSec + " s");
                    Native.Lock();
                }
            }

            // ---- stand-down rules (only while idle in Armed)
            if (_state == SentryState.Armed)
            {
                bool quiet = (now - _lastNonOwner).TotalSeconds > 5 && (now - _lastTrigger).TotalSeconds > 5;
                if (WatchOver(now) && quiet) { DisarmCore("watch window over", false, 0); return; }
                bool ownerBack = FaceDisarmAllowed && !_sessionLocked && _watchUntil == None && _ownerSince != None
                                 && (now - _ownerSince).TotalSeconds >= 3 && (now - _lastOwnerSeen).TotalSeconds < 2
                                 && (!_armedManually || _sawNoOwner) && (now - _armedUtc).TotalSeconds > 5;
                if (ownerBack && quiet) { DisarmCore("owner verified", false, 180); return; }
            }
        }

        private bool WatchOver(DateTime now) => _watchUntil != None && now >= _watchUntil;

        private bool PresenceHere()
        {
            try { return _presence.Available && _presence.Current.State == PresenceState.Present; }
            catch { return false; }
        }

        private bool CamsBad(CamSource s)
        {
            try
            {
                bool ir = _hub.Health(CamKind.Ir) == CamHealth.Ok, rgb = _hub.Health(CamKind.Rgb) == CamHealth.Ok;
                return s switch { CamSource.IrOnly => !ir, CamSource.RgbOnly => !rgb, _ => !ir && !rgb };
            }
            catch { return true; }
        }

        // ------------------------------------------------------------------ helpers
        private bool Mark(string text, bool queueIfLimited)
        {
            if (!SafeRecording() && _state != SentryState.Recording) return false;
            var now = DateTime.UtcNow;
            lock (_gate)
            {
                if ((now - _lastMark).TotalSeconds < 3)
                {
                    if (queueIfLimited) _pendingMark = text;
                    return false;
                }
                _lastMark = now; _pendingMark = null;
            }
            Enqueue(() => { try { _rec.Mark(text); } catch { } });
            return true;
        }

        private void FlushPendingMark(DateTime now)
        {
            string? p;
            lock (_gate)
            {
                p = _pendingMark;
                if (p == null || (now - _lastMark).TotalSeconds < 3) return;
                _pendingMark = null; _lastMark = now;
            }
            Enqueue(() => { try { _rec.Mark(p); } catch { } });
        }

        private bool SafeRecording() { try { return _rec.Recording; } catch { return false; } }

        private void RefreshArmedText()
        {
            lock (_gate)
            {
                if (_state != SentryState.Armed) return;
                _status = _watchUntil != None && DateTime.UtcNow < _watchUntil ? "Armed - watching for onlookers" : "Armed - watching";
            }
        }

        private bool Go(SentryState to, string text, params SentryState[] from)
        {
            SentryState old;
            lock (_gate)
            {
                old = _state;
                if (from.Length > 0 && Array.IndexOf(from, old) < 0) return false;
                _state = to; _status = text;
            }
            if (old != to) { try { StateChanged?.Invoke(to); } catch { } }
            Visual();
            return true;
        }

        private void Visual()
        {
            try
            {
                var s = _state;
                _onVisual(s, s == SentryState.Disarmed || s == SentryState.CameraProblem ? null : _latest);
            }
            catch (Exception ex) { L(LogKind.Error, "Visual: " + ex.Message); }
        }

        private void Enqueue(Action a)
        {
            lock (_qLock)
            {
                _chain = _chain.ContinueWith(_ =>
                {
                    try { a(); } catch (Exception ex) { L(LogKind.Error, "Brain task: " + ex.Message); }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }

        private static string Lower(string s) => s.Length > 1 ? char.ToLowerInvariant(s[0]) + s.Substring(1) : s;

        private void L(LogKind k, string m) { try { _log.Add(k, m); } catch { } }
    }
}
