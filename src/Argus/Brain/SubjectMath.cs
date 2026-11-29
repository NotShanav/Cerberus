using System;
using System.Collections.Generic;

namespace PresenceGuard
{
    /// <summary>One physical person/thing, after merging what the cameras report about the same spot.</summary>
    internal sealed class SubjectCluster
    {
        public Subject Best = null!;      // best non-owner member (or the owner member when Owner)
        public bool Owner;                // ANY member is the verified owner -> the whole cluster is the owner
        public bool HasFace, HasUnknownFace, Looking, HasMotion;   // computed from non-owner members only
        public float X => Best.X;
    }

    internal static class SubjectMath
    {
        public const float MergeDistance = 0.25f;

        public static int Rank(Subject s) => s.Kind == SubjectKind.Face ? (s.Who == Identity.Unknown ? 3 : 2) : 1;

        /// <summary>Merges subjects within ~0.25 X of each other (IR + RGB often report the same person twice).</summary>
        public static List<SubjectCluster> Cluster(IReadOnlyList<Subject>? subs)
        {
            var res = new List<SubjectCluster>();
            if (subs == null || subs.Count == 0) return res;
            var sorted = new List<Subject>(subs);
            sorted.Sort((a, b) => a.X.CompareTo(b.X));
            var groups = new List<List<Subject>>();
            float anchor = 0;
            foreach (var s in sorted)
            {
                if (groups.Count == 0 || Math.Abs(s.X - anchor) > MergeDistance) { groups.Add(new List<Subject>()); anchor = s.X; }
                groups[groups.Count - 1].Add(s);
            }
            foreach (var g in groups)
            {
                var c = new SubjectCluster();
                Subject? bestNon = null, anyOwner = null;
                foreach (var s in g)
                {
                    if (s.Who == Identity.Owner) { anyOwner ??= s; continue; }
                    if (bestNon == null || Rank(s) > Rank(bestNon) || (Rank(s) == Rank(bestNon) && s.Confidence > bestNon.Confidence)) bestNon = s;
                    if (s.Kind == SubjectKind.Face)
                    {
                        c.HasFace = true;
                        if (s.Who == Identity.Unknown) c.HasUnknownFace = true;
                        if (s.LookingAtScreen) c.Looking = true;
                    }
                    else c.HasMotion = true;
                }
                if (anyOwner != null)
                {
                    c.Owner = true; c.Best = anyOwner;
                    c.HasFace = c.HasUnknownFace = c.Looking = c.HasMotion = false;
                }
                else c.Best = bestNon ?? g[0];
                res.Add(c);
            }
            return res;
        }

        /// <summary>Best non-owner subject to look at (Unknown face > face > motion; highest confidence), or null.</summary>
        public static Subject? PickTarget(Observation? o)
        {
            if (o == null) return null;
            Subject? best = null;
            foreach (var c in Cluster(o.Subjects))
            {
                if (c.Owner) continue;
                var s = c.Best;
                if (best == null || Rank(s) > Rank(best) || (Rank(s) == Rank(best) && s.Confidence > best.Confidence)) best = s;
            }
            return best;
        }

        public static string Side(float x) => x < -0.33f ? "left" : x > 0.33f ? "right" : "center";
    }
}
