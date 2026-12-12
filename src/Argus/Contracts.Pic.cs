using System.Collections.Generic;

namespace PresenceGuard
{
    // PICTURE AUTH CONTRACT - shared between Part A (engine) and Part B (UI / wiring). Do not change.
    public sealed record PicResult(bool Matched, float Score, int FramesUsed, string Detail);

    public interface IPicAuth
    {
        bool HasEnrollment { get; }
        int ReferenceCount { get; }       // 0..3
        void Clear();
        bool EnrollFromFile(string path);                       // adds one reference view
        bool EnrollFromFrame(int width, int height, byte[]? bgr24, byte[] gray8);
        PicResult Evaluate(IReadOnlyList<CamFrame> frames);     // never throws
    }
}
