using System.Collections.Generic;

namespace PresenceGuard
{
    /// <summary>One detected face. Rect + landmarks are in ORIGINAL frame pixels. Landmarks = 10 floats: right-eye(x,y), left-eye(x,y), nose, mouth corner 1, mouth corner 2 (YuNet order, image space).</summary>
    public sealed record DetectedFace(float X, float Y, float W, float H, float[] Landmarks, float Score, float[]? Embedding);

    /// <summary>Extra engine capability (kept out of the locked IFaceEngine contract). FaceEngine implements it.</summary>
    public interface IMultiFaceEngine
    {
        /// <summary>Every face in the frame. Pass bgr24 for RGB frames, null for IR (gray is normalised like the IR enrollment path). Never throws.</summary>
        IReadOnlyList<DetectedFace> DetectFaces(int width, int height, byte[] gray8, byte[]? bgr24, bool computeEmbeddings);
    }
}
