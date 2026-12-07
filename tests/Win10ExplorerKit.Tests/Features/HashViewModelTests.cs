using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Win10ExplorerKit.Configuration;
using Win10ExplorerKit.UI.ViewModels;
namespace Win10ExplorerKit.Tests.Features
{
    [TestClass]
    public sealed class HashViewModelTests
    {
        /// <summary>Clears all three tools after a pending scan unwinds and keeps them reusable</summary>
        /// <returns>Completion of the isolated dispatcher scenario</returns>
        [TestMethod]
        public Task ClosingWindowClearsToolsAfterCancellation() => Run(async (model, directory, copied) =>
        {
            string file = Path.Combine(directory, "input.txt");
            File.WriteAllText(file, "fixture");
            model.AddPaths(new[] { file });
            await WaitFor(() => !model.IsBusy && model.Rows.Count == 1);
            var permissions = new PermissionViewModel(_ => { });
            permissions.AddPaths(new[] { file });
            var finished = new TaskCompletionSource<Win10ExplorerKit.Features.Unlocking.UnlockReport>();
            bool canceled = false;
            var unlock = new UnlockViewModel(_ => { }, (request, progress, token) =>
            {
                token.Register(() => canceled = true);
                return finished.Task;
            });
            unlock.AddPaths(new[] { file });
            Task clear = ToolListLifetime.ClearAsync(model, permissions, unlock);
            Assert.IsTrue(canceled);
            Assert.IsFalse(clear.IsCompleted);
            Assert.AreEqual(1, permissions.Rows.Count);
            finished.SetResult(new Win10ExplorerKit.Features.Unlocking.UnlockReport());
            await clear;
            Assert.AreEqual(0, model.Rows.Count);
            Assert.AreEqual(0, permissions.Rows.Count);
            Assert.AreEqual(0, unlock.Rows.Count);
            Assert.AreEqual(0, unlock.Processes.Count);
            Assert.IsTrue(permissions.CanEdit);
            Assert.IsTrue(unlock.CanEdit);
            permissions.AddPaths(new[] { file });
            Assert.AreEqual(1, permissions.Rows.Count);
            model.AddPaths(new[] { file });
            await WaitFor(() => !model.IsBusy && model.Rows.Count == 1);
        });

        /// <summary>Does not lose a clear request while an algorithm change is awaiting its workers</summary>
        /// <returns>Completion of the isolated dispatcher scenario</returns>
        [TestMethod]
        public Task ClosingWindowWaitsForHashTransition() => Run(async (model, directory, copied) =>
        {
            string file = Path.Combine(directory, "transition.txt");
            File.WriteAllText(file, "fixture");
            model.AddPaths(new[] { file });
            Task change = model.ChangeAsync(false, "MD5");
            Task clear = model.ClearForWindowAsync();
            await Task.WhenAll(change, clear);
            Assert.AreEqual(0, model.Rows.Count);
            Assert.IsFalse(model.CanClear);
            Assert.IsFalse(model.IsBusy);
        });

        /// <summary>Preserves list retention defaults and unrelated configuration across saves</summary>
        /// <returns>Completion of isolated preference persistence</returns>
        [TestMethod]
        public async Task ListRetentionDefaultsAndPersistence()
        {
            string directory = Path.Combine(Path.GetTempPath(), "ExplorerKitRetention-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string path = Path.Combine(directory, "Config.ini");
                File.WriteAllText(path, "[Future]\nValue=retained\n");
                var settings = new SettingsService(path, "en");
                Assert.IsTrue(settings.KeepToolLists);
                using (var preferences = new SettingsViewModel(settings, null, _ => { }))
                {
                    preferences.KeepToolLists = false;
                    await preferences.PendingSave;
                    Assert.IsFalse(new SettingsService(path, "en").KeepToolLists);
                    preferences.KeepToolLists = true;
                    await preferences.FlushAsync();
                }
                Assert.IsTrue(new SettingsService(path, "en").KeepToolLists);
                StringAssert.Contains(File.ReadAllText(path), "Value=retained");
            }
            finally { Directory.Delete(directory, true); }
        }

        /// <summary>Exercises shared result lifetime, duplicate drops, copying and algorithm changes</summary>
        /// <returns>Completion of the isolated STA dispatcher</returns>
        [TestMethod]
        public Task QueuesSelectionsAndCopiesCompletedResults() => Run(async (model, directory, copied) =>
        {
            string file = Path.Combine(directory, "first.txt");
            string folder = Path.Combine(directory, "folder");
            Directory.CreateDirectory(Path.Combine(folder, "nested"));
            File.WriteAllText(file, "abc");
            File.WriteAllText(Path.Combine(folder, "child.txt"), "def");
            File.WriteAllText(Path.Combine(folder, "nested", "excluded.txt"), "excluded");
            model.AddPaths(new[] { file, folder, file });
            await WaitFor(() => !model.IsBusy && model.Rows.Count == 2);
            Assert.IsTrue(model.Rows.All(row => row.CanCopy));
            await model.CopyAsync(model.Rows[0]);
            Assert.AreEqual(model.Rows[0].Value, copied());
            await model.CopyAsync();
            Assert.AreEqual(2, copied().Split(new[] { Environment.NewLine }, StringSplitOptions.None).Length);
            await model.ChangeAsync(false, "MD5");
            await WaitFor(() => !model.IsBusy && model.Rows.Count == 2);
            Assert.IsTrue(model.Rows.All(row => row.Value.Length == 32));
            int epoch = model.InputEpoch;
            await model.ChangeAsync(true);
            Assert.IsTrue(model.InputEpoch > epoch);
            Assert.AreEqual(0, model.Rows.Count);
            model.AddPaths(new[] { file });
            await WaitFor(() => !model.IsBusy && model.Rows.Count == 1);
        });
        /// <summary>Preserves independent preferences and unknown INI entries across theme changes</summary>
        [TestMethod]
        public void ThemeDefaultsAndPersistencePreserveOtherSettings()
        {
            string directory = Path.Combine(Path.GetTempPath(), "ExplorerKitTheme-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string path = Path.Combine(directory, "Config.ini");
                File.WriteAllText(path, "[General]\nLanguage=en\n[Copy]\nQuotePaths=true\n[Custom]\nValue=retained\n");
                var settings = new SettingsService(path, "en");
                Assert.AreEqual("System", settings.Theme);
                settings.SetTheme("Dark");
                Assert.AreEqual("Dark", new SettingsService(path, "en").Theme);
                StringAssert.Contains(File.ReadAllText(path), "Value=retained");
                Assert.ThrowsException<ArgumentException>(() => settings.SetTheme("invalid"));
            }
            finally { Directory.Delete(directory, true); }
        }
        /// <summary>Runs worker interactions without touching the real clipboard, settings or shell</summary>
        /// <param name="action">Scenario</param><returns>STA completion</returns>
        private static Task Run(Func<HashViewModel, string, Func<string>, Task> action)
        {
            var completion = new TaskCompletionSource<bool>();
            var thread = new Thread(() =>
            {
                string directory = Path.Combine(Path.GetTempPath(), "ExplorerKitWpf-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                dispatcher.BeginInvoke(new Action(async () =>
                {
                    HashViewModel model = null;
                    Exception failure = null;
                    try
                    {
                        string copied = null;
                        model = new HashViewModel(new SettingsService(Path.Combine(directory, "Config.ini"), "en"), text => { }, text => { copied = text; return true; });
                        await action(model, directory, () => copied);
                    }
                    catch (Exception ex) { failure = ex; }
                    finally
                    {
                        try { if (model != null) await model.CloseAsync(); Directory.Delete(directory, true); }
                        catch (Exception ex) { if (failure == null) failure = ex; }
                        if (failure == null) completion.TrySetResult(true); else completion.TrySetException(failure);
                        dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                    }
                }));
                Dispatcher.Run();
            });
            thread.SetApartmentState(ApartmentState.STA); thread.IsBackground = true; thread.Start();
            return completion.Task;
        }
        /// <summary>Waits for worker publication while allowing dispatcher updates</summary>
        /// <param name="condition">Completion predicate</param><returns>A bounded wait</returns>
        private static async Task WaitFor(Func<bool> condition)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition()) { if (DateTime.UtcNow > deadline) Assert.Fail("Hash queue did not complete"); await Task.Delay(30); }
        }
    }
}
