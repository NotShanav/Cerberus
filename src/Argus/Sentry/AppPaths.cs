using System;
using System.IO;

namespace PresenceGuard
{
    /// <summary>Central data locations. Root = %AppData%\Cerberus. First access migrates face.dat + config.json from %AppData%\Argus once.</summary>
    public static class AppPaths
    {
        public static string Root { get; }
        public static string LegacyRoot { get; }
        public static string IncidentsDir { get; }
        public static string TempDir { get; }

        static AppPaths()
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Root = Path.Combine(appData, "Cerberus");
            LegacyRoot = Path.Combine(appData, "Argus");
            IncidentsDir = Path.Combine(Root, "incidents");
            TempDir = Path.Combine(local, "Cerberus", "tmp");
            try { Directory.CreateDirectory(Root); } catch { }
            try { Migrate(); } catch { }
        }

        private static void Migrate()
        {
            var oldFace = Path.Combine(LegacyRoot, "face.dat");
            var newFace = Path.Combine(Root, "face.dat");
            if (!File.Exists(oldFace) || File.Exists(newFace)) return;
            File.Copy(oldFace, newFace, false);
            var oldCfg = Path.Combine(LegacyRoot, "config.json");
            var newCfg = Path.Combine(Root, "config.json");
            if (File.Exists(oldCfg) && !File.Exists(newCfg)) File.Copy(oldCfg, newCfg, false);
        }

        /// <summary>Makes sure a folder exists; never throws.</summary>
        public static void Ensure(string dir) { try { Directory.CreateDirectory(dir); } catch { } }
    }
}
