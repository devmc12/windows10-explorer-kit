// Thin settings-page handlers keep asynchronous operations in the shared view models
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Collections.Generic;
using Win10ExplorerKit.Windows.Hotkeys;
using Win10ExplorerKit.UI.ViewModels;
namespace Win10ExplorerKit.UI.Views.Pages
{
    public partial class SettingsPage : Page
    {
        private readonly SettingsViewModel _model;
        private string _pendingChord;
        /// <summary>Connects the page to shared preferences</summary>
        /// <param name="model">Settings and folder actions</param>
        internal SettingsPage(SettingsViewModel model) { _model = model; InitializeComponent(); DataContext = model; }
        /// <summary>Invokes the corresponding settings action</summary>
        /// <param name="sender">Button</param><param name="args">Click event</param>
        private void OpenLogs(object sender, RoutedEventArgs args) => _model.OpenLogs();
        /// <summary>Checks published releases without blocking page interaction</summary>
        /// <param name="sender">Update button</param><param name="args">Click event</param>
        private async void CheckForUpdates(object sender, RoutedEventArgs args) => await _model.Updates.CheckAsync();
        /// <summary>Shows the recording prompt while the shortcut field owns keyboard focus</summary>
        /// <param name="sender">Shortcut field</param><param name="args">Focus event</param>
        private void BeginShortcut(object sender, KeyboardFocusChangedEventArgs args)
        {
            _pendingChord = null;
            ShortcutInput.SetCurrentValue(TextBox.TextProperty, TranslationService.T("copy.recording"));
        }
        /// <summary>Cancels unfinished input and restores the committed shortcut display</summary>
        /// <param name="sender">Shortcut field</param><param name="args">Focus event</param>
        private void EndShortcut(object sender, KeyboardFocusChangedEventArgs args)
        {
            _pendingChord = null;
            ShortcutInput.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
        }
        /// <summary>Records physical key combinations without a global keyboard hook</summary>
        /// <param name="sender">Shortcut field</param><param name="args">Keyboard event</param>
        private void RecordShortcut(object sender, KeyEventArgs args)
        {
            Key key = args.Key == Key.System ? args.SystemKey : args.Key;
            if (key == Key.Tab) return;
            args.Handled = true;
            if (key == Key.Escape) { _pendingChord = null; ShortcutInput.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)); return; }
            if (args.IsRepeat || key == Key.LeftCtrl || key == Key.RightCtrl || key == Key.LeftAlt || key == Key.RightAlt ||
                key == Key.LeftShift || key == Key.RightShift || key == Key.LWin || key == Key.RWin) return;
            var names = new List<string>();
            ModifierKeys modifiers = Keyboard.Modifiers;
            if ((modifiers & ModifierKeys.Control) != 0) names.Add("Ctrl");
            if ((modifiers & ModifierKeys.Alt) != 0) names.Add("Alt");
            if ((modifiers & ModifierKeys.Shift) != 0) names.Add("Shift");
            if ((modifiers & ModifierKeys.Windows) != 0) names.Add("Win");
            int code = KeyInterop.VirtualKeyFromKey(key);
            names.Add(code >= '0' && code <= '9' || code >= 'A' && code <= 'Z' ? ((char)code).ToString() : key.ToString());
            _pendingChord = string.Join("+", names);
            ShortcutInput.SetCurrentValue(TextBox.TextProperty, _pendingChord);
        }
        /// <summary>Commits the captured combination once the key is released</summary>
        /// <param name="sender">Shortcut field</param><param name="args">Keyboard event</param>
        private void CommitShortcut(object sender, KeyEventArgs args)
        {
            if (_pendingChord == null) return;
            args.Handled = true;
            string chord = _pendingChord;
            _pendingChord = null;
            _model.SetCopyHotkey(chord);
            ShortcutInput.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        }
        /// <summary>Restores the default combination through the same validation path</summary>
        /// <param name="sender">Reset button</param><param name="args">Click event</param>
        private void ResetShortcut(object sender, RoutedEventArgs args) => _model.SetCopyHotkey(HotkeyChord.Default);
    }
}
