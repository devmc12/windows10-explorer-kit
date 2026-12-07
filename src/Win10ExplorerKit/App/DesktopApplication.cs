using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Win10ExplorerKit.App.Activation;
using Win10ExplorerKit.UI.Services;
using Win10ExplorerKit.UI.ViewModels;
using Win10ExplorerKit.UI.Views;
using Win10ExplorerKit.Features.Permissions;
namespace Win10ExplorerKit.App
{
    public partial class DesktopApplication : Application
    {
        // Bound graceful worker shutdown below the installer's five-second host wait
        private const int ShutdownTimeoutMilliseconds = 3500;
        // Minimum seconds between reminders from successive shell copy requests
        private const int ShortcutReminderIntervalSeconds = 2;
        private readonly SettingsService _settings;
        private readonly SingleInstance _instance;
        private readonly bool _hidden;
        private readonly string _initialPage;
        private readonly bool _plain;
        private readonly DispatcherTimer _shutdown = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        private FolderRecoveryService _folders;
        private HashViewModel _hash;
        private PermissionViewModel _permissions;
        private PermissionInbox _permissionInbox;
        private UnlockViewModel _unlock;
        private SelectionInbox _unlockInbox;
        private SettingsViewModel _preferences;
        private TrayController _tray;
        private ExplorerHotkeyService _hotkey;
        private ExplorerCopyService _copy;
        private ActivationChannel _channel;
        private UI.Views.MainWindow _window;
        private bool _stopping;
        private bool _openingWindow;
        private bool _labelsPending;
        private bool _updatingLabels;
        private Task _labelRefresh = Task.CompletedTask;
        private Task _pageReset = Task.CompletedTask;
        private string _displayLanguage;
        private string _displayTheme;
        private string _displayShortcut;
        private DateTime _shortcutNotice;
        /// <summary>Configures a dispatcher-owned host independently of visible windows</summary>
        /// <param name="settings">Persistent preferences</param><param name="instance">Session ownership</param><param name="hidden">Login startup mode</param><param name="page">Initial page</param><param name="plain">Legacy unquoted-path override</param>
        internal DesktopApplication(SettingsService settings, SingleInstance instance, bool hidden, string page, bool plain)
        {
            _settings = settings; _instance = instance; _hidden = hidden; _initialPage = page; _plain = plain;
            InitializeComponent();
            DispatcherUnhandledException += (sender, args) =>
            { AppLogger.Write("UI operation failed", args.Exception); args.Handled = true; Notify(TranslationService.T("error.operation")); };
        }
        /// <summary>Starts background services and opens the shell only for interactive launches</summary><param name="args">Startup arguments</param>
        protected override void OnStartup(StartupEventArgs args)
        {
            base.OnStartup(args); ApplyTheme();
            _displayLanguage = _settings.Language; _displayTheme = _settings.Theme;
            _displayShortcut = _settings.CopyHotkey;
            _folders = new FolderRecoveryService(_settings);
            _hash = new HashViewModel(_settings, Notify);
            _permissions = new PermissionViewModel(Notify);
            _unlock = new UnlockViewModel(Notify);
            _unlockInbox = new SelectionInbox("unlock", request => request.Operation == "scan", request =>
            {
                if (!_unlock.AddPaths(request.Paths)) return false;
                Open("unlock"); return true;
            });
            _permissionInbox = new PermissionInbox(request =>
            {
                if (request.Operation == "manage")
                {
                    if (!_permissions.AddPaths(request.Paths)) return false;
                    Open("permissions"); return true;
                }
                return _permissions.Enqueue(request);
            });
            _preferences = new SettingsViewModel(_settings, _folders, Notify);
            _tray = new TrayController(_settings, _preferences, Open, async () => await StopAsync());
            _copy = new ExplorerCopyService(Notify);
            _hotkey = new ExplorerHotkeyService(_settings, window => { _ = _copy.CopyAsync(window, _plain || !_settings.QuotePaths); },
                () => Notify(TranslationService.T("error.hotkey", _settings.CopyHotkey)), () => NotifyShortcutDisabled(false));
            _preferences.CheckShortcut = _hotkey.CheckShortcut;
            _channel = new ActivationChannel((request, token) => Dispatcher.InvokeAsync(async () =>
            {
                await _pageReset;
                token.ThrowIfCancellationRequested();
                return Accept(request);
            }, DispatcherPriority.Background, token).Task.Unwrap());
            _settings.Changed += SettingsChanged;
            SystemEvents.UserPreferenceChanged += SystemChanged;
            _shutdown.Tick += async (sender, tick) => { _permissionInbox.Sweep(); _unlockInbox.Sweep(); if (_instance.StopRequested()) await StopAsync(); };
            _shutdown.Start();
            RefreshShellLabels();
            if (!_hidden) Open(_initialPage);
        }
        /// <summary>Accepts activation only while the application owns the session</summary><param name="request">Validated IPC request</param><returns>Accepted epoch or minus one when canceled</returns>
        private int Accept(ActivationRequest request)
        {
            if (request.Action == "copy-hotkey-disabled")
            {
                NotifyShortcutDisabled(true);
                return 0;
            }
            if (_stopping) return -1;
            if (request.Action.EndsWith("-unlock", StringComparison.Ordinal)) return _unlockInbox.Receive(request);
            if (request.Action.EndsWith("-permissions", StringComparison.Ordinal)) return _permissionInbox.Receive(request);
            if (request.Action == "append-hash")
            {
                if (request.Epoch != _hash.InputEpoch) return -1;
                _hash.AddPaths(request.Paths); return _hash.InputEpoch;
            }
            Open(request.Action == "begin-hash" ? "hash" : request.Action);
            return _hash.InputEpoch;
        }
        /// <summary>Shows disabled-shortcut guidance outside possibly obscured application windows</summary>
        /// <param name="copied">Whether a shell invocation already copied paths</param>
        private void NotifyShortcutDisabled(bool copied)
        {
            if (_stopping || !_settings.CopyEnabled || _settings.CopyHotkeyEnabled || DateTime.UtcNow < _shortcutNotice) return;
            _shortcutNotice = DateTime.UtcNow.AddSeconds(ShortcutReminderIntervalSeconds);
            _tray?.Notify(TranslationService.T(copied ? "copy.enableHint" : "copy.disabledHint", _settings.CopyHotkey));
        }
        /// <summary>Lazily creates the one visible navigation shell</summary><param name="page">Destination page</param>
        internal void Open(string page)
        {
            if (_stopping || _openingWindow) return;
            _openingWindow = true;
            try
            {
                if (_window == null)
                {
                    _window = new UI.Views.MainWindow(_hash, _preferences, _permissions, _unlock);
                    _window.HiddenToTray += WindowHidden;
                    MainWindow = _window;
                }
                _window.Open(page);
            }
            finally { _openingWindow = false; }
        }
        /// <summary>Starts one cleanup when the main window is hidden to the tray</summary>
        /// <param name="sender">Main window</param><param name="args">Visibility notification</param>
        private void WindowHidden(object sender, EventArgs args)
        {
            if (_stopping || !_pageReset.IsCompleted) return;
            _pageReset = ClearHiddenPagesAsync();
        }

        /// <summary>Finishes settings writes and safely retires tool work before clearing hidden lists</summary>
        /// <returns>Completion after the window can accept new inputs</returns>
        private async Task ClearHiddenPagesAsync()
        {
            _window.IsEnabled = false;
            try
            {
                await _preferences.PendingSave;
                if (!_settings.KeepToolLists)
                {
                    await ToolListLifetime.ClearAsync(_hash, _permissions, _unlock);
                }
            }
            catch (Exception ex) { AppLogger.Write("Hidden tool lists cleanup failed", ex); }
            finally { _window.IsEnabled = true; }
        }

        /// <summary>Routes feedback to the visible shell or the Windows notification area</summary><param name="message">Localized message</param>
        private void Notify(string message)
        {
            if (_stopping) return;
            if (_window?.IsVisible == true && _window.IsActive && _window.WindowState != WindowState.Minimized)
                _window.Notify(message);
            else _tray?.Notify(message);
        }
        /// <summary>Refreshes themes and localized bindings after committed changes</summary><param name="sender">Settings service</param><param name="args">Changed event</param>
        private void SettingsChanged(object sender, EventArgs args)
        {
            if (_stopping) return;
            if (_displayLanguage != _settings.Language)
            {
                _displayLanguage = _settings.Language;
                LocalizedText.Instance.Refresh(); _hash.RefreshLanguage(); _permissions.RefreshLanguage(); _unlock.RefreshLanguage(); RefreshShellLabels();
            }
            if (_displayTheme != _settings.Theme) { _displayTheme = _settings.Theme; ApplyTheme(); }
            if (_displayShortcut != _settings.CopyHotkey) { _displayShortcut = _settings.CopyHotkey; RefreshShellLabels(); }
        }
        /// <summary>Coalesces registry and shell notifications without making settings changes wait for Explorer</summary>
        private async void RefreshShellLabels()
        {
            _labelsPending = true;
            if (_updatingLabels) return;
            _updatingLabels = true;
            try
            {
                while (_labelsPending && !_stopping)
                {
                    _labelsPending = false;
                    try { _labelRefresh = Task.Run(ShellIntegration.RefreshLabels); await _labelRefresh; }
                    catch (Exception ex) { AppLogger.Write("Shell labels update failed", ex); }
                }
            }
            finally { _updatingLabels = false; }
        }
        /// <summary>Applies system preference changes on the dispatcher</summary><param name="sender">System event source</param><param name="args">Preference change</param>
        private void SystemChanged(object sender, UserPreferenceChangedEventArgs args)
        { if (!_stopping && _settings.Theme == "System") Dispatcher.BeginInvoke(new Action(ApplyTheme)); }
        /// <summary>Uses solid Fluent surfaces on all supported Windows 10 releases</summary>
        private void ApplyTheme()
        {
            bool dark = _settings.Theme == "Dark";
            if (_settings.Theme == "System")
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    dark = key?.GetValue("AppsUseLightTheme") is int value && value == 0;
            }
            ApplicationThemeManager.Apply(dark ? ApplicationTheme.Dark : ApplicationTheme.Light, WindowBackdropType.None);
            ThemePalette.Apply(dark);
        }
        /// <summary>Stops accepting requests before releasing files and native integrations</summary><returns>Completion after background work stops</returns>
        private async Task StopAsync()
        {
            if (_stopping) return; _stopping = true;
            _preferences.Updates.Stop();
            _permissions.Stop();
            _unlock.Stop();
            _hotkey?.Stop(); _tray?.Dispose();
            Task preferences = _preferences.FlushAsync();
            _copy?.Dispose();
            _folders?.Dispose();
            _shutdown.Stop(); _channel?.Dispose();
            try
            {
                // Finish writes and preference validation before releasing handles or installer ownership
                // The installer reports busy if this work exceeds its shutdown deadline
                await Task.WhenAll(_permissions.Completion, _unlock.Completion, preferences, _pageReset);
                _hotkey?.Dispose();
                try { await ShellIntegration.CompleteLabelsAsync(preferences, _labelRefresh); }
                catch (Exception ex) { AppLogger.Write("Final shell labels update failed", ex); }
                Task cleanup = Task.WhenAll(_hash.CloseAsync(), _folders.Completion,
                    _copy.Completion, _channel.Completion);
                if (await Task.WhenAny(cleanup, Task.Delay(ShutdownTimeoutMilliseconds)) == cleanup) await cleanup;
                else
                {
                    AppLogger.Write("Worker shutdown exceeded grace period", null);
                    _ = ObserveCleanupAsync(cleanup);
                }
            }
            catch (Exception ex) { AppLogger.Write("Application shutdown cleanup failed", ex); }
            finally
            {
                _hotkey?.Dispose();
                try { if (_window != null) { _window.AllowClose = true; _window.Close(); } }
                finally { Shutdown(); }
            }
        }
        /// <summary>Observes late worker failures without keeping an unresponsive shell process alive</summary>
        /// <param name="cleanup">Combined worker completion</param><returns>Completion after workers finish</returns>
        private static async Task ObserveCleanupAsync(Task cleanup)
        {
            try { await cleanup.ConfigureAwait(false); }
            catch (Exception ex) { AppLogger.Write("Late worker cleanup failed", ex); }
        }
        /// <summary>Disposes process-owned subscriptions and adapters</summary><param name="args">Exit details</param>
        protected override void OnExit(ExitEventArgs args)
        {
            _stopping = true; _shutdown.Stop(); _channel?.Dispose();
            SystemEvents.UserPreferenceChanged -= SystemChanged; _settings.Changed -= SettingsChanged;
            _copy?.Dispose(); _hotkey?.Dispose(); _tray?.Dispose(); _preferences?.Dispose(); _folders?.Dispose();
            base.OnExit(args);
        }
    }
}
