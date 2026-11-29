using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using OpenCvSharp;

namespace PresenceGuard
{
    /// <summary>
    /// Motion + face tracker. Analyses every 3rd frame per camera on one worker thread. X is mirrored into screen space (see contract).
    /// Note: MotionLevel is raw (it also rises when the owner moves); Part B should key triggers on non-owner subjects.
    /// </summary>
    public sealed class SubjectTracker : ISubjectTracker
    {
        private const float MatchThreshold = 0.363f;
        private const int MotionW = 160, MotionH = 120;
        private const int AnalyseEvery = 3;
        private const long TrackExpireMs = 1500;
        private const long ReportWindowMs = 600;

        private sealed class Track
        {
            public int Id; public SubjectKind Kind; public float Cx, Cy, Size, Conf;
            public Identity Who = Identity.NotApplicable; public bool Looking; public int Miss; public long LastTick;
        }

        private sealed class CamState
        {
            public int Counter; public Mat? Bg; public double BgMean; public long LastTick; public float Motion; public long MotionTick;
            public readonly List<Track> Tracks = new();
            public IReadOnlyList<float[]> Templates = new List<float[]>(); public long TemplatesTick = -100000;
        }

        private readonly IFaceEngine _engine;
        private readonly IMultiFaceEngine? _multi;
        private readonly IModalEnrollment _enroll;
        private readonly ISentryConfigStore _cfg;
        private readonly IActivityLog _log;
        private readonly CamState[] _st = { new CamState(), new CamState() };
        private readonly object _obs = new();

        private Channel<CamFrame>? _ch;
        private CancellationTokenSource? _cts;
        private Task? _worker;
        private Timer? _timer;
        private ICameraHub? _hub;
        private volatile bool _running;
        private Observation? _latest;
        private long _lastEmit;
        private int _nextId = 1;

        public bool Running => _running;
        public Observation? Latest => _latest;
        public event Action<Observation>? Observed;

        public SubjectTracker(IFaceEngine engine, IModalEnrollment enroll, ISentryConfigStore cfg, IActivityLog log)
        { _engine = engine; _multi = engine as IMultiFaceEngine; _enroll = enroll; _cfg = cfg; _log = log; }

        public void Start(ICameraHub hub)
        {
            try
            {
                Stop();
                _hub = hub;
                _ch = Channel.CreateBounded<CamFrame>(new BoundedChannelOptions(6) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
                _cts = new CancellationTokenSource();
                var ch = _ch; var ct = _cts.Token;
                lock (_obs) { foreach (var s in _st) { s.Counter = 0; s.Bg?.Dispose(); s.Bg = null; s.Tracks.Clear(); s.Motion = 0; s.MotionTick = 0; s.LastTick = 0; } }
                _running = true;
                _worker = Task.Run(() => Work(ch, ct));
                hub.Frame += OnFrame;
                _timer = new Timer(_ => TryEmit(), null, 150, 150);
                if (!_engine.ModelsLoaded) _log.Add(LogKind.Warning, "SubjectTracker: face models not loaded, motion only");
            }
            catch (Exception ex) { _log.Add(LogKind.Error, "SubjectTracker start failed: " + ex.Message); }
        }

        public void Stop()
        {
            try
            {
                _running = false;
                try { if (_hub != null) _hub.Frame -= OnFrame; } catch { }
                _hub = null;
                try { _timer?.Dispose(); } catch { }
                _timer = null;
                try { _cts?.Cancel(); } catch { }
                try { _ch?.Writer.TryComplete(); } catch { }
                try { _worker?.Wait(2000); } catch { }
                _worker = null;
                try { _cts?.Dispose(); } catch { }
                _cts = null;
                lock (_obs) { foreach (var s in _st) { s.Bg?.Dispose(); s.Bg = null; s.Tracks.Clear(); } }
            }
            catch { }
        }

        public void Dispose() { Stop(); }

        private void OnFrame(CamFrame f) { _ch?.Writer.TryWrite(f); }

        private async Task Work(Channel<CamFrame> ch, CancellationToken ct)
        {
            try
            {
                await foreach (var f in ch.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    try
                    {
                        var st = _st[(int)f.Kind];
                        if ((st.Counter++ % AnalyseEvery) != 0) continue;
                        Analyse(f, st);
                        TryEmit();
                    }
                    catch (Exception ex) { _log.Add(LogKind.Warning, "SubjectTracker frame error: " + ex.Message); }
                }
            }
            catch (OperationCanceledException) { }
        }

        // ------------------------------------------------------------------ analysis
        private void Analyse(CamFrame f, CamState st)
        {
            long now = Environment.TickCount64;
            int W = f.Width, H = f.Height;
            if (W <= 0 || H <= 0 || f.Gray8 == null || f.Gray8.Length < W * H) return;

            float motion; Rect? blob;
            using (var gray = new Mat(H, W, MatType.CV_8UC1))
            {
                Marshal.Copy(f.Gray8, 0, gray.Data, W * H);
                blob = Motion(gray, st, now, out motion);
            }

            // faces
            var dets = new List<(DetectedFace F, Identity Who, bool HasId)>();
            if (_multi != null && _engine.ModelsLoaded)
            {
                var faces = _multi.DetectFaces(W, H, f.Gray8, f.Bgr24, true);
                var temps = TemplatesFor(f.Kind, st, now);
                foreach (var fc in faces)
                {
                    bool hasId = fc.Embedding != null;
                    var who = Identity.Unknown;
                    if (temps.Count > 0 && fc.Embedding != null && Score(fc.Embedding, temps) >= MatchThreshold) who = Identity.Owner;
                    dets.Add((fc, who, hasId));
                }
            }

            lock (_obs)
            {
                st.Motion = motion; st.MotionTick = now; st.LastTick = now;
                st.Tracks.RemoveAll(t => now - t.LastTick > TrackExpireMs);
                var temps = st.Templates;
                var used = new HashSet<Track>();

                foreach (var d in dets)
                {
                    var fc = d.F;
                    float cx = (fc.X + fc.W / 2f) / W, cy = (fc.Y + fc.H / 2f) / H;
                    var t = Nearest(st, SubjectKind.Face, cx, cy, used);
                    if (t == null) { t = new Track { Id = _nextId++, Kind = SubjectKind.Face }; st.Tracks.Add(t); }
                    used.Add(t);
                    t.Cx = cx; t.Cy = cy; t.Size = fc.W / W; t.Conf = Math.Clamp(fc.Score, 0f, 1f); t.LastTick = now;
                    t.Looking = Frontal(fc, W);
                    // identity with hysteresis: Unknown -> Owner immediately, Owner -> Unknown only after 3 consecutive misses
                    if (temps.Count == 0) { t.Who = Identity.Unknown; t.Miss = 0; }
                    else if (!d.HasId) { if (t.Who == Identity.NotApplicable) t.Who = Identity.Unknown; }
                    else if (d.Who == Identity.Owner) { t.Who = Identity.Owner; t.Miss = 0; }
                    else if (t.Who == Identity.Owner) { if (++t.Miss >= 3) { t.Who = Identity.Unknown; t.Miss = 0; } }
                    else t.Who = Identity.Unknown;
                }

                // motion blob subject (suppressed when it just covers a detected face)
                if (blob.HasValue && motion >= 0.005f)
                {
                    var r = blob.Value;
                    float cx = (r.X + r.Width / 2f) / MotionW, cy = (r.Y + r.Height / 2f) / MotionH;
                    bool coversFace = dets.Any(d =>
                    {
                        float fx = (d.F.X + d.F.W / 2f) / W * MotionW, fy = (d.F.Y + d.F.H / 2f) / H * MotionH;
                        return fx >= r.X && fx <= r.X + r.Width && fy >= r.Y && fy <= r.Y + r.Height;
                    });
                    if (!coversFace)
                    {
                        var t = Nearest(st, SubjectKind.Motion, cx, cy, used);
                        if (t == null) { t = new Track { Id = _nextId++, Kind = SubjectKind.Motion, Who = Identity.NotApplicable }; st.Tracks.Add(t); }
                        used.Add(t);
                        t.Cx = cx; t.Cy = cy; t.Size = r.Width / (float)MotionW; t.Conf = Math.Min(1f, motion * 20f); t.LastTick = now; t.Looking = false;
                    }
                }
            }
        }

        private static Track? Nearest(CamState st, SubjectKind kind, float cx, float cy, HashSet<Track> used)
        {
            Track? best = null; float bd = 0.25f;
            foreach (var t in st.Tracks)
            {
                if (t.Kind != kind || used.Contains(t)) continue;
                float d = (float)Math.Sqrt((t.Cx - cx) * (t.Cx - cx) + (t.Cy - cy) * (t.Cy - cy));
                if (d < bd) { bd = d; best = t; }
            }
            return best;
        }

        private static float Score(float[] e, IReadOnlyList<float[]> temps)
        {
            var sims = temps.Where(t => t != null && t.Length == e.Length).Select(t => FaceEngine.Cosine(e, t)).OrderByDescending(x => x).ToList();
            if (sims.Count == 0) return 0f;
            return sims.Count < 3 ? sims[0] : sims.Take(3).Average();
        }

        private IReadOnlyList<float[]> TemplatesFor(CamKind kind, CamState st, long now)
        {
            if (now - st.TemplatesTick > 3000)
            {
                try { st.Templates = _enroll.Templates(kind); } catch { st.Templates = new List<float[]>(); }
                st.TemplatesTick = now;
            }
            return st.Templates;
        }

        // Landmarks (image space): [0,1]=image-left eye, [2,3]=image-right eye, [4,5]=nose.
        private static bool Frontal(DetectedFace f, int frameW)
        {
            if (f.W / frameW < 0.06f) return false;
            var l = f.Landmarks;
            float ex = l[2] - l[0];
            if (ex <= 1f) return false;
            float off = (l[4] - (l[0] + l[2]) / 2f) / ex;      // 0 = nose centred between the eyes; ~0.22 is roughly 25 degrees of yaw
            return Math.Abs(off) < 0.22f;
        }

        private Rect? Motion(Mat gray, CamState st, long now, out float level)
        {
            level = 0;
            using var small = new Mat();
            Cv2.Resize(gray, small, new Size(MotionW, MotionH), 0, 0, InterpolationFlags.Area);
            using var blur = new Mat();
            Cv2.GaussianBlur(small, blur, new Size(5, 5), 0);
            double mean = Cv2.Mean(blur).Val0;

            if (st.Bg == null || now - st.LastTick > 2000)
            {
                st.Bg?.Dispose();
                st.Bg = new Mat();
                blur.ConvertTo(st.Bg, MatType.CV_32FC1);
                st.BgMean = mean;
                return null;
            }

            // compensate global brightness flicker (IR emitter, auto exposure)
            double scale = mean > 1 ? Math.Clamp(st.BgMean / mean, 0.6, 1.6) : 1.0;
            using var cur = new Mat();
            blur.ConvertTo(cur, MatType.CV_32FC1, scale);
            using var diff = new Mat();
            Cv2.Absdiff(cur, st.Bg, diff);
            using var thr = new Mat();
            Cv2.Threshold(diff, thr, 22, 255, ThresholdTypes.Binary);
            using var m8 = new Mat();
            thr.ConvertTo(m8, MatType.CV_8UC1);
            using var k = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            using var opened = new Mat();
            Cv2.MorphologyEx(m8, opened, MorphTypes.Open, k);

            float frac = Cv2.CountNonZero(opened) / (float)(MotionW * MotionH);
            if (frac > 0.6f)
            {   // whole scene changed (lighting jump / camera restart): re-learn, report nothing
                cur.CopyTo(st.Bg);
                st.BgMean = mean;
                return null;
            }
            Cv2.AddWeighted(cur, 0.05, st.Bg, 0.95, 0, st.Bg);
            st.BgMean = st.BgMean * 0.95 + mean * 0.05;
            level = frac;
            if (frac < 0.005f) return null;

            using var dil = new Mat();
            Cv2.Dilate(opened, dil, k, null, 2);
            Cv2.FindContours(dil, out Point[][] contours, out HierarchyIndex[] _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            double best = 0; Rect? rect = null;
            foreach (var c in contours)
            {
                double a = Cv2.ContourArea(c);
                if (a > best) { best = a; rect = Cv2.BoundingRect(c); }
            }
            return rect;
        }

        // ------------------------------------------------------------------ observation output
        private void TryEmit()
        {
            Observation? obs;
            lock (_obs)
            {
                if (!_running) return;
                long now = Environment.TickCount64;
                if (now - _lastEmit < 100) return;
                _lastEmit = now;
                var subs = new List<Subject>();
                float motion = 0;
                for (int k = 0; k < 2; k++)
                {
                    var st = _st[k];
                    if (st.MotionTick != 0 && now - st.MotionTick <= 1000 && st.Motion > motion) motion = st.Motion;
                    foreach (var t in st.Tracks)
                    {
                        if (now - t.LastTick > ReportWindowMs) continue;
                        float x = Math.Clamp(1f - 2f * t.Cx, -1f, 1f);     // mirrored: camera-left = person's right
                        float y = Math.Clamp(2f * t.Cy - 1f, -1f, 1f);
                        subs.Add(new Subject(t.Id, t.Kind, t.Kind == SubjectKind.Motion ? Identity.NotApplicable : t.Who,
                                             x, y, Math.Clamp(t.Size, 0f, 1f), t.Looking, Math.Clamp(t.Conf, 0f, 1f), (CamKind)k));
                    }
                }
                obs = new Observation(DateTime.UtcNow, subs, motion);
                _latest = obs;
            }
            var h = Observed;
            if (h == null) return;
            foreach (var d in h.GetInvocationList())
            {
                try { ((Action<Observation>)d)(obs); } catch { }
            }
        }
    }
}
