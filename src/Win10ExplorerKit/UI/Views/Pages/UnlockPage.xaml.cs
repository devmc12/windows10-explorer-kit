// Connects unlock page controls to persistent in-memory state
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Win10ExplorerKit.UI.Services;
using Win10ExplorerKit.UI.ViewModels;

namespace Win10ExplorerKit.UI.Views.Pages
{
    public partial class UnlockPage : Page
    {
        private readonly UnlockViewModel _model;
        /// <summary>Creates the persistent unlock page</summary><param name="model">Shared state</param>
        internal UnlockPage(UnlockViewModel model) { _model = model; DataContext = model; InitializeComponent(); }
        /// <summary>Adds files and starts discovery</summary><param name="sender">Button</param><param name="args">Click</param>
        private void AddFiles(object sender, RoutedEventArgs args)
        {
            var picker = new OpenFileDialog { Multiselect = true, CheckFileExists = true };
            if (picker.ShowDialog(Window.GetWindow(this)) == true) _model.AddPaths(picker.FileNames);
        }
        /// <summary>Adds folders through the native picker</summary><param name="sender">Button</param><param name="args">Click</param>
        private void AddFolders(object sender, RoutedEventArgs args)
        {
            try { _model.AddPaths(FolderPicker.Show(Window.GetWindow(this))); }
            catch (Exception error) { AppLogger.Write("Unlock folder picker failed", error); ((MainWindow)Window.GetWindow(this)).Notify(TranslationService.T("error.operation")); }
        }
        /// <summary>Keeps both tables informational while retaining hover hints and table headers</summary>
        /// <param name="sender">Table cell</param><param name="args">Pointer input</param>
        private void IgnoreRowClick(object sender, MouseButtonEventArgs args) => args.Handled = true;
        /// <summary>Prevents keyboard or automation selection from leaving an active row</summary>
        /// <param name="sender">Target or occupant table</param><param name="args">Selection change</param>
        private void ClearRowSelection(object sender, SelectionChangedEventArgs args)
        {
            var table = (DataGrid)sender;
            if (table.SelectedItems.Count > 0) table.UnselectAll();
        }
        /// <summary>Refreshes all current targets</summary><param name="sender">Button</param><param name="args">Click</param>
        private void Refresh(object sender, RoutedEventArgs args) => _model.Scan();
        /// <summary>Executes the selected unlock mode</summary><param name="sender">Button</param><param name="args">Click</param>
        private void Unlock(object sender, RoutedEventArgs args) => _model.Apply();
        /// <summary>Clears in-memory targets only</summary><param name="sender">Button</param><param name="args">Click</param>
        private void Clear(object sender, RoutedEventArgs args) => _model.Clear();
        /// <summary>Cancels future native actions</summary><param name="sender">Button</param><param name="args">Click</param>
        private void Cancel(object sender, RoutedEventArgs args) => _model.Cancel();
        /// <summary>Preserves room for both result tables at the existing minimum window height</summary>
        /// <param name="sender">Page layout</param><param name="args">Available size</param>
        private void LayoutChanged(object sender, SizeChangedEventArgs args)
        {
            bool compact = ActualHeight < 480;
            Heading.Margin = Toolbar.Margin = new Thickness(0, 0, 0, compact ? 8 : 16);
            Actions.Margin = new Thickness(0, compact ? 8 : 16, 0, 0);
            Layout.Margin = compact ? new Thickness(24, 12, 24, 12) : new Thickness(24, 16, 24, 20);
        }
    }
}
