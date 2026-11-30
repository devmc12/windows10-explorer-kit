// Registers the configured Explorer shortcut and probes conflicts on the owning dispatcher
using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Threading;

namespace Win10ExplorerKit.Windows.Hotkeys
{
    internal sealed class ExplorerHotkeyService : NativeWindow, IDisposable
    {
        // Application-defined identifier for the Explorer copy-path shortcut
        private const int HotkeyId = 0x4C50;
        // Windows message identifying a registered hotkey press
        private const int WmHotkey = 0x0312;
        // Suppress key-repeat notifications while the shortcut remains held
        private const uint NoRepeat = 0x4000;
        // Temporary registration identifier used only for availability checks
        private const int ProbeId = HotkeyId + 1;
        // Windows error identifying a shortcut already registered by another owner
        private const int AlreadyRegistered = 1409;
        private readonly SettingsService _settings;
        private string _configuredChord;
        private bool _enabled;
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        private readonly Action<IntPtr> _copy;
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
        private readonly Action _conflict;
        private readonly Action _shortcutDisabled;
        private bool _registered;
        private IntPtr _previous;
        private DateTime _retry;
        private int _error;
        private bool _copyPending;
        private bool _disposed;
        private bool _stopping;

        /// <summary>
        /// Creates a message-only window so shortcut lifetime is independent of GUI forms
        /// </summary>
        /// <param name="copy">Action invoked for a valid Explorer shortcut</param>
        /// <param name="settings">Committed copy feature and shortcut preferences</param>
        /// <param name="conflict">Notification invoked on a new registration error</param>
        /// <param name="shortcutDisabled">Reminder shown instead of copying when shortcut execution is disabled</param>
        public ExplorerHotkeyService(SettingsService settings, Action<IntPtr> copy, Action conflict, Action shortcutDisabled = null)
        {
            _settings = settings;
            _configuredChord = settings.CopyHotkey;
            _enabled = settings.CopyEnabled;
            _copy = copy;
            _conflict = conflict;
            _shortcutDisabled = shortcutDisabled;
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
            _timer.Tick += (sender, e) => Refresh();
            if (_enabled) _timer.Start();
            settings.Changed += SettingsChanged;
            Refresh();
        }

        /// <summary>Checks availability without retaining a registration outside Explorer</summary>
        /// <param name="text">Proposed normalized shortcut</param>
        /// <returns>A localized error key, or null when currently available</returns>
        internal string CheckShortcut(string text)
        {
            if (_disposed) return "copy.hotkeyUnavailable";
            if (!HotkeyChord.TryParse(text, out var chord)) return "copy.hotkeyInvalid";
            if (_registered && chord.Text == _settings.CopyHotkey) return null;
            if (!NativeMethods.RegisterHotKey(Handle, ProbeId, chord.Modifiers | NoRepeat, chord.Key))
                return Marshal.GetLastWin32Error() == AlreadyRegistered ? "copy.hotkeyOccupied" : "copy.hotkeyUnavailable";
            NativeMethods.UnregisterHotKey(Handle, ProbeId);
            return null;
        }

        /// <summary>Releases the previous combination before applying committed settings</summary>
        /// <param name="sender">Configuration service</param><param name="args">Change notification</param>
        private void SettingsChanged(object sender, EventArgs args)
        {
            if (_disposed || _stopping) return;
            bool enabled = _settings.CopyEnabled;
            if (_configuredChord == _settings.CopyHotkey && _enabled == enabled) return;
            _configuredChord = _settings.CopyHotkey; _enabled = enabled;
            if (_registered) NativeMethods.UnregisterHotKey(Handle, HotkeyId);
            _registered = false; _previous = IntPtr.Zero; _retry = DateTime.MinValue; _error = 0;
            if (_enabled) _timer.Start(); else _timer.Stop();
            Refresh();
        }

        /// <summary>
        /// Registers only while Explorer is foreground and bounds retry frequency
        /// </summary>
        private void Refresh()
        {
            if (_disposed || _stopping || !_settings.CopyEnabled) return;
            IntPtr foreground = NativeMethods.GetForegroundWindow();
            if (foreground == _previous && (_registered || DateTime.UtcNow < _retry)) return;
            _previous = foreground;
            bool explorer = ExplorerSelection.IsFileExplorerWindow(foreground);
            if (explorer && !_registered)
            {
                HotkeyChord.TryParse(_settings.CopyHotkey, out var chord);
                _registered = NativeMethods.RegisterHotKey(Handle, HotkeyId, chord.Modifiers | NoRepeat, chord.Key);
                if (!_registered)
                {
                    int error = Marshal.GetLastWin32Error();
                    _retry = DateTime.UtcNow.AddSeconds(1);
                    if (error != _error) { _error = error; AppLogger.Write("RegisterHotKey failed: " + error, null); _conflict(); }
                }
                else _error = 0;
            }
            else if (!explorer && _registered)
            {
                NativeMethods.UnregisterHotKey(Handle, HotkeyId);
                _registered = false;
            }
            if (!explorer) _retry = DateTime.MaxValue;
        }

        /// <summary>
        /// Validates foreground ownership again before executing the copy action
        /// </summary>
        /// <param name="message">Native message being dispatched</param>
        protected override void WndProc(ref Message message)
        {
            if (!_disposed && !_stopping && _settings.CopyEnabled && !_copyPending && message.Msg == WmHotkey && message.WParam.ToInt32() == HotkeyId)
            {
                HotkeyChord.TryParse(_settings.CopyHotkey, out var chord);
                long packed = message.LParam.ToInt64();
                if (((packed >> 16) & 0xffff) != chord.Key || (packed & 0xffff & ~NoRepeat) != chord.Modifiers)
                { base.WndProc(ref message); return; }
                IntPtr foreground = NativeMethods.GetForegroundWindow();
                if (ExplorerSelection.IsFileExplorerWindow(foreground))
                {
                    _copyPending = true;
                    _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                    {
                        try { InvokeShortcut(foreground); }
                        finally { _copyPending = false; }
                    }));
                }
            }
            base.WndProc(ref message);
        }

        /// <summary>Uses committed switches to choose copying or an enablement reminder</summary>
        /// <param name="foreground">Explorer window validated by the native message handler</param>
        internal void InvokeShortcut(IntPtr foreground)
        {
            if (_disposed || _stopping || !_settings.CopyEnabled) return;
            if (_settings.CopyHotkeyEnabled) _copy(foreground);
            else _shortcutDisabled?.Invoke();
        }

        /// <summary>Stops shortcut execution while retaining the native handle for queued preference validation</summary>
        internal void Stop()
        {
            if (_disposed || _stopping) return;
            _stopping = true;
            _timer.Stop();
            _settings.Changed -= SettingsChanged;
            if (_registered) NativeMethods.UnregisterHotKey(Handle, HotkeyId);
            _registered = false;
        }

        /// <summary>
        /// Stops polling and releases native registrations before destroying the handle
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            Stop();
            _disposed = true;
            DestroyHandle();
        }
    }
}
