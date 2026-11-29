using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PresenceGuard
{
    internal sealed class MetaMarker
    {
        public DateTime Utc { get; set; }
        public string Text { get; set; } = "";
    }

    internal sealed class IncidentMeta
    {
        public string Id { get; set; } = "";
        public DateTime Start { get; set; }          // UTC
        public DateTime? End { get; set; }           // UTC
        public string Reason { get; set; } = "";
        public bool Pinned { get; set; }
        public bool Encrypted { get; set; }
        public List<MetaMarker> Markers { get; set; } = new();
        public List<string> Cameras { get; set; } = new();
    }

    /// <summary>
    /// Incident folders under %AppData%\Cerberus\incidents\&lt;id&gt;\ : meta.json, thumb.jpg, ir.avi / rgb.avi (or *.avi.enc + key.bin).
    /// </summary>
    public sealed class IncidentStore : IIncidentStore
    {
        private const int ChunkSize = 1 << 20;
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Cerberus.clip.v1");
        private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

        private readonly ISentryConfigStore _cfg;
        private readonly IActivityLog _log;
        private readonly object _io = new();
        private readonly HashSet<string> _live = new();
        private readonly string _root = AppPaths.IncidentsDir;

        public event Action? Changed;

        public IncidentStore(ISentryConfigStore cfg, IActivityLog log)
        {
            _cfg = cfg; _log = log;
            AppPaths.Ensure(_root);
            AppPaths.Ensure(AppPaths.TempDir);
            Task.Run(() =>
            {
                try
                {
                    CleanTemp();
                    Recover();
                    if (_cfg.Current.ApplyRetentionOnStart) ApplyRetention();
                }
                catch (Exception ex) { _log.Add(LogKind.Warning, "Incident store startup: " + ex.Message); }
            });
        }

        // ------------------------------------------------------------------ helpers
        private static string Safe(string id) => Path.GetFileName(id ?? "");
        public string FolderOf(string id) => Path.Combine(_root, Safe(id));
        private static string MetaPath(string folder) => Path.Combine(folder, "meta.json");
        private void Raise() { try { Changed?.Invoke(); } catch { } }

        private static IncidentMeta? ReadMeta(string folder)
        {
            try
            {
                var p = MetaPath(folder);
                if (!File.Exists(p)) return null;
                var m = JsonSerializer.Deserialize<IncidentMeta>(File.ReadAllText(p), Opts);
                if (m == null) return null;
                if (string.IsNullOrEmpty(m.Id)) m.Id = Path.GetFileName(folder);
                return m;
            }
            catch { return null; }
        }

        private static void WriteMeta(string folder, IncidentMeta m)
        {
            Directory.CreateDirectory(folder);
            var p = MetaPath(folder);
            var tmp = p + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(m, Opts));
            File.Move(tmp, p, true);
        }

        private static long FolderBytes(string folder)
        {
            try { return new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
            catch { return 0; }
        }

        private static int ClipCount(string folder)
        {
            try { return Directory.EnumerateFiles(folder).Count(f => f.EndsWith(".avi", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".avi.enc", StringComparison.OrdinalIgnoreCase)); }
            catch { return 0; }
        }

        private IncidentInfo ToInfo(string folder, IncidentMeta m) =>
            new(m.Id, m.Start.ToLocalTime(), m.End?.ToLocalTime(), m.Reason, m.Pinned, ClipCount(folder), FolderBytes(folder), folder);

        // ------------------------------------------------------------------ recorder API (internal)
        internal string NewId()
        {
            var baseId = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            var id = baseId; int n = 2;
            lock (_io) { while (Directory.Exists(FolderOf(id))) id = baseId + "_" + n++; }
            return id;
        }

        internal void Create(string id, string reason, bool encrypted)
        {
            lock (_io)
            {
                _live.Add(id);
                try
                {
                    WriteMeta(FolderOf(id), new IncidentMeta { Id = id, Start = DateTime.UtcNow, Reason = reason, Encrypted = encrypted });
                }
                catch (Exception ex) { _log.Add(LogKind.Error, "Cannot create incident folder: " + ex.Message); }
            }
            Raise();
        }

        internal void Update(string id, Action<IncidentMeta> change)
        {
            lock (_io)
            {
                try
                {
                    var f = FolderOf(id);
                    var m = ReadMeta(f) ?? new IncidentMeta { Id = id, Start = DateTime.UtcNow };
                    change(m);
                    WriteMeta(f, m);
                }
                catch (Exception ex) { _log.Add(LogKind.Warning, "Incident meta update failed: " + ex.Message); }
            }
        }

        internal void EndLive(string id) { lock (_io) _live.Remove(id); }

        internal IncidentInfo? Info(string id)
        {
            var f = FolderOf(id);
            var m = ReadMeta(f);
            return m == null ? null : ToInfo(f, m);
        }

        // ------------------------------------------------------------------ public API
        public IReadOnlyList<IncidentInfo> List()
        {
            var res = new List<IncidentInfo>();
            try
            {
                if (!Directory.Exists(_root)) return res;
                foreach (var d in Directory.EnumerateDirectories(_root))
                {
                    var m = ReadMeta(d);
                    if (m != null) res.Add(ToInfo(d, m));
                }
            }
            catch { }
            res.Sort((a, b) => b.StartLocal.CompareTo(a.StartLocal));
            return res;
        }

        public void SetPinned(string id, bool pinned)
        {
            Update(id, m => m.Pinned = pinned);
            Raise();
        }

        public void Delete(string id)
        {
            bool ok = false;
            lock (_io)
            {
                if (_live.Contains(id)) return;
                ok = DeleteFolder(id);
            }
            if (ok) Raise();
        }

        public void DeleteAll(bool includePinned)
        {
            bool any = false;
            lock (_io)
            {
                try
                {
                    foreach (var d in Directory.EnumerateDirectories(_root).ToList())
                    {
                        var id = Path.GetFileName(d);
                        if (_live.Contains(id)) continue;
                        var m = ReadMeta(d);
                        if (m != null && m.Pinned && !includePinned) continue;
                        any |= DeleteFolder(id);
                    }
                }
                catch { }
            }
            if (any) Raise();
        }

        private bool DeleteFolder(string id)
        {
            try
            {
                var f = FolderOf(id);
                if (Directory.Exists(f)) Directory.Delete(f, true);
                try
                {
                    foreach (var t in Directory.EnumerateFiles(AppPaths.TempDir, Safe(id) + "__*")) { try { File.Delete(t); } catch { } }
                }
                catch { }
                return true;
            }
            catch (Exception ex) { _log.Add(LogKind.Warning, "Could not delete incident " + id + ": " + ex.Message); return false; }
        }

        public IReadOnlyList<IncidentMarker> MarkersOf(string id)
        {
            var m = ReadMeta(FolderOf(id));
            if (m == null) return new List<IncidentMarker>();
            return m.Markers.Select(x => new IncidentMarker(x.Utc, x.Text)).ToList();
        }

        public IReadOnlyList<string> ClipsOf(string id)
        {
            var res = new List<string>();
            try
            {
                var f = FolderOf(id);
                if (!Directory.Exists(f)) return res;
                foreach (var p in Directory.EnumerateFiles(f, "*.avi").OrderBy(x => x)) res.Add(p);
                var enc = Directory.EnumerateFiles(f, "*.avi.enc").OrderBy(x => x).ToList();
                if (enc.Count == 0) return res;
                var key = LoadKey(f);
                if (key == null) return res;
                AppPaths.Ensure(AppPaths.TempDir);
                foreach (var e in enc)
                {
                    var name = Path.GetFileName(e);
                    var tmp = Path.Combine(AppPaths.TempDir, Safe(id) + "__" + name.Substring(0, name.Length - 4));
                    try
                    {
                        if (!(File.Exists(tmp) && new FileInfo(tmp).Length > 0 && File.GetLastWriteTimeUtc(tmp) >= File.GetLastWriteTimeUtc(e)))
                            DecryptFile(e, tmp, key);
                        res.Add(tmp);
                    }
                    catch (Exception ex) { _log.Add(LogKind.Warning, "Cannot decrypt clip: " + ex.Message); }
                }
            }
            catch { }
            return res;
        }

        public void CleanTemp()
        {
            try
            {
                if (!Directory.Exists(AppPaths.TempDir)) return;
                foreach (var t in Directory.EnumerateFiles(AppPaths.TempDir)) { try { File.Delete(t); } catch { } }
            }
            catch { }
        }

        // ------------------------------------------------------------------ retention
        public void ApplyRetention()
        {
            bool changed = false;
            try
            {
                var c = _cfg.Current;
                lock (_io)
                {
                    if (!Directory.Exists(_root)) return;
                    var sessions = new List<(string Id, string Folder, IncidentMeta M, long Bytes)>();
                    foreach (var d in Directory.EnumerateDirectories(_root).ToList())
                    {
                        var id = Path.GetFileName(d);
                        if (_live.Contains(id)) { var lm = ReadMeta(d); if (lm != null) sessions.Add((id, d, lm, FolderBytes(d))); continue; }
                        var m = ReadMeta(d);
                        if (m == null) { changed |= DeleteFolder(id); continue; }   // half-written folder from a crash
                        sessions.Add((id, d, m, FolderBytes(d)));
                    }

                    bool Deletable(IncidentMeta m, string id) => !m.Pinned && !_live.Contains(id);
                    sessions.Sort((a, b) => a.M.Start.CompareTo(b.M.Start));   // oldest first

                    if (c.MaxAgeDays > 0)
                    {
                        var cutoff = DateTime.UtcNow.AddDays(-c.MaxAgeDays);
                        foreach (var s in sessions.ToList())
                            if (Deletable(s.M, s.Id) && s.M.Start < cutoff && DeleteFolder(s.Id)) { sessions.Remove(s); changed = true; }
                    }
                    if (c.MaxSessions > 0)
                    {
                        while (sessions.Count(s => !s.M.Pinned) > c.MaxSessions)
                        {
                            var victim = sessions.FirstOrDefault(s => Deletable(s.M, s.Id));
                            if (victim.Id == null) break;
                            if (DeleteFolder(victim.Id)) changed = true;
                            sessions.Remove(victim);
                        }
                    }
                    if (c.MaxTotalMB > 0)
                    {
                        long limit = (long)c.MaxTotalMB * 1024 * 1024;
                        while (sessions.Sum(s => s.Bytes) > limit)
                        {
                            var victim = sessions.FirstOrDefault(s => Deletable(s.M, s.Id));
                            if (victim.Id == null) break;
                            if (DeleteFolder(victim.Id)) changed = true;
                            sessions.Remove(victim);
                        }
                    }
                }
            }
            catch (Exception ex) { _log.Add(LogKind.Warning, "Retention failed: " + ex.Message); }
            if (changed) Raise();
        }

        // ------------------------------------------------------------------ crash recovery
        private void Recover()
        {
            lock (_io)
            {
                if (!Directory.Exists(_root)) return;
                foreach (var d in Directory.EnumerateDirectories(_root).ToList())
                {
                    var id = Path.GetFileName(d);
                    if (_live.Contains(id)) continue;
                    var m = ReadMeta(d);
                    if (m == null) continue;                       // orphan: retention removes it
                    try
                    {
                        if (m.End == null)
                        {
                            var newest = new DirectoryInfo(d).EnumerateFiles().Select(x => x.LastWriteTimeUtc).DefaultIfEmpty(m.Start).Max();
                            m.End = newest < m.Start ? m.Start : newest;
                            WriteMeta(d, m);
                        }
                        if (m.Encrypted) EncryptFolder(d);
                    }
                    catch { }
                }
            }
        }

        // ------------------------------------------------------------------ encryption
        internal void EncryptIncident(string id)
        {
            lock (_io)
            {
                try { EncryptFolder(FolderOf(id)); }
                catch (Exception ex) { _log.Add(LogKind.Error, "Clip encryption failed: " + ex.Message); }
            }
        }

        private void EncryptFolder(string folder)
        {
            var plain = Directory.EnumerateFiles(folder, "*.avi").ToList();
            if (plain.Count == 0) return;
            var key = LoadKey(folder);
            if (key == null)
            {
                key = RandomNumberGenerator.GetBytes(32);
                var wrapped = ProtectedData.Protect(key, Entropy, DataProtectionScope.CurrentUser);
                File.WriteAllBytes(Path.Combine(folder, "key.bin"), wrapped);
            }
            foreach (var p in plain)
            {
                var dst = p + ".enc";
                try
                {
                    EncryptFile(p, dst, key);
                    File.Delete(p);
                }
                catch (Exception ex)
                {
                    try { if (File.Exists(dst)) File.Delete(dst); } catch { }
                    _log.Add(LogKind.Error, "Encrypt " + Path.GetFileName(p) + " failed: " + ex.Message);
                }
            }
        }

        private static byte[]? LoadKey(string folder)
        {
            try
            {
                var kp = Path.Combine(folder, "key.bin");
                if (!File.Exists(kp)) return null;
                return ProtectedData.Unprotect(File.ReadAllBytes(kp), Entropy, DataProtectionScope.CurrentUser);
            }
            catch { return null; }
        }

        private static int ReadFull(Stream s, byte[] buf, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buf, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        // Format: "CBE1" | 8-byte nonce prefix | int32 chunk size | repeat { ciphertext(chunk) | 16-byte tag }.  Nonce = prefix + chunk counter.
        private static void EncryptFile(string src, string dst, byte[] key)
        {
            var prefix = RandomNumberGenerator.GetBytes(8);
            using var aes = new AesGcm(key, 16);
            using var fi = File.OpenRead(src);
            using var fo = File.Create(dst);
            fo.Write(Encoding.ASCII.GetBytes("CBE1"));
            fo.Write(prefix);
            fo.Write(BitConverter.GetBytes(ChunkSize));
            var buf = new byte[ChunkSize]; var ct = new byte[ChunkSize]; var tag = new byte[16];
            var nonce = new byte[12]; Buffer.BlockCopy(prefix, 0, nonce, 0, 8);
            uint idx = 0;
            while (true)
            {
                int n = ReadFull(fi, buf, ChunkSize);
                if (n == 0) break;
                BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(8), idx++);
                aes.Encrypt(nonce, buf.AsSpan(0, n), ct.AsSpan(0, n), tag);
                fo.Write(ct, 0, n);
                fo.Write(tag, 0, 16);
                if (n < ChunkSize) break;
            }
        }

        private static void DecryptFile(string src, string dst, byte[] key)
        {
            using var aes = new AesGcm(key, 16);
            using var fi = File.OpenRead(src);
            var head = new byte[16];
            if (ReadFull(fi, head, 16) != 16 || Encoding.ASCII.GetString(head, 0, 4) != "CBE1") throw new InvalidDataException("bad header");
            int chunk = BitConverter.ToInt32(head, 12);
            if (chunk <= 0 || chunk > 64 * 1024 * 1024) throw new InvalidDataException("bad chunk size");
            var nonce = new byte[12]; Buffer.BlockCopy(head, 4, nonce, 0, 8);
            var tmp = dst + ".part";
            using (var fo = File.Create(tmp))
            {
                var ct = new byte[chunk + 16]; var plain = new byte[chunk];
                uint idx = 0;
                while (true)
                {
                    int n = ReadFull(fi, ct, chunk + 16);
                    if (n == 0) break;
                    if (n < 16) throw new InvalidDataException("truncated");
                    int pl = n - 16;
                    BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(8), idx++);
                    aes.Decrypt(nonce, ct.AsSpan(0, pl), ct.AsSpan(pl, 16), plain.AsSpan(0, pl));
                    fo.Write(plain, 0, pl);
                    if (n < chunk + 16) break;
                }
            }
            File.Move(tmp, dst, true);
        }
    }
}
