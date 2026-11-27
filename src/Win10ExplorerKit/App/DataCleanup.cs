// Removes recognized runtime data without deleting unrelated installation-directory files
using System;
using System.IO;
using System.Globalization;
using System.Linq;

namespace Win10ExplorerKit.App
{
    internal static class DataCleanup
    {
        // Atomic configuration writes append a compact GUID and a temporary suffix
        private const string ConfigTemporaryPrefix = "Config.ini.";
        // Suffix used by interrupted atomic configuration writes
        private const string ConfigTemporarySuffix = ".tmp";
        // Compact GUIDs contain exactly 32 hexadecimal characters
        private const int ConfigTemporaryIdLength = 32;

        /// <summary>Deletes only recognized application data beside the executable</summary>
        /// <param name="directory">Program directory</param>
        public static void Clean(string directory)
        {
            if (!CanEnter(directory)) return;
            File.Delete(Path.Combine(directory, "Config.ini"));
            foreach (string file in Directory.EnumerateFiles(directory,
                ConfigTemporaryPrefix + "*" + ConfigTemporarySuffix, SearchOption.TopDirectoryOnly))
            {
                if (IsConfigTemporaryFile(Path.GetFileName(file)) &&
                    (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0) File.Delete(file);
            }
            File.Delete(Path.Combine(directory, FolderSession.FileName));
            File.Delete(Path.Combine(directory, FolderSession.FileName + ".tmp"));
            string logs = Path.Combine(directory, "logs");
            if (!CanEnter(logs)) return;
            foreach (string file in Directory.EnumerateFiles(logs, "*.log"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (name.Equals("application", StringComparison.OrdinalIgnoreCase) ||
                    DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out _)) File.Delete(file);
            }
            RemoveIfEmpty(logs);
        }

        /// <summary>Recognizes only temporary names emitted by atomic configuration writes</summary>
        /// <param name="name">Filename without its directory</param>
        /// <returns>Whether the filename contains the expected prefix, compact GUID and suffix</returns>
        private static bool IsConfigTemporaryFile(string name)
        {
            return name.Length == ConfigTemporaryPrefix.Length + ConfigTemporaryIdLength + ConfigTemporarySuffix.Length &&
                name.StartsWith(ConfigTemporaryPrefix, StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(ConfigTemporarySuffix, StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(name.Substring(ConfigTemporaryPrefix.Length, ConfigTemporaryIdLength), "N", out _);
        }

        /// <summary>Checks whether the directory exists and is not a link</summary>
        /// <param name="path">Directory to inspect</param>
        /// <returns>Whether ordinary children can be accessed</returns>
        internal static bool CanEnter(string path) => Directory.Exists(path) &&
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

        /// <summary>Retires a directory once its owned files have been removed</summary>
        /// <param name="path">Directory to inspect</param>
        internal static void RemoveIfEmpty(string path)
        {
            if (CanEnter(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
    }
}
