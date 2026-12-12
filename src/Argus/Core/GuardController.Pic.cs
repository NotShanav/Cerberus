using System;
using System.Threading;
using System.Threading.Tasks;

namespace PresenceGuard
{
    // Picture authentication for the guard. With Effective == Face every member here is a no-op.
    public sealed partial class GuardController
    {
        PicService? picture;

        public void UsePicture(PicService service) => picture = service;

        bool PictureOn => picture?.Active == true;

        /// <summary>A picture window owns the RGB camera: don't check now.</summary>
        bool PictureHold => PictureOn && picture!.Held;

        /// <summary>A picture check takes several seconds: drop its result if the situation changed meanwhile.</summary>
        bool PictureStale(bool manual) => PictureOn && (picture!.Held || (!manual && (externalCam || paused)));

        async Task<(Verdict, float, string)> EvaluateAuthAsync(AppConfig c, CancellationToken ct)
        {
            var p = picture;
            var method = p?.Effective ?? AuthMethod.Face;
            if (p == null || method == AuthMethod.Face) return await EvaluateAsync(c, ct).ConfigureAwait(false);

            bool useFace = method == AuthMethod.Either && engine.ModelsLoaded && store.HasEnrollment;
            var face = (Verdict.Miss, 0f, "");
            if (useFace)
            {
                // Face first: it is cheaper and needs no action from the user.
                face = await EvaluateAsync(c, ct).ConfigureAwait(false);
                if (face.Item1 == Verdict.Match) { p.ResetFailures(); return face; }
                ct.ThrowIfCancellationRequested();
                if (sessionLocked || suspended || externalCam) return face;
            }

            var r = await p.CheckAsync(null, ct).ConfigureAwait(false);
            if (r.Passed) return (Verdict.Match, r.Score, "");
            if (useFace) return face;      // Either: a failed picture leaves the face verdict as it was

            lastRawDetail = "";
            return r.Outcome == PicOutcome.Unavailable
                ? (Verdict.Unavailable, 0f, r.Detail)
                : (Verdict.Miss, 0f, r.Detail);     // Failed / LockedOut fail closed
        }
    }
}
