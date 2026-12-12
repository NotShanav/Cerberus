using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using OpenCvSharp;
using SIFT = OpenCvSharp.Features2D.SIFT;   // OpenCvSharp 4.13 keeps SIFT in the Features2D namespace

namespace PresenceGuard
{
    /// <summary>Per-frame outcome fed to <see cref="PicAuth.Decide"/>: was the frame usable (sharp) and how many RANSAC inliers did it get.</summary>
    public readonly record struct PicFrameScore(bool Usable, int Inliers);

    /// <summary>
    /// Picture authentication: the user shows a reference picture (print, phone screen, any image) to the camera.
    /// Pipeline per frame: grayscale -> max 800 px -> sharpness gate -> CLAHE -> SIFT -> ratio-test matching ->
    /// RANSAC homography -> geometry sanity check -> inlier count. Over a burst of frames the decision uses
    /// the median / pass fraction (see <see cref="Decide"/>), not a raw average.
    /// Only feature points and descriptors are stored (never the picture).
    /// </summary>
    public sealed class PicAuth : IPicAuth
    {
        // ---- tuning constants (UNTUNED starting values: use the Detail text of PicResult to calibrate) ----
        public const int MaxViews = 3;
        public const int MaxDim = 800;              // longest side after downscaling (never upscaled)
        public const int MaxFeatures = 1500;        // SIFT keypoints per image
        public const float RatioTest = 0.75f;       // Lowe ratio
        public const double RansacPx = 4.0;         // RANSAC reprojection threshold (pixels, normalized image)
        public const int MinRatioMatches = 12;      // ratio matches needed before trying a homography
        public const int MinInliers = 25;           // inliers for one frame to count as a match
        public const int MinUsableFrames = 6;       // sharp frames needed before a decision
        public const double PassFraction = 0.6;     // share of usable frames that must match
        public const double MinSharpness = 20.0;    // variance of the Laplacian below this = blurry frame
        public const int MinEnrollKeypoints = 100;  // a reference picture needs at least this much detail
        public const int MaxEvalFrames = 30;        // frames examined per Evaluate()

        private readonly DpapiPicStore _store;
        private readonly object _lock = new();
        private List<PicTemplate>? _views;

        /// <summary>Human-readable reason the last Enroll* call returned false (null after a success).</summary>
        public string? LastError { get; private set; }

        public PicAuth() : this(new DpapiPicStore()) { }
        public PicAuth(DpapiPicStore store) { _store = store; }

        public bool HasEnrollment => ReferenceCount > 0;

        public int ReferenceCount { get { lock (_lock) return Views().Count; } }

        public void Clear()
        {
            lock (_lock)
            {
                _store.Clear();
                _views = new List<PicTemplate>();
                LastError = null;
            }
        }

        public bool EnrollFromFile(string path)
        {
            try
            {
                LastError = null;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) { LastError = "File not found"; return false; }
                var bytes = File.ReadAllBytes(path);   // ImRead struggles with non-ASCII Windows paths; decode from memory
                using var img = Cv2.ImDecode(bytes, ImreadModes.Color);
                if (img == null || img.Empty()) { LastError = "Couldn't read that image file"; return false; }
                return AddView(img, checkSharpness: false);
            }
            catch (Exception ex) { LastError = "Couldn't read that image: " + ex.Message; return false; }
        }

        public bool EnrollFromFrame(int width, int height, byte[]? bgr24, byte[] gray8)
        {
            try
            {
                LastError = null;
                using var m = ToMat(width, height, bgr24, gray8);
                return AddView(m, checkSharpness: true);
            }
            catch (Exception ex) { LastError = "Couldn't use that camera frame: " + ex.Message; return false; }
        }

        public PicResult Evaluate(IReadOnlyList<CamFrame> frames)
        {
            try
            {
                if (frames == null || frames.Count == 0) return new PicResult(false, 0f, 0, "No frames");
                List<PicTemplate> refs;
                lock (_lock) refs = Views().Where(v => v.Count >= MinRatioMatches).ToList();
                if (refs.Count == 0) return new PicResult(false, 0f, 0, "No picture enrolled");

                var picks = Pick(frames, MaxEvalFrames);
                var refMats = new List<Mat>();
                try
                {
                    foreach (var r in refs) refMats.Add(ToDescMat(r));
                    using var sift = SIFT.Create(MaxFeatures);
                    using var bf = new BFMatcher(NormTypes.L2, false);
                    var scores = new List<PicFrameScore>();
                    foreach (var f in picks)
                    {
                        scores.Add(ScoreFrame(f, sift, bf, refs, refMats));
                        if (scores.Count >= MinUsableFrames && Decide(scores).Matched) break;   // early accept
                    }
                    return Decide(scores);
                }
                finally { foreach (var m in refMats) m.Dispose(); }
            }
            catch (Exception ex) { return new PicResult(false, 0f, 0, "Picture check error: " + ex.Message); }
        }

        /// <summary>
        /// Pure multi-frame decision (no OpenCV): unusable (blurry) frames are dropped; the burst passes when at least
        /// <see cref="PassFraction"/> of the usable frames reach <see cref="MinInliers"/> (equivalent to the median
        /// clearing the threshold, so one lucky or bad frame can't swing it). Score = median inliers / (2 x MinInliers), capped
        /// at 1, so about 0.5 means "just passing".
        /// </summary>
        public static PicResult Decide(IReadOnlyList<PicFrameScore> frames)
        {
            if (frames == null || frames.Count == 0) return new PicResult(false, 0f, 0, "No frames");
            var inl = frames.Where(f => f.Usable).Select(f => f.Inliers).OrderBy(x => x).ToList();
            int n = inl.Count;
            if (n < MinUsableFrames)
                return new PicResult(false, 0f, n, $"Too few sharp frames ({n}/{frames.Count}) - hold the picture steady");
            double median = n % 2 == 1 ? inl[n / 2] : (inl[n / 2 - 1] + inl[n / 2]) / 2.0;
            int passing = inl.Count(x => x >= MinInliers);
            bool matched = passing >= (int)Math.Ceiling(PassFraction * n - 1e-9);
            float score = (float)Math.Min(1.0, median / (2.0 * MinInliers));
            return new PicResult(matched, score, n, $"{passing}/{n} frames matched, median {median:0} inliers (need {MinInliers})");
        }

        // ------------------------------------------------------------------ internals

        private List<PicTemplate> Views()   // call under _lock
        {
            _views ??= _store.Load().ToList();
            return _views;
        }

        private bool AddView(Mat src, bool checkSharpness)
        {
            lock (_lock)
            {
                var views = Views();
                if (views.Count >= MaxViews)
                {
                    LastError = $"Already {MaxViews} views enrolled - remove the picture first";
                    return false;
                }
                using var gray = ToScaledGray(src);
                if (checkSharpness && Sharpness(gray) < MinSharpness)
                {
                    LastError = "Too blurry - hold the picture steady and try again";
                    return false;
                }
                using var eq = Equalize(gray);
                using var sift = SIFT.Create(MaxFeatures);
                using var desc = Detect(sift, eq, out var kps);
                if (kps.Length < MinEnrollKeypoints || desc.Rows != kps.Length || desc.Cols != PicTemplate.DescDims)
                {
                    LastError = "That picture has too little detail - use a busier, more textured image";
                    return false;
                }
                var t = new PicTemplate
                {
                    Width = eq.Width,
                    Height = eq.Height,
                    Xs = kps.Select(k => k.Pt.X).ToArray(),
                    Ys = kps.Select(k => k.Pt.Y).ToArray(),
                    Desc = ToFloats(desc),
                };
                var next = new List<PicTemplate>(views) { t };
                if (!_store.Save(next)) { LastError = "Couldn't save the picture data"; return false; }
                _views = next;
                return true;
            }
        }

        private static PicFrameScore ScoreFrame(CamFrame f, SIFT sift, BFMatcher bf, List<PicTemplate> refs, List<Mat> refMats)
        {
            try
            {
                using var src = ToMat(f.Width, f.Height, f.Bgr24, f.Gray8);
                using var gray = ToScaledGray(src);
                if (Sharpness(gray) < MinSharpness) return new PicFrameScore(false, 0);
                using var eq = Equalize(gray);
                using var desc = Detect(sift, eq, out var kps);
                int best = 0;
                if (kps.Length >= MinRatioMatches && desc.Rows == kps.Length)
                    for (int i = 0; i < refs.Count; i++)
                        best = Math.Max(best, CountInliers(bf, kps, desc, refs[i], refMats[i], eq.Width, eq.Height));
                return new PicFrameScore(true, best);
            }
            catch { return new PicFrameScore(false, 0); }
        }

        /// <summary>Ratio-test matches -> RANSAC homography (reference -> frame) -> geometry check -> inlier count.</summary>
        private static int CountInliers(BFMatcher bf, KeyPoint[] frameKps, Mat frameDesc, PicTemplate r, Mat refDesc, int frameW, int frameH)
        {
            if (frameDesc.Rows < 2 || refDesc.Rows < 2) return 0;
            var knn = bf.KnnMatch(frameDesc, refDesc, 2);
            var src = new List<Point2d>();   // reference points
            var dst = new List<Point2d>();   // frame points
            foreach (var pair in knn)
            {
                if (pair.Length < 2) continue;
                if (pair[0].Distance < RatioTest * pair[1].Distance)
                {
                    int q = pair[0].QueryIdx, t = pair[0].TrainIdx;
                    src.Add(new Point2d(r.Xs[t], r.Ys[t]));
                    dst.Add(new Point2d(frameKps[q].Pt.X, frameKps[q].Pt.Y));
                }
            }
            if (src.Count < MinRatioMatches) return 0;

            using var mask = new Mat();
            using var hom = Cv2.FindHomography(src, dst, HomographyMethods.Ransac, RansacPx, mask);
            if (hom == null || hom.Empty() || hom.Rows != 3 || hom.Cols != 3 || mask.Empty()) return 0;
            using var h64 = new Mat();
            hom.ConvertTo(h64, MatType.CV_64FC1);
            var h = new double[9];
            Marshal.Copy(h64.Data, h, 0, 9);
            if (!PicGeometry.IsPlausible(h, r.Width, r.Height, frameW, frameH)) return 0;
            return Cv2.CountNonZero(mask);
        }

        private static Mat Detect(SIFT sift, Mat eq, out KeyPoint[] kps)
        {
            var desc = new Mat();
            using var noMask = new Mat();
            sift.DetectAndCompute(eq, noMask, out kps, desc);
            return desc;
        }

        /// <summary>Grayscale, downscaled so the longest side is at most MaxDim (never upscaled). Caller disposes.</summary>
        private static Mat ToScaledGray(Mat src)
        {
            var gray = new Mat();
            switch (src.Channels())
            {
                case 3: Cv2.CvtColor(src, gray, ColorConversionCodes.BGR2GRAY); break;
                case 4: Cv2.CvtColor(src, gray, ColorConversionCodes.BGRA2GRAY); break;
                default: src.CopyTo(gray); break;
            }
            int maxDim = Math.Max(gray.Width, gray.Height);
            if (maxDim > MaxDim)
            {
                double s = (double)MaxDim / maxDim;
                var small = new Mat();
                Cv2.Resize(gray, small, new Size(), s, s, InterpolationFlags.Area);
                gray.Dispose();
                return small;
            }
            return gray;
        }

        /// <summary>CLAHE (adaptive contrast) to cancel lighting differences. Caller disposes.</summary>
        private static Mat Equalize(Mat gray)
        {
            var eq = new Mat();
            using var clahe = Cv2.CreateCLAHE(2.0, new Size(8, 8));
            clahe.Apply(gray, eq);
            return eq;
        }

        /// <summary>Variance of the Laplacian: low = blurry.</summary>
        private static double Sharpness(Mat gray)
        {
            using var lap = new Mat();
            Cv2.Laplacian(gray, lap, MatType.CV_64FC1);
            Cv2.MeanStdDev(lap, out _, out var sd);
            return sd.Val0 * sd.Val0;
        }

        private static Mat ToMat(int w, int h, byte[]? bgr24, byte[] gray8)
        {
            if (w <= 0 || h <= 0) throw new ArgumentException("bad frame size");
            if (bgr24 != null && bgr24.Length >= w * h * 3)
            {
                var m = new Mat(h, w, MatType.CV_8UC3);
                Marshal.Copy(bgr24, 0, m.Data, w * h * 3);
                return m;
            }
            if (gray8 == null || gray8.Length < w * h) throw new ArgumentException("frame buffer too small");
            var g = new Mat(h, w, MatType.CV_8UC1);
            Marshal.Copy(gray8, 0, g.Data, w * h);
            return g;
        }

        private static float[] ToFloats(Mat m)
        {
            using var c = m.Clone();   // Clone() is always continuous
            var data = new float[c.Rows * c.Cols];
            Marshal.Copy(c.Data, data, 0, data.Length);
            return data;
        }

        private static Mat ToDescMat(PicTemplate t)
        {
            var m = new Mat(t.Count, PicTemplate.DescDims, MatType.CV_32FC1);
            Marshal.Copy(t.Desc, 0, m.Data, t.Desc.Length);
            return m;
        }

        private static List<CamFrame> Pick(IReadOnlyList<CamFrame> frames, int max)
        {
            if (frames.Count <= max) return frames.ToList();
            var r = new List<CamFrame>(max);
            for (int i = 0; i < max; i++) r.Add(frames[(int)((long)i * frames.Count / max)]);
            return r;
        }
    }
}
