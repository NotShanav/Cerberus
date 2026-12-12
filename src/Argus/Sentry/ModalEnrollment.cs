using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace PresenceGuard
{
    /// <summary>
    /// IR: delegates to the existing enrollment (face.dat). RGB: own camera session, templates in face_rgb.dat (DPAPI).
    /// IMPORTANT for the caller: IrCamera has a single gate, so stop the CameraHub before enrolling IR (it would hold the stream).
    /// </summary>
    public sealed class ModalEnrollment : IModalEnrollment
    {
        private static readonly string[] Hints =
        {
            "Look straight at the screen", "Turn slightly left, then right", "Tilt up a little, then down"
        };

        private readonly IFaceEngine _engine;
        private readonly IIrCamera _ir;
        private readonly IActivityLog _log;
        private readonly DpapiEnrollmentStore _irStore = new("face.dat");
        private readonly DpapiEnrollmentStore _rgbStore = new("face_rgb.dat");

        public ModalEnrollment(IFaceEngine engine, IIrCamera ir, IActivityLog log)
        { _engine = engine; _ir = ir; _log = log; }

        private DpapiEnrollmentStore StoreOf(CamKind k) => k == CamKind.Ir ? _irStore : _rgbStore;

        public bool HasEnrollment(CamKind kind) { try { return StoreOf(kind).HasEnrollment; } catch { return false; } }

        public IReadOnlyList<float[]> Templates(CamKind kind)
        {
            try { return StoreOf(kind).Load(); } catch { return new List<float[]>(); }
        }

        public void Clear(CamKind kind) { try { StoreOf(kind).Clear(); } catch { } }

        public async Task<bool> EnrollAsync(CamKind kind, int targetSamples, IProgress<EnrollProgress> progress, CancellationToken ct)
        {
            try
            {
                if (kind == CamKind.Ir)
                    return await new EnrollmentService(_ir, _engine, _irStore).EnrollAsync(targetSamples, progress, ct).ConfigureAwait(false);
                return await EnrollRgbAsync(targetSamples, progress, ct).ConfigureAwait(false);
            }
            catch (Exception ex) { _log.Add(LogKind.Error, "Enrollment failed: " + ex.Message); return false; }
        }

        private async Task<bool> EnrollRgbAsync(int targetSamples, IProgress<EnrollProgress> progress, CancellationToken ct)
        {
            EnrollmentDiag.LastFailure = null;
            var multi = _engine as IMultiFaceEngine;
            if (multi == null || !_engine.ModelsLoaded)
            {
                _log.Add(LogKind.Warning, "RGB enrollment: face models not available");
                EnrollmentDiag.LastFailure = "Face models are missing - see the README";
                return false;
            }

            int target = Math.Clamp(targetSamples, 3, 30);
            var samples = new List<float[]>();
            int framesSeen = 0, rejected = 0, outliers = 0, consecOut = 0, timeouts = 0, restarts = 0;
            string why = "camera stream ended";
            var ch = Channel.CreateBounded<CamFrame>(new BoundedChannelOptions(2) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
            using var hub = new CameraHub(_ir, null, _log);
            hub.Frame += f => ch.Writer.TryWrite(f);
            try
            {
                if (!await hub.StartAsync(CamSource.RgbOnly, 8, ct).ConfigureAwait(false))
                {
                    _log.Add(LogKind.Warning, "RGB enrollment: camera could not be opened");
                    EnrollmentDiag.LastFailure = "Couldn't open the RGB camera - check Windows camera privacy (desktop apps) and close other camera apps";
                    return false;
                }

                var sw = Stopwatch.StartNew();
                long lastTry = -1000, lastAccept = -1000, lastPrev = -1000, firstFrameAt = -1;
                var reject = RejectKind.None;
                IrFrame? preview = null;

                using var overall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                overall.CancelAfter(TimeSpan.FromSeconds(90));
                // watchdog: restarted on every frame; fires if the stream goes silent
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
                stall.CancelAfter(TimeSpan.FromSeconds(12));
                var tok = stall.Token;
                try
                {
                    await foreach (var f in ch.Reader.ReadAllAsync(tok).ConfigureAwait(false))
                    {
                        if (f.Kind != CamKind.Rgb) continue;
                        stall.CancelAfter(TimeSpan.FromSeconds(5));
                        framesSeen++;
                        long now = sw.ElapsedMilliseconds;
                        if (firstFrameAt < 0) firstFrameAt = now;
                        preview = new IrFrame(f.Width, f.Height, f.Gray8, f.Utc);

                        bool accepted = false;
                        if (now - lastTry >= 200)
                        {
                            lastTry = now;
                            IReadOnlyList<DetectedFace> faces = Array.Empty<DetectedFace>();
                            bool timedOutNow = false;
                            try
                            {
                                faces = await Task.Run(() => multi.DetectFaces(f.Width, f.Height, f.Gray8, f.Bgr24, true)).WaitAsync(TimeSpan.FromSeconds(8), tok).ConfigureAwait(false);
                                timeouts = 0;
                            }
                            catch (TimeoutException)
                            {
                                timeouts++; timedOutNow = true; reject = RejectKind.Error;
                                _log.Add(LogKind.Warning, "RGB enrollment: face engine call timed out");
                                if (timeouts >= 2)
                                {
                                    why = "face engine stopped responding";
                                    EnrollmentDiag.LastFailure = "The face engine stopped responding - restart Cerberus and try again";
                                    break;
                                }
                            }
                            catch (OperationCanceledException) { break; }

                            float minW = 0.12f * f.Width;
                            var best = faces.Where(x => x.Embedding != null && x.Score >= 0.7f && x.W >= minW)
                                            .OrderByDescending(x => x.W).FirstOrDefault();
                            if (best != null)
                            {
                                if (EnrollmentMath.IsOutlier(best.Embedding!, samples))
                                {
                                    outliers++; reject = RejectKind.Outlier;
                                    if (++consecOut >= 12)
                                    {
                                        samples.Clear(); consecOut = 0; restarts++;
                                        _log.Add(LogKind.Info, "RGB enrollment: samples were inconsistent, restarting capture");
                                    }
                                }
                                else
                                {
                                    samples.Add(best.Embedding!); consecOut = 0; reject = RejectKind.None;
                                    lastAccept = now; accepted = true;
                                }
                            }
                            else if (!timedOutNow)
                            {
                                rejected++;
                                reject = faces.Count == 0 ? RejectKind.NoFace
                                       : faces.All(x => x.W < minW) ? RejectKind.TooSmall
                                       : RejectKind.LowQuality;
                            }
                            else rejected++;

                            if (accepted && samples.Count >= target)
                            {
                                _rgbStore.Save(samples);
                                if (!_rgbStore.HasEnrollment)
                                {
                                    _log.Add(LogKind.Warning, "RGB enrollment: saving the face data failed");
                                    EnrollmentDiag.LastFailure = "Couldn't save your face data - try again";
                                    return false;
                                }
                                progress.Report(new EnrollProgress(samples.Count, target, Hints[2], preview));
                                _log.Add(LogKind.Info, $"RGB enrollment complete: {samples.Count} samples (frames {framesSeen}, rejected {rejected}, outliers {outliers})");
                                return true;
                            }
                        }

                        string hint = Hints[Math.Min(2, samples.Count * 3 / target)];
                        long idle = now - Math.Max(lastAccept, firstFrameAt);
                        if (reject != RejectKind.None && idle >= 1500) hint = EnrollmentMath.HintFor(reject);
                        if (accepted || now - lastPrev >= 120)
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
                        why = framesSeen == 0 ? "no frames received" : "camera stream stalled (no frames for 5 s)";
                        EnrollmentDiag.LastFailure = framesSeen == 0
                            ? "Couldn't read the RGB camera - close other camera apps and try again"
                            : "The camera stopped sending frames - close other camera apps and try again";
                    }
                }
                _log.Add(LogKind.Info, $"RGB enrollment ended with {samples.Count}/{target} samples ({why}); frames {framesSeen}, rejected {rejected}, outliers {outliers}, restarts {restarts}");
                return false;
            }
            catch (Exception ex) { _log.Add(LogKind.Error, "RGB enrollment failed: " + ex.Message); return false; }
            finally { try { hub.Stop(); } catch { } }
        }
    }
}
