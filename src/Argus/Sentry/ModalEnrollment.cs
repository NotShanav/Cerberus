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

        private static float[] Sum(List<float[]> s)
        {
            var m = new float[s[0].Length];
            foreach (var v in s) for (int i = 0; i < m.Length; i++) m[i] += v[i];
            return m;
        }

        private async Task<bool> EnrollRgbAsync(int targetSamples, IProgress<EnrollProgress> progress, CancellationToken ct)
        {
            var multi = _engine as IMultiFaceEngine;
            if (multi == null || !_engine.ModelsLoaded) { _log.Add(LogKind.Warning, "RGB enrollment: face models not available"); return false; }

            int target = Math.Clamp(targetSamples, 3, 30);
            var samples = new List<float[]>();
            var ch = Channel.CreateBounded<CamFrame>(new BoundedChannelOptions(2) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
            using var hub = new CameraHub(_ir, null, _log);
            hub.Frame += f => ch.Writer.TryWrite(f);
            try
            {
                if (!await hub.StartAsync(CamSource.RgbOnly, 8, ct).ConfigureAwait(false))
                { _log.Add(LogKind.Warning, "RGB enrollment: camera could not be opened"); return false; }

                var sw = Stopwatch.StartNew();
                long lastTry = -1000, lastAccept = -1000;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(40));
                try
                {
                    await foreach (var f in ch.Reader.ReadAllAsync(cts.Token).ConfigureAwait(false))
                    {
                        if (f.Kind != CamKind.Rgb) continue;
                        long now = sw.ElapsedMilliseconds;
                        var prev = new IrFrame(f.Width, f.Height, f.Gray8, f.Utc);
                        string hint = Hints[Math.Min(2, samples.Count * 3 / target)];
                        if (now - lastTry < 250) continue;
                        lastTry = now;
                        var faces = await Task.Run(() => multi.DetectFaces(f.Width, f.Height, f.Gray8, f.Bgr24, true), cts.Token).ConfigureAwait(false);
                        var best = faces.Where(x => x.Embedding != null && x.Score >= 0.7f && x.W >= 0.12f * f.Width)
                                        .OrderByDescending(x => x.W).FirstOrDefault();
                        bool ok = best != null && now - lastAccept >= 150;
                        if (ok && samples.Count >= 3 && FaceEngine.Cosine(best!.Embedding!, Sum(samples)) < 0.5f) ok = false;
                        if (ok)
                        {
                            samples.Add(best!.Embedding!);
                            lastAccept = now;
                            hint = Hints[Math.Min(2, samples.Count * 3 / target)];
                            progress.Report(new EnrollProgress(samples.Count, target, hint, prev));
                            if (samples.Count >= target) { _rgbStore.Save(samples); return true; }
                        }
                        else progress.Report(new EnrollProgress(samples.Count, target, hint, prev));
                    }
                }
                catch (OperationCanceledException) { }
                _log.Add(LogKind.Info, $"RGB enrollment ended with {samples.Count}/{target} samples");
                return false;
            }
            catch (Exception ex) { _log.Add(LogKind.Error, "RGB enrollment failed: " + ex.Message); return false; }
            finally { try { hub.Stop(); } catch { } }
        }
    }
}
