using System;
using System.Collections.Generic;
using System.Linq;

namespace PresenceGuard
{
    internal enum RejectKind { None, NoFace, LowQuality, TooSmall, Outlier, Error }

    /// <summary>User-facing reason the last enrollment failed (read by EnrollmentWindow). Null = show the generic text.</summary>
    internal static class EnrollmentDiag
    {
        public static volatile string? LastFailure;
    }

    /// <summary>
    /// Windows Hello IR cameras alternate lit / unlit (emitter-off) frames. Unlit frames have no usable face,
    /// so enrollment must not spend its attempts on them (same idea as the 0.6 x max filter in GuardController).
    /// </summary>
    internal sealed class EmitterFilter
    {
        private readonly Queue<double> _recent = new();

        public static double Mean(byte[] gray)
        {
            if (gray == null || gray.Length == 0) return 0;
            long sum = 0; int c = 0;
            for (int i = 0; i < gray.Length; i += 17) { sum += gray[i]; c++; }
            return c == 0 ? 0 : (double)sum / c;
        }

        /// <summary>True when the frame is as bright as the recent brightest ones (emitter on).</summary>
        public bool IsLit(byte[] gray)
        {
            double m = Mean(gray);
            _recent.Enqueue(m);
            while (_recent.Count > 10) _recent.Dequeue();
            return m >= 0.6 * _recent.Max();
        }
    }

    internal static class EnrollmentMath
    {
        public static string HintFor(RejectKind k) => k switch
        {
            RejectKind.NoFace => "Can't see your face - look at the camera",
            RejectKind.LowQuality => "Face the camera and keep still",
            RejectKind.TooSmall => "Move a little closer",
            RejectKind.Outlier => "Hold still and look at the screen",
            RejectKind.Error => "Face engine is slow - hang on",
            _ => ""
        };

        /// <summary>Mean of the unit-length embeddings (the old code summed raw vectors and called it Mean).</summary>
        public static float[] NormalizedMean(IReadOnlyList<float[]> s)
        {
            var m = new float[s[0].Length];
            foreach (var v in s)
            {
                if (v.Length != m.Length) continue;
                double n = 0;
                for (int i = 0; i < v.Length; i++) n += v[i] * v[i];
                if (n <= 0) continue;
                float inv = (float)(1.0 / Math.Sqrt(n));
                for (int i = 0; i < m.Length; i++) m[i] += v[i] * inv;
            }
            return m;
        }

        /// <summary>
        /// Only rejects clear outliers (another face / garbage) and only once there are enough samples,
        /// so a couple of poor early samples can't make every later frame fail.
        /// </summary>
        public static bool IsOutlier(float[] emb, IReadOnlyList<float[]> samples, float minCosine = 0.4f)
        {
            if (samples.Count < 5) return false;
            return FaceEngine.Cosine(emb, NormalizedMean(samples)) < minCosine;
        }
    }
}
