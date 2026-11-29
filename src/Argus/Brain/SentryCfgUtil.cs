using System;
using System.Text.Json;

namespace PresenceGuard
{
    internal static class SentryCfgUtil
    {
        /// <summary>Deep copy via JSON, so new SentryConfig properties from Part A are carried automatically.</summary>
        public static SentryConfig Clone(SentryConfig c)
        {
            try { return JsonSerializer.Deserialize<SentryConfig>(JsonSerializer.Serialize(c)) ?? new SentryConfig(); }
            catch { return new SentryConfig(); }
        }

        public static void SetMode(ISentryConfigStore store, ProtectMode m)
        {
            try
            {
                if (store.Current.Mode == m) return;
                var c = Clone(store.Current); c.Mode = m; store.Save(c);
            }
            catch { }
        }
    }
}
