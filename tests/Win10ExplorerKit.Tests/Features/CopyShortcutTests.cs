// Covers shortcut validation, isolated preferences and failed edits without touching Explorer menus
using System;
using System.IO;
using System.Threading.Tasks;
using System.Threading;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Win10ExplorerKit.Configuration;
using Win10ExplorerKit.Localization;
using Win10ExplorerKit.UI.ViewModels;
using Win10ExplorerKit.Windows.Hotkeys;
using Win10ExplorerKit.Windows.Interop;

namespace Win10ExplorerKit.Tests.Features
{
    [TestClass]
    public class CopyShortcutTests
    {
        /// <summary>Checks disabled shortcuts remind without copying while the feature switch suppresses both actions</summary>
        /// <param name="enabled">Feature switch</param><param name="shortcut">Shortcut execution switch</param>
        /// <param name="expectedCopies">Expected copy callbacks</param><param name="expectedReminders">Expected reminder callbacks</param>
        [DataTestMethod]
        [DataRow(true, false, 0, 1)]
        [DataRow(true, true, 1, 0)]
        [DataRow(false, false, 0, 0)]
        [DataRow(false, true, 0, 0)]
        public void DisabledShortcutRemindsWithoutCopying(bool enabled, bool shortcut, int expectedCopies, int expectedReminders)
        {
            Exception failure = null;
            var thread = new Thread(() =>
            {
                string directory = Path.Combine(Path.GetTempPath(), "Win10ExplorerKit.Tests", Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(directory);
                    string path = Path.Combine(directory, "Config.ini");
                    File.WriteAllText(path, "[Copy]\nHotkey=Ctrl+Alt+Shift+F11\nEnabled=" + enabled + "\nHotkeyEnabled=" + shortcut + "\n");
                    int copies = 0, reminders = 0;
                    using (var service = new ExplorerHotkeyService(new SettingsService(path, "en"),
                        _ => copies++, () => { }, () => reminders++))
                    {
                        service.InvokeShortcut(IntPtr.Zero);
                        Assert.AreEqual(expectedCopies, copies);
                        Assert.AreEqual(expectedReminders, reminders);
                        service.Stop();
                        service.InvokeShortcut(IntPtr.Zero);
                        Assert.AreEqual(expectedCopies, copies);
                        Assert.AreEqual(expectedReminders, reminders);
                        service.Dispose();
                        service.InvokeShortcut(IntPtr.Zero);
                        Assert.AreEqual(expectedCopies, copies);
                        Assert.AreEqual(expectedReminders, reminders);
                    }
                }
                catch (Exception ex) { failure = ex; }
                finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.IsTrue(thread.Join(10000));
            if (failure != null) throw failure;
        }

        /// <summary>Drains queued shortcut validation on its owning dispatcher after shortcut execution stops</summary>
        /// <param name="enableShortcut">Enable the saved shortcut instead of changing its combination</param>
        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void ShutdownPreservesQueuedShortcutChanges(bool enableShortcut)
        {
            Exception failure = null;
            var thread = new Thread(() =>
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                dispatcher.BeginInvoke(new Action(async () =>
                {
                    string directory = Path.Combine(Path.GetTempPath(), "Win10ExplorerKit.Tests", Guid.NewGuid().ToString("N"));
                    try
                    {
                        Directory.CreateDirectory(directory);
                        string path = Path.Combine(directory, "Config.ini");
                        string candidate = "Ctrl+Alt+Shift+F11";
                        File.WriteAllText(path, "[Copy]\nEnabled=false\nHotkeyEnabled=false\nHotkey=" +
                            (enableShortcut ? candidate : HotkeyChord.Default) + "\n");
                        var settings = new SettingsService(path, "en");
                        using (var service = new ExplorerHotkeyService(settings, _ => { }, () => { }))
                        using (var model = new SettingsViewModel(settings, null, _ => { }))
                        using (var locked = new ManualResetEventSlim())
                        using (var releaseWrite = new ManualResetEventSlim())
                        {
                            Assert.IsNull(service.CheckShortcut(candidate));
                            model.CheckShortcut = service.CheckShortcut;
                            Task blocker = Task.Run(() => new ConfigStore(path).Update(document =>
                            {
                                locked.Set();
                                Assert.IsTrue(releaseWrite.Wait(5000));
                            }));
                            Task flush = Task.CompletedTask;
                            try
                            {
                                Assert.IsTrue(locked.Wait(5000));
                                model.Theme = "Dark";
                                if (enableShortcut) model.CopyHotkeyEnabled = true;
                                else model.SetCopyHotkey(candidate);
                                service.Stop();
                                flush = model.FlushAsync();
                                Assert.IsFalse(flush.IsCompleted);
                            }
                            finally
                            {
                                releaseWrite.Set();
                                await Task.WhenAll(blocker, flush);
                            }
                            var saved = new SettingsService(path, "en");
                            Assert.AreEqual("Dark", saved.Theme);
                            Assert.AreEqual(candidate, saved.CopyHotkey);
                            Assert.AreEqual(enableShortcut, saved.CopyHotkeyEnabled);
                            Assert.AreEqual("", model.HotkeyError);
                            Assert.IsNull(service.CheckShortcut(candidate));
                            service.Dispose();
                            Assert.AreEqual(IntPtr.Zero, service.Handle);
                            Assert.AreEqual("copy.hotkeyUnavailable", service.CheckShortcut(candidate));
                        }
                    }
                    catch (Exception ex) { failure = ex; }
                    finally
                    {
                        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
                        catch (Exception ex) { failure = failure ?? ex; }
                        dispatcher.InvokeShutdown();
                    }
                }));
                Dispatcher.Run();
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.IsTrue(thread.Join(15000));
            if (failure != null) throw failure;
        }

        /// <summary>Verifies real occupancy checks release their temporary registrations</summary>
        [TestMethod]
        public void AvailabilityDetectsOwnedConflictAndReleasesProbe()
        {
            Exception failure = null;
            var thread = new Thread(() =>
            {
                string directory = Path.Combine(Path.GetTempPath(), "Win10ExplorerKit.Tests", Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(directory);
                    string path = Path.Combine(directory, "Config.ini");
                    File.WriteAllText(path, "[Copy]\nEnabled=false\n");
                    using (var service = new ExplorerHotkeyService(new SettingsService(path, "en"), _ => { }, () => { }))
                    {
                        HotkeyChord.TryParse("Ctrl+Alt+Shift+F11", out var chord);
                        Assert.IsTrue(NativeMethods.RegisterHotKey(service.Handle, 112, chord.Modifiers, chord.Key));
                        try { Assert.AreEqual("copy.hotkeyOccupied", service.CheckShortcut(chord.Text)); }
                        finally { NativeMethods.UnregisterHotKey(service.Handle, 112); }
                        Assert.IsNull(service.CheckShortcut(chord.Text));
                        Assert.IsTrue(NativeMethods.RegisterHotKey(service.Handle, 112, chord.Modifiers, chord.Key));
                        NativeMethods.UnregisterHotKey(service.Handle, 112);
                    }
                }
                catch (Exception ex) { failure = ex; }
                finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.IsTrue(thread.Join(10000));
            if (failure != null) throw failure;
        }

        /// <summary>Rejects reserved, incomplete and ambiguous combinations</summary>
        /// <param name="text">Invalid configured or captured shortcut</param>
        [DataTestMethod]
        [DataRow("C")]
        [DataRow("Shift+C")]
        [DataRow("Ctrl+C")]
        [DataRow("Ctrl+V")]
        [DataRow("Alt+F4")]
        [DataRow("Ctrl+F12")]
        [DataRow("Win+C")]
        [DataRow("Ctrl+Ctrl+C")]
        [DataRow("Ctrl+")]
        public void InvalidCombinationsAreRejected(string text) => Assert.IsFalse(HotkeyChord.TryParse(text, out _));

        /// <summary>Normalizes names and matches the Win32 modifier and virtual-key values</summary>
        [TestMethod]
        public void ValidCombinationsNormalize()
        {
            Assert.IsTrue(HotkeyChord.TryParse("shift + ctrl + c", out var chord));
            Assert.AreEqual(HotkeyChord.Default, chord.Text);
            Assert.AreEqual(6u, chord.Modifiers);
            Assert.AreEqual(67u, chord.Key);
            Assert.IsTrue(HotkeyChord.TryParse("Ctrl+Alt+5", out chord));
            Assert.AreEqual(53u, chord.Key);
            Assert.IsTrue(HotkeyChord.TryParse("Alt+F11", out chord));
            Assert.AreEqual(122u, chord.Key);
        }

        /// <summary>Preserves old defaults, independent switches and unrelated INI values across reloads</summary>
        /// <returns>Completion of isolated configuration changes</returns>
        [TestMethod]
        public async Task PreferencesPreserveDefaultsAndUnknownKeys()
        {
            string directory = Path.Combine(Path.GetTempPath(), "Win10ExplorerKit.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string path = Path.Combine(directory, "Config.ini");
                File.WriteAllText(path, "[Future]\nValue=retained\n[Copy]\nQuotePaths=false\n");
                var settings = new SettingsService(path, "en");
                Assert.IsTrue(settings.CopyEnabled);
                Assert.IsTrue(settings.CopyHotkeyEnabled);
                Assert.AreEqual(HotkeyChord.Default, settings.CopyHotkey);
                await settings.SetCopyOptionsAsync(enabled: false, hotkeyEnabled: false, hotkey: "Alt+Shift+P");
                await settings.SetThemeAsync("Dark");
                settings = new SettingsService(path, "en");
                Assert.IsFalse(settings.CopyEnabled);
                Assert.IsFalse(settings.CopyHotkeyEnabled);
                Assert.IsFalse(settings.QuotePaths);
                Assert.AreEqual("Alt+Shift+P", settings.CopyHotkey);
                Assert.AreEqual("retained", new ConfigStore(path).Read().Get("Future", "Value", null));
                await Assert.ThrowsExceptionAsync<ArgumentException>(() => settings.SetCopyOptionsAsync(hotkey: "Ctrl+C"));
                Assert.AreEqual("Alt+Shift+P", new SettingsService(path, "en").CopyHotkey);
                using (var model = new SettingsViewModel(settings, null, _ => { }))
                {
                    model.CheckShortcut = _ => "copy.hotkeyOccupied";
                    model.SetCopyHotkey("Ctrl+Alt+P");
                    await model.FlushAsync();
                    Assert.AreEqual("Alt+Shift+P", settings.CopyHotkey);
                    Assert.AreEqual(TranslationService.T("copy.hotkeyOccupied"), model.HotkeyError);
                }
                await settings.SetCopyOptionsAsync(enabled: true);
                Assert.IsFalse(new SettingsService(path, "en").CopyHotkeyEnabled);
            }
            finally { Directory.Delete(directory, true); }
        }

        /// <summary>Falls back safely when a manually edited shortcut is invalid</summary>
        [TestMethod]
        public void InvalidStoredShortcutUsesDefault()
        {
            string directory = Path.Combine(Path.GetTempPath(), "Win10ExplorerKit.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string path = Path.Combine(directory, "Config.ini");
                File.WriteAllText(path, "[Copy]\nHotkey=Ctrl+C\nHotkeyEnabled=false\n");
                var settings = new SettingsService(path, "en");
                Assert.AreEqual(HotkeyChord.Default, settings.CopyHotkey);
                Assert.IsFalse(settings.CopyHotkeyEnabled);
                Assert.AreEqual("Copy path (Ctrl+Shift+C)", TranslationService.T("shell.copyPaths", settings.CopyHotkey));
            }
            finally { Directory.Delete(directory, true); }
        }
    }
}
