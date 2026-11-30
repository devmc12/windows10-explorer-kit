// Verifies menu snapshots cannot change UI language or mix translations during refreshes
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Win10ExplorerKit.Configuration;
using Win10ExplorerKit.Localization;
using Win10ExplorerKit.Windows.Explorer;

namespace Win10ExplorerKit.Tests.Windows
{
    [TestClass]
    public class ShellMenuLabelsTests
    {
        private string _directory;
        private string _path;

        /// <summary>Creates an isolated configuration location for read-only menu snapshots</summary>
        [TestInitialize]
        public void Initialize()
        {
            _directory = Path.Combine(Path.GetTempPath(), "Win10ExplorerKit.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _path = Path.Combine(_directory, "Config.ini");
        }

        /// <summary>Removes only this test's temporary directory</summary>
        [TestCleanup]
        public void Cleanup() => Directory.Delete(_directory, true);

        /// <summary>Reads saved menu language in the background without changing the UI or rewriting settings</summary>
        /// <returns>Completion after the isolated background read</returns>
        [TestMethod]
        public async Task BackgroundSnapshotPreservesUiLanguageAndFile()
        {
            string content = "[General]\nLanguage=en\n[Copy]\nEnabled=false\nHotkey=Alt+Shift+P\n[Future]\nValue=retained\n";
            File.WriteAllText(_path, content);
            TranslationService.UseLanguage("zh-CN");
            string uiText = TranslationService.T("settings.title");
            ShellMenuLabels labels = await Task.Run(() => ShellMenuLabels.Read(_path));
            Assert.AreEqual(uiText, TranslationService.T("settings.title"));
            Assert.AreEqual(content, File.ReadAllText(_path));
            Assert.IsFalse(labels.CopyEnabled);
            Assert.AreEqual("Copy path (Alt+Shift+P)", labels.CopyPaths);
            AssertLabelsLanguage(labels, "en");
        }

        /// <summary>Keeps each refresh in its captured language when a newer preference commits concurrently</summary>
        /// <returns>Completion after both old and new snapshots are inspected</returns>
        [TestMethod]
        public async Task ConcurrentLanguageChangeKeepsEachSnapshotConsistent()
        {
            File.WriteAllText(_path, "[General]\nLanguage=en\n[Copy]\nQuotePaths=true\n");
            TranslationService.UseLanguage("en");
            using (var captured = new ManualResetEventSlim())
            using (var resume = new ManualResetEventSlim())
            {
                Task<ShellMenuLabels> oldRead = Task.Run(() =>
                {
                    var labels = ShellMenuLabels.Read(_path);
                    captured.Set();
                    Assert.IsTrue(resume.Wait(5000));
                    return labels;
                });
                try
                {
                    Assert.IsTrue(captured.Wait(5000));
                    new ConfigStore(_path).Update(doc => doc.Set("General", "Language", "zh-CN"));
                    TranslationService.UseLanguage("zh-CN");
                }
                finally { resume.Set(); }
                AssertLabelsLanguage(await oldRead, "en");
                AssertLabelsLanguage(ShellMenuLabels.Read(_path), "zh-CN");
                Assert.AreEqual(TranslationService.TForLanguage("zh-CN", "settings.title"), TranslationService.T("settings.title"));
            }
        }

        /// <summary>Uses legacy defaults without creating configuration or accepting an invalid shortcut</summary>
        [TestMethod]
        public void MissingAndInvalidPreferencesUseSafeDefaults()
        {
            var missing = ShellMenuLabels.Read(_path);
            Assert.IsTrue(missing.CopyEnabled);
            Assert.AreEqual("Copy path (Ctrl+Shift+C)", missing.CopyPaths);
            Assert.IsFalse(File.Exists(_path));
            File.WriteAllText(_path, "[General]\nLanguage=unknown\n[Copy]\nEnabled=invalid\nHotkey=Ctrl+C\n");
            var invalid = ShellMenuLabels.Read(_path);
            Assert.IsTrue(invalid.CopyEnabled);
            Assert.AreEqual(missing.CopyPaths, invalid.CopyPaths);
            AssertLabelsLanguage(invalid, "en");
        }

        /// <summary>Checks every independent shell feature and permission action against one expected language</summary>
        /// <param name="labels">Captured menu labels</param><param name="language">Expected locale</param>
        private static void AssertLabelsLanguage(ShellMenuLabels labels, string language)
        {
            Assert.AreEqual(TranslationService.TForLanguage(language, "hash.menu"), labels.Hash);
            Assert.AreEqual(TranslationService.TForLanguage(language, "permissions.title"), labels.Permissions);
            Assert.AreEqual(TranslationService.TForLanguage(language, "permissions.deny"), labels.DenyPermissions);
            Assert.AreEqual(TranslationService.TForLanguage(language, "permissions.allow"), labels.AllowPermissions);
            Assert.AreEqual(TranslationService.TForLanguage(language, "permissions.manage"), labels.ManagePermissions);
            Assert.AreEqual(TranslationService.TForLanguage(language, "unlock.menu"), labels.Unlock);
        }
    }
}
