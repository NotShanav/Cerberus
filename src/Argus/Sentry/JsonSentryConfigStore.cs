using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PresenceGuard
{
    public sealed class JsonSentryConfigStore : ISentryConfigStore
    {
        private static readonly JsonSerializerOptions Opts = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly object _gate = new();
        private readonly string _path;
        private SentryConfig _cur = new();

        public SentryConfig Current { get { lock (_gate) return _cur; } }
        public event Action? Changed;

        public JsonSentryConfigStore()
        {
            _path = Path.Combine(AppPaths.Root, "sentry.json");
            var cfg = new SentryConfig();
            try
            {
                if (File.Exists(_path))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(_path));
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        // Per-property tolerance: one bad/unknown field only resets that field.
                        foreach (var p in typeof(SentryConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance))
                        {
                            if (!p.CanWrite) continue;
                            foreach (var el in doc.RootElement.EnumerateObject())
                            {
                                if (!string.Equals(el.Name, p.Name, StringComparison.OrdinalIgnoreCase)) continue;
                                try
                                {
                                    var v = JsonSerializer.Deserialize(el.Value.GetRawText(), p.PropertyType, Opts);
                                    if (v != null) p.SetValue(cfg, v);
                                }
                                catch { }
                                break;
                            }
                        }
                    }
                }
            }
            catch { cfg = new SentryConfig(); }
            Clamp(cfg);
            _cur = cfg;
        }

        public void Save(SentryConfig cfg)
        {
            if (cfg == null) return;
            lock (_gate)
            {
                Clamp(cfg);
                _cur = cfg;
                try
                {
                    Directory.CreateDirectory(AppPaths.Root);
                    var tmp = _path + ".tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, Opts));
                    File.Move(tmp, _path, true);
                }
                catch { /* stays in memory */ }
            }
            try { Changed?.Invoke(); } catch { }
        }

        private static void Clamp(SentryConfig c)
        {
            if (!Enum.IsDefined(typeof(ProtectMode), c.Mode)) c.Mode = ProtectMode.Sentry;
            if (!Enum.IsDefined(typeof(CamSource), c.Source)) c.Source = CamSource.Both;
            if (!Enum.IsDefined(typeof(EyeLayout), c.EyeLayout)) c.EyeLayout = EyeLayout.Center;
            c.AwayAfterSec = Math.Clamp(c.AwayAfterSec, 5, 3600);
            c.WatchAfterUnlockSec = Math.Clamp(c.WatchAfterUnlockSec, 0, 3600);
            c.Fps = Math.Clamp(c.Fps, 1, 30);
            c.MotionThreshold = float.IsNaN(c.MotionThreshold) ? 0.02f : Math.Clamp(c.MotionThreshold, 0.001f, 0.5f);
            c.PreRollSec = Math.Clamp(c.PreRollSec, 0, 30);
            c.PostRollSec = Math.Clamp(c.PostRollSec, 0, 300);
            c.MaxSessionMinutes = Math.Clamp(c.MaxSessionMinutes, 1, 240);
            c.MaxSessions = Math.Clamp(c.MaxSessions, 0, 10000);
            c.MaxTotalMB = Math.Clamp(c.MaxTotalMB, 0, 10_000_000);
            c.MaxAgeDays = Math.Clamp(c.MaxAgeDays, 0, 3650);
            c.LockAfterIntruderSec = Math.Clamp(c.LockAfterIntruderSec, 1, 600);
            c.EyeScrimPercent = Math.Clamp(c.EyeScrimPercent, 0, 90);
            c.EyeOpacityPercent = Math.Clamp(c.EyeOpacityPercent, 10, 100);
        }
    }
}
