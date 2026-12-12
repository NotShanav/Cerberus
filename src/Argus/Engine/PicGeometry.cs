using System;

namespace PresenceGuard
{
    /// <summary>
    /// Pure-math sanity check for the homography found by RANSAC. A real picture held up to the camera maps the
    /// reference rectangle to a convex, non-mirrored quad of sensible size and shape; random feature coincidences
    /// usually produce a twisted, mirrored, tiny or hugely stretched one.
    /// </summary>
    public static class PicGeometry
    {
        public const double MinAreaRatio = 0.005;   // quad area / frame area
        public const double MaxAreaRatio = 4.0;     // may extend past the frame when the picture is held very close
        public const double MaxEdgeRatio = 4.0;     // opposite edges (perspective)
        public const double MaxAspectDistortion = 3.0;

        /// <param name="h">3x3 homography, row-major, mapping reference pixels -> frame pixels.</param>
        public static bool IsPlausible(double[] h, int refW, int refH, int frameW, int frameH)
        {
            if (h == null || h.Length != 9 || refW <= 0 || refH <= 0 || frameW <= 0 || frameH <= 0) return false;
            foreach (var v in h) if (double.IsNaN(v) || double.IsInfinity(v)) return false;

            var cx = new double[] { 0, refW, refW, 0 };
            var cy = new double[] { 0, 0, refH, refH };
            var qx = new double[4];
            var qy = new double[4];
            int sign = 0;
            for (int i = 0; i < 4; i++)
            {
                double w = h[6] * cx[i] + h[7] * cy[i] + h[8];
                if (Math.Abs(w) < 1e-9) return false;
                int s = w > 0 ? 1 : -1;
                if (sign == 0) sign = s; else if (s != sign) return false;   // corner behind the camera plane
                qx[i] = (h[0] * cx[i] + h[1] * cy[i] + h[2]) / w;
                qy[i] = (h[3] * cx[i] + h[4] * cy[i] + h[5]) / w;
            }

            // convex and not mirrored: every turn has the same (positive, image coordinates) orientation
            for (int i = 0; i < 4; i++)
            {
                int j = (i + 1) % 4, k = (i + 2) % 4;
                double cross = (qx[j] - qx[i]) * (qy[k] - qy[j]) - (qy[j] - qy[i]) * (qx[k] - qx[j]);
                if (cross <= 0) return false;
            }

            double area = 0;
            for (int i = 0; i < 4; i++)
            {
                int j = (i + 1) % 4;
                area += qx[i] * qy[j] - qx[j] * qy[i];
            }
            area = Math.Abs(area) * 0.5;
            double ratio = area / ((double)frameW * frameH);
            if (ratio < MinAreaRatio || ratio > MaxAreaRatio) return false;

            double e0 = Dist(qx[0], qy[0], qx[1], qy[1]), e1 = Dist(qx[1], qy[1], qx[2], qy[2]);
            double e2 = Dist(qx[2], qy[2], qx[3], qy[3]), e3 = Dist(qx[3], qy[3], qx[0], qy[0]);
            if (Math.Min(Math.Min(e0, e1), Math.Min(e2, e3)) < 1e-6) return false;
            if (Math.Max(e0 / e2, e2 / e0) > MaxEdgeRatio || Math.Max(e1 / e3, e3 / e1) > MaxEdgeRatio) return false;

            double aspect = ((e0 + e2) / 2) / ((e1 + e3) / 2);
            double refAspect = (double)refW / refH;
            double distortion = aspect / refAspect;
            return distortion >= 1.0 / MaxAspectDistortion && distortion <= MaxAspectDistortion;
        }

        private static double Dist(double x0, double y0, double x1, double y1)
            => Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
    }
}
