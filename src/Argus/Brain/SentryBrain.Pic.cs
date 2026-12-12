using System;
using System.Threading;
using System.Threading.Tasks;

namespace PresenceGuard
{
    // A matching picture = "the owner is back": disarm, with the same cooldown as a recognised face.
    public sealed partial class SentryBrain
    {
        private const double PictureProbeGapSec = 6;

        private PicService? _picture;
        private int _picProbing;
        private DateTime _lastPicProbe = DateTime.MinValue;

        public void UsePicture(PicService service) => _picture = service;

        /// <summary>With method = Pic a recognised face still suppresses triggers, but no longer disarms.</summary>
        private bool FaceDisarmAllowed => _picture?.Effective != AuthMethod.Pic;

        private bool PictureHeld => _picture?.Held == true;

        private void TryPictureProbe(DateTime now, double idle)
        {
            var p = _picture;
            if (p == null || !p.Active || p.Held || p.LockedOut || !_camsUp) return;
            if (_sessionLocked || _watchUntil != None) return;     // same rule as the face owner-return
            var st = _state;
            if (st != SentryState.Armed && st != SentryState.Alert && st != SentryState.Recording) return;
            if ((now - _armedUtc).TotalSeconds <= 5 || (now - _lastPicProbe).TotalSeconds < PictureProbeGapSec) return;

            // only look when somebody seems to be there
            bool someone = idle < 3 || (now - _lastNonOwner).TotalSeconds < 3 || (now - _lastTrigger).TotalSeconds < 3;
            if (!someone) return;
            if (Interlocked.Exchange(ref _picProbing, 1) == 1) return;

            int g = _gen;
            CancellationToken ct;
            try { ct = _armCts?.Token ?? CancellationToken.None; } catch { ct = CancellationToken.None; }
            _lastPicProbe = now;

            _ = Task.Run(async () =>
            {
                try
                {
                    var r = await p.CheckAsync(_hub, ct).ConfigureAwait(false);
                    if (!r.Passed) return;
                    if (g != _gen || !_started || _sessionLocked || _watchUntil != None) return;
                    DisarmCore("owner verified by picture", false, 180);
                }
                catch (Exception ex) { L(LogKind.Warning, "Picture probe: " + ex.Message); }
                finally { _lastPicProbe = DateTime.UtcNow; Interlocked.Exchange(ref _picProbing, 0); }
            });
        }
    }
}
