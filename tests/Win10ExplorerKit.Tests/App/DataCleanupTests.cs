// Checks owned runtime-data cleanup and preservation of unrelated files
using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Win10ExplorerKit.App;

namespace Win10ExplorerKit.Tests.App
{
    [TestClass]
    public class DataCleanupTests
    {
        /// <summary>
        /// Verifies uninstall removes recognized data and preserves unrelated files
        /// </summary>
        [TestMethod]
        public void RemovesOnlyOwnedRuntimeFiles()
        {
            string root = Path.Combine(Path.GetTempPath(), "Win10ExplorerKit.Tests", Guid.NewGuid().ToString("N"), "Win10ExplorerKit");
            Directory.CreateDirectory(Path.Combine(root, "logs"));
            File.WriteAllText(Path.Combine(root, "Config.ini"), "[General]\nLanguage=en");
            File.WriteAllText(Path.Combine(root, "logs", "application.log"), "sample");
            File.WriteAllText(Path.Combine(root, "future-setting.json"), "{}");
            File.WriteAllText(Path.Combine(root, "logs", "notes.log"), "keep");
            DataCleanup.Clean(root);
            Assert.IsFalse(File.Exists(Path.Combine(root, "Config.ini")));
            Assert.IsFalse(File.Exists(Path.Combine(root, "logs", "application.log")));
            Assert.IsTrue(File.Exists(Path.Combine(root, "future-setting.json")));
            Assert.IsTrue(File.Exists(Path.Combine(root, "logs", "notes.log")));
        }

        /// <summary>Removes interrupted configuration writes without requiring a log directory or touching lookalikes</summary>
        [TestMethod]
        public void RemovesOnlyExactConfigurationTemporaryFilesAtTheTopLevel()
        {
            string root = Path.Combine(Path.GetTempPath(), "Win10ExplorerKit.Tests", Guid.NewGuid().ToString("N"));
            string id = Guid.NewGuid().ToString("N");
            string[] owned = { "Config.ini." + id + ".tmp", "CONFIG.INI." + Guid.NewGuid().ToString("N").ToUpperInvariant() + ".TMP" };
            string[] unrelated = {
                "Config.ini.tmp", "Config.ini.backup.tmp", "Config." + id + ".tmp",
                "Other.ini." + id + ".tmp", "Config.ini." + Guid.NewGuid().ToString("D") + ".tmp",
                "Config.ini." + id.Substring(1) + ".tmp", "Config.ini." + id + "a.tmp",
                "Config.ini." + new string('z', 32) + ".tmp", "Config.ini." + id + ".tmp.bak"
            };
            Directory.CreateDirectory(Path.Combine(root, "nested"));
            try
            {
                foreach (string name in owned) File.WriteAllText(Path.Combine(root, name), "partial user configuration");
                foreach (string name in unrelated) File.WriteAllText(Path.Combine(root, name), "keep");
                string nested = Path.Combine(root, "nested", owned[0]);
                File.WriteAllText(nested, "keep nested data");
                string directory = Path.Combine(root, "Config.ini." + Guid.NewGuid().ToString("N") + ".tmp");
                Directory.CreateDirectory(directory);
                DataCleanup.Clean(root);
                DataCleanup.Clean(root);
                foreach (string name in owned) Assert.IsFalse(File.Exists(Path.Combine(root, name)), name);
                foreach (string name in unrelated) Assert.AreEqual("keep", File.ReadAllText(Path.Combine(root, name)), name);
                Assert.AreEqual("keep nested data", File.ReadAllText(nested));
                Assert.IsTrue(Directory.Exists(directory));
            }
            finally { Directory.Delete(root, true); }
        }

        /// <summary>
        /// Exercises byte-preserving migration and destination precedence
        /// </summary>
        [TestMethod]
        public void MigratesLegacyFilesWithoutOverwritingExistingData()
        {
            string root = Path.Combine(Path.GetTempPath(), "Win10ExplorerKit.Tests", Guid.NewGuid().ToString("N"));
            string source = Path.Combine(root, "legacy");
            string target = Path.Combine(root, "portable");
            Directory.CreateDirectory(Path.Combine(source, "logs"));
            byte[] ini = System.Text.Encoding.UTF8.GetBytes("; keep\r\n[Future]\r\nValue=中文\r\n");
            File.WriteAllBytes(Path.Combine(source, "Config.ini"), ini);
            File.WriteAllText(Path.Combine(source, "logs", "application.log"), "original log");
            LegacyStorage.Migrate(source, target);
            CollectionAssert.AreEqual(ini, File.ReadAllBytes(Path.Combine(target, "Config.ini")));
            Assert.AreEqual("original log", File.ReadAllText(Path.Combine(target, "logs", "application.log")));
            Assert.IsFalse(Directory.Exists(source));
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "Config.ini"), "another config");
            LegacyStorage.Migrate(source, target);
            CollectionAssert.AreEqual(ini, File.ReadAllBytes(Path.Combine(target, "Config.ini")));
            Assert.IsTrue(File.Exists(Path.Combine(source, "Config.ini")));
        }
    }
}
