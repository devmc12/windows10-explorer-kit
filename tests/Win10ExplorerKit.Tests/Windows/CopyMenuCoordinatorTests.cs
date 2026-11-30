// Exercises menu and configuration ordering with simulated verbs and isolated INI files
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Win10ExplorerKit.Configuration;
using Win10ExplorerKit.Windows.Explorer;

namespace Win10ExplorerKit.Tests.Windows
{
    [TestClass]
    public class CopyMenuCoordinatorTests
    {
        private string _directory;
        private string _path;
        private SettingsService _settings;

        /// <summary>Creates disabled preferences without touching application menus or personal data</summary>
        [TestInitialize]
        public void Initialize()
        {
            _directory = Path.Combine(Path.GetTempPath(), "Win10ExplorerKit.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _path = Path.Combine(_directory, "Config.ini");
            File.WriteAllText(_path, "[General]\nLanguage=en\n[Copy]\nQuotePaths=true\nEnabled=false\n");
            _settings = new SettingsService(_path, "en");
        }

        /// <summary>Removes only the directory created by this test</summary>
        [TestCleanup]
        public void Cleanup() => Directory.Delete(_directory, true);

        /// <summary>Prevents an older disabled snapshot from deleting a newly enabled menu</summary>
        /// <returns>Completion after both coordinated operations finish</returns>
        [TestMethod]
        public async Task OldRefreshCannotDeleteNewlyEnabledMenu()
        {
            bool menuPresent = false;
            int reads = 0;
            using (var snapshotRead = new ManualResetEventSlim())
            using (var releaseRefresh = new ManualResetEventSlim())
            {
                var coordinator = new CopyMenuCoordinator(value => menuPresent = value, () =>
                {
                    bool enabled = new ConfigStore(_path).Read().GetBoolean("Copy", "Enabled", true);
                    if (Interlocked.Increment(ref reads) == 1)
                    {
                        snapshotRead.Set();
                        Assert.IsTrue(releaseRefresh.Wait(5000));
                    }
                    if (!enabled) menuPresent = false;
                });
                Task refresh = Task.Run(coordinator.RefreshLabels);
                Task enable = Task.CompletedTask;
                try
                {
                    Assert.IsTrue(snapshotRead.Wait(5000));
                    enable = coordinator.SetEnabledAsync(_settings, true);
                    Assert.IsFalse(enable.IsCompleted);
                }
                finally
                {
                    releaseRefresh.Set();
                    await Task.WhenAll(refresh, enable);
                }
                Assert.IsTrue(new SettingsService(_path, "en").CopyEnabled);
                Assert.IsTrue(menuPresent);
            }
        }

        /// <summary>Keeps refreshes outside the interval between menu creation and configuration persistence</summary>
        /// <returns>Completion after a delayed write and concurrent refresh</returns>
        [TestMethod]
        public async Task RefreshWaitsForPendingPreferenceCommit()
        {
            bool menuPresent = false;
            int staleReads = 0;
            using (var locked = new ManualResetEventSlim())
            using (var releaseWrite = new ManualResetEventSlim())
            using (var menuCreated = new ManualResetEventSlim())
            {
                Task blocker = Task.Run(() => new ConfigStore(_path).Update(document =>
                {
                    locked.Set();
                    Assert.IsTrue(releaseWrite.Wait(5000));
                }));
                var coordinator = new CopyMenuCoordinator(value => { menuPresent = value; menuCreated.Set(); }, () =>
                {
                    if (!new ConfigStore(_path).Read().GetBoolean("Copy", "Enabled", true))
                    { Interlocked.Increment(ref staleReads); menuPresent = false; }
                });
                Task enable = Task.CompletedTask, refresh = Task.CompletedTask;
                try
                {
                    Assert.IsTrue(locked.Wait(5000));
                    enable = coordinator.SetEnabledAsync(_settings, true);
                    Assert.IsTrue(menuCreated.Wait(5000));
                    refresh = Task.Run(coordinator.RefreshLabels);
                    Assert.IsFalse(enable.IsCompleted);
                }
                finally
                {
                    releaseWrite.Set();
                    await Task.WhenAll(blocker, enable, refresh);
                }
                Assert.AreEqual(0, staleReads);
                Assert.IsTrue(menuPresent);
                Assert.IsTrue(new SettingsService(_path, "en").CopyEnabled);
            }
        }

        /// <summary>Restores menu state when the atomic INI replacement fails and releases waiting operations</summary>
        /// <returns>Completion after rollback and a successful retry</returns>
        [TestMethod]
        public async Task FailedSaveRollsBackMenuAndAllowsRetry()
        {
            bool menuPresent = false;
            var coordinator = new CopyMenuCoordinator(value => menuPresent = value, () => { });
            using (var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read))
                await Assert.ThrowsExceptionAsync<IOException>(() => coordinator.SetEnabledAsync(_settings, true));
            Assert.IsFalse(menuPresent);
            Assert.IsFalse(_settings.CopyEnabled);
            Assert.IsFalse(new SettingsService(_path, "en").CopyEnabled);
            await coordinator.SetEnabledAsync(_settings, true);
            Assert.IsTrue(menuPresent);
            Assert.IsTrue(new SettingsService(_path, "en").CopyEnabled);
        }

        /// <summary>Applies the queued shortcut after an old refresh finishes, including a failed old refresh</summary>
        /// <param name="failOlderRefresh">Whether the previous refresh fails after reading its snapshot</param>
        /// <returns>Completion after final labels reflect the saved shortcut</returns>
        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ShutdownRefreshUsesFinalSavedShortcut(bool failOlderRefresh)
        {
            int refreshes = 0;
            string visibleLabel = null;
            var allowSave = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var oldSnapshotRead = new ManualResetEventSlim())
            using (var releaseOldRefresh = new ManualResetEventSlim())
            {
                var coordinator = new CopyMenuCoordinator(_ => { }, () =>
                {
                    var labels = ShellMenuLabels.Read(_path);
                    if (Interlocked.Increment(ref refreshes) == 1)
                    {
                        oldSnapshotRead.Set();
                        Assert.IsTrue(releaseOldRefresh.Wait(5000));
                        if (failOlderRefresh) throw new IOException("Simulated refresh failure");
                    }
                    visibleLabel = labels.CopyPaths;
                });
                Task pendingRefresh = Task.Run(coordinator.RefreshLabels);
                Task preferences = Task.Run(async () =>
                {
                    await allowSave.Task;
                    await _settings.SetCopyOptionsAsync(hotkey: "Ctrl+Alt+Shift+F11");
                });
                Task completion = coordinator.CompleteAsync(preferences, pendingRefresh);
                try
                {
                    Assert.IsTrue(oldSnapshotRead.Wait(5000));
                    Assert.IsFalse(completion.IsCompleted);
                    allowSave.SetResult(true);
                    await preferences;
                    Assert.IsFalse(completion.IsCompleted);
                }
                finally
                {
                    allowSave.TrySetResult(true);
                    releaseOldRefresh.Set();
                    await completion;
                }
                Assert.AreEqual(2, refreshes);
                Assert.AreEqual("Copy path (Ctrl+Alt+Shift+F11)", visibleLabel);
            }
        }
    }
}
