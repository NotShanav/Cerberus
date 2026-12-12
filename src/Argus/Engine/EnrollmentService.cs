using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace PresenceGuard
{
    public sealed class EnrollmentService : IEnrollmentService
    {
        private static readonly string[] Hints =
        {
            "Look straight at the screen", "Turn slightly left, then right", "Tilt up a little, then down"
        };
        private readonly IIrCamera _cam;
        private readonly IFaceEngine _engine;
        private readonly IEnrollmentStore _store;

        public EnrollmentService(IIrCamera cam, IFaceEngine engine, IEnrollmentStore store)
        { _cam = cam; _engine = engine; _store = store; }

        public async Task<bool> EnrollAsync(int targetSamples, IProgress<EnrollProgress> progress, CancellationToken ct)
        {
            EnrollmentDiag.LastFailure = null;
            int target = Math.Clamp(targetSamples, 3, 30);
            var samples = new List<float[]>();
            int framesSeen = 0, dark = 0, rejected = 0, outliers = 0, consecOut = 0, timeouts = 0, restarts = 0;
            string why = "camera stream ended";
            try
            {
                var sw = Stopwatch.StartNew();
                long lastTry = -1000, lastAccept = -1000, lastPrev = -1000, firstFrameAt = -1;
                var reject = RejectKind.None;
                IrFrame? preview = null;
                var filter = new EmitterFilter();

                using var overall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                overall.CancelAfter(TimeSpan.FromSeconds(90));
                // watchdog: restarted on every frame; fires if the stream goes silent
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
                stall.CancelAfter(TimeSpan.FromSeconds(10));   // first frames can take a while
                var tok = stall.Token;

                try
                {
                    await foreach (var f in _cam.StreamAsync(tok))
                    {
                        stall.CancelAfter(TimeSpan.FromSeconds(5));
                        framesSeen++;
                        long now = sw.ElapsedMilliseconds;
                        if (firstFrameAt < 0) firstFrameAt = now;

                        // Skip IR emitter-off frames without using up an attempt
                        if (!filter.IsLit(f.Gray8)) { dark++; continue; }
                        preview = f;

                        bool accepted = false;
                        if (now - lastTry >= 150)
                        {
                            lastTry = now;
                            float[]? emb = null;
                            bool timedOutNow = false;
                            try
                            {
                                emb = await Task.Run(() => _engine.ExtractEmbedding(f)).WaitAsync(TimeSpan.FromSeconds(6), tok);
                                timeouts = 0;
                            }
                            catch (TimeoutException)
                            {
                                timeouts++; timedOutNow = true; reject = RejectKind.Error;
                                FaceEngine.Diag?.Invoke("Enroll: face engine call timed out");
                                if (timeouts >= 2)
                                {
                                    why = "face engine stopped responding";
                                    EnrollmentDiag.LastFailure = "The face engine stopped responding - restart Cerberus and try again";
                                    break;
                                }
                            }
                            catch (OperationCanceledException) { break; }

                            if (emb != null)
                            {
                                if (EnrollmentMath.IsOutlier(emb, samples))
                                {
                                    outliers++; reject = RejectKind.Outlier;
                                    if (++consecOut >= 12)
                                    {
                                        // the early samples were probably bad: start over instead of rejecting forever
                                        samples.Clear(); consecOut = 0; restarts++;
                                        FaceEngine.Diag?.Invoke("Enroll: samples were inconsistent, restarting capture");
                                    }
                                }
                                else
                                {
                                    samples.Add(emb); consecOut = 0; reject = RejectKind.None;
                                    lastAccept = now; accepted = true;
                                }
                            }
                            else if (!timedOutNow)
                            {
                                rejected++;
                                var fe = _engine as FaceEngine;
                                reject = fe != null && fe.LastReject != RejectKind.None ? fe.LastReject : RejectKind.NoFace;
                            }
                            else rejected++;

                            if (accepted && samples.Count >= target)
                            {
                                _store.Save(samples);
                                if (!_store.HasEnrollment)
                                {
                                    FaceEngine.Diag?.Invoke("Enroll: saving the face data failed");
                                    EnrollmentDiag.LastFailure = "Couldn't save your face data - try again";
                                    return false;
                                }
                                progress.Report(new EnrollProgress(samples.Count, target, Hints[2], preview));
                                FaceEngine.Diag?.Invoke($"Enroll complete: {samples.Count} samples (frames {framesSeen}, emitter-off skipped {dark}, rejected {rejected}, outliers {outliers})");
                                return true;
                            }
                        }

                        string hint = Hints[Math.Min(2, samples.Count * 3 / target)];
                        long idle = now - Math.Max(lastAccept, firstFrameAt);
                        if (reject != RejectKind.None && idle >= 1500) hint = EnrollmentMath.HintFor(reject);
                        if (accepted || now - lastPrev >= 200)
                        {
                            lastPrev = now;
                            progress.Report(new EnrollProgress(samples.Count, target, hint, preview));
                        }
                    }
                }
                catch (OperationCanceledException) { }

                if (EnrollmentDiag.LastFailure == null)
                {
                    if (ct.IsCancellationRequested) why = "cancelled";
                    else if (overall.IsCancellationRequested)
                    {
                        why = "timed out after 90 s";
                        EnrollmentDiag.LastFailure = "Couldn't get enough clear scans - face the camera in good light and try again";
                    }
                    else if (stall.IsCancellationRequested)
                    {
                        why = framesSeen == 0 ? "no frames received (camera busy or blocked)" : "camera stream stalled (no frames for 5 s)";
                        EnrollmentDiag.LastFailure = framesSeen == 0
                            ? "Couldn't read the IR camera - close other camera apps and try again"
                            : "The camera stopped sending frames - close other camera apps and try again";
                    }
                    else if (framesSeen == 0)
                    {
                        why = "IR camera could not be opened";
                        EnrollmentDiag.LastFailure = "Couldn't open the IR camera - close other camera apps and try again";
                    }
                }
                FaceEngine.Diag?.Invoke($"Enroll ended with {samples.Count}/{target} samples ({why}); frames {framesSeen}, emitter-off skipped {dark}, rejected {rejected}, outliers {outliers}, restarts {restarts}");
                return false;
            }
            catch (Exception ex)
            {
                FaceEngine.Diag?.Invoke("Enroll failed: " + ex.Message);
                return false;
            }
        }
    }
}
