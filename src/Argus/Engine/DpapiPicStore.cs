using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PresenceGuard
{
    /// <summary>One enrolled reference view: only feature points + SIFT descriptors, never the picture itself.</summary>
    public sealed class PicTemplate
    {
        public const int DescDims = 128;
        public int Width { get; init; }      // size of the normalized image the features were taken from
        public int Height { get; init; }
        public float[] Xs { get; init; } = Array.Empty<float>();
        public float[] Ys { get; init; } = Array.Empty<float>();
        public float[] Desc { get; init; } = Array.Empty<float>();   // Count * DescDims, row-major
        public int Count => Xs.Length;
    }

    /// <summary>DPAPI (current user) protected store for the enrolled picture features: %AppData%\Cerberus\pic.dat</summary>
    public sealed class DpapiPicStore
    {
        private const int Version = 1, MaxViews = 8, MaxPoints = 20000;
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("PresenceGuard.pic.v1");
        private readonly string _path;
        private readonly object _lock = new();

        public DpapiPicStore() : this("pic.dat") { }
        public DpapiPicStore(string fileName) { _path = Path.Combine(AppPaths.Root, fileName); }

        public IReadOnlyList<PicTemplate> Load()
        {
            lock (_lock)
            {
                var list = new List<PicTemplate>();
                try
                {
                    if (!File.Exists(_path)) return list;
                    var plain = ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser);
                    using var br = new BinaryReader(new MemoryStream(plain));
                    if (br.ReadInt32() != Version) return new List<PicTemplate>();
                    int views = br.ReadInt32();
                    if (views < 0 || views > MaxViews) return new List<PicTemplate>();
                    for (int v = 0; v < views; v++)
                    {
                        int w = br.ReadInt32(), h = br.ReadInt32(), n = br.ReadInt32(), dims = br.ReadInt32();
                        if (w <= 0 || h <= 0 || n < 0 || n > MaxPoints || dims != PicTemplate.DescDims) return new List<PicTemplate>();
                        long need = (long)n * (2 + dims) * 4;
                        if (br.BaseStream.Length - br.BaseStream.Position < need) return new List<PicTemplate>();
                        var xs = new float[n]; var ys = new float[n]; var desc = new float[n * dims];
                        for (int i = 0; i < n; i++) xs[i] = br.ReadSingle();
                        for (int i = 0; i < n; i++) ys[i] = br.ReadSingle();
                        for (int i = 0; i < desc.Length; i++) desc[i] = br.ReadSingle();
                        list.Add(new PicTemplate { Width = w, Height = h, Xs = xs, Ys = ys, Desc = desc });
                    }
                    return list;
                }
                catch { return new List<PicTemplate>(); }
            }
        }

        /// <returns>true when the file was written.</returns>
        public bool Save(IReadOnlyList<PicTemplate> views)
        {
            lock (_lock)
            {
                try
                {
                    if (views == null || views.Count == 0) { Clear(); return true; }
                    using var ms = new MemoryStream();
                    using (var bw = new BinaryWriter(ms, Encoding.UTF8, true))
                    {
                        bw.Write(Version);
                        bw.Write(views.Count);
                        foreach (var t in views)
                        {
                            bw.Write(t.Width); bw.Write(t.Height); bw.Write(t.Count); bw.Write(PicTemplate.DescDims);
                            foreach (var x in t.Xs) bw.Write(x);
                            foreach (var y in t.Ys) bw.Write(y);
                            foreach (var d in t.Desc) bw.Write(d);
                        }
                    }
                    var enc = ProtectedData.Protect(ms.ToArray(), Entropy, DataProtectionScope.CurrentUser);
                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                    var tmp = _path + ".tmp";
                    File.WriteAllBytes(tmp, enc);
                    File.Move(tmp, _path, true);
                    return true;
                }
                catch { return false; }
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                try { if (File.Exists(_path)) File.Delete(_path); } catch { }
            }
        }
    }
}
