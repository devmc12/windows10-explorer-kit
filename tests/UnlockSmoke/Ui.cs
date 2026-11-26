// Renders production WPF pages with synthetic in-memory data and no native unlock operations
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xaml;
using System.Xaml.Permissions;
using System.Xml;
using Win10ExplorerKit.App;
using Win10ExplorerKit.Configuration;
using Win10ExplorerKit.Features.FolderRecovery;
using Win10ExplorerKit.Features.Unlocking;
using Win10ExplorerKit.Localization;
using Win10ExplorerKit.UI.Services;
using Win10ExplorerKit.UI.ViewModels;
using Win10ExplorerKit.UI.Views;
using Win10ExplorerKit.UI.Views.Pages;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

internal static class UiSmoke
{
    /// <summary>Checks localized layouts and recycling without invoking production services</summary>
    /// <param name="args">Owned artifact directory</param><returns>Zero after checks</returns>
    [STAThread]
    private static int Main(string[] args)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        var settings = new SettingsService(Path.Combine(args[0], "Config.ini"), "en");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources = LoadResources(args[1]);
        var folders = new FolderRecoveryService(settings);
        var preferences = new SettingsViewModel(settings, folders, message => { });
        var hash = new HashViewModel(settings, message => { }, text => true);
        var unlock = new UnlockViewModel(message => { }, FakeQuery);
        var shell = new Win10ExplorerKit.UI.Views.MainWindow(hash, preferences, new PermissionViewModel(message => { }), unlock);
        shell.Title = "Win10 Explorer Kit — isolated UI check";
        int code = 0;
        try
        {
            unlock.AddPaths(Enumerable.Range(0, 2000).Select(index => @"C:\Fixture\folder\sample-" + index + ".txt"));
            shell.Open("unlock");
            while (unlock.IsBusy) dispatcher.Invoke(new Action(() => { }), DispatcherPriority.ApplicationIdle);
            var page = (UnlockPage)shell.GetService(typeof(UnlockPage));
            var targets = (System.Windows.Controls.DataGrid)page.FindName("Targets");
            var occupants = (System.Windows.Controls.DataGrid)page.FindName("Occupants");
            targets.SelectedIndex = 0;
            if (targets.SelectedItems.Count != 0) throw new InvalidOperationException("Target rows must not retain selection");
            occupants.Columns.Last().SortDirection = System.ComponentModel.ListSortDirection.Ascending;
            foreach (string language in new[] { "en", "zh-CN" })
            foreach (bool dark in new[] { false, true })
            foreach (bool narrow in new[] { false, true })
            {
                shell.Open("unlock");
                TranslationService.UseLanguage(language); LocalizedText.Instance.Refresh(); unlock.RefreshLanguage();
                occupants.SelectedIndex = 0;
                ApplicationThemeManager.Apply(dark ? ApplicationTheme.Dark : ApplicationTheme.Light, WindowBackdropType.None);
                ThemePalette.Apply(dark);
                shell.Width = narrow ? 730 : 960; shell.Height = narrow ? 450 : 640;
                unlock.Force = narrow;
                shell.UpdateLayout(); Pump();
                int realized = Enumerable.Range(0, targets.Items.Count).Count(index => targets.ItemContainerGenerator.ContainerFromIndex(index) != null);
                if (realized >= 100 || realized == 0) throw new InvalidOperationException("Target virtualization failed: " + realized);
                int occupantRows = Enumerable.Range(0, occupants.Items.Count).Count(index => occupants.ItemContainerGenerator.ContainerFromIndex(index) != null);
                if (occupantRows >= 100 || occupantRows == 0) throw new InvalidOperationException("Occupant virtualization failed: " + occupantRows);
                string name = language + "-" + (dark ? "dark" : "light") + "-" + (narrow ? "narrow" : "normal");
                var bitmap = new RenderTargetBitmap((int)shell.ActualWidth, (int)shell.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(shell); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var output = File.Create(Path.Combine(args[0], name + ".png"))) encoder.Save(output);
                File.AppendAllText(Path.Combine(args[0], "report.txt"), name + ": " + realized + " realized target rows" + Environment.NewLine);
                shell.Open("folders"); shell.UpdateLayout(); Pump();
                var folderBitmap = new RenderTargetBitmap((int)shell.ActualWidth, (int)shell.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                folderBitmap.Render(shell); var folderEncoder = new PngBitmapEncoder(); folderEncoder.Frames.Add(BitmapFrame.Create(folderBitmap));
                using (var output = File.Create(Path.Combine(args[0], "folders-" + name + ".png"))) folderEncoder.Save(output);
            }
        }
        catch (Exception error) { File.AppendAllText(Path.Combine(args[0], "report.txt"), error.ToString()); code = 1; }
        finally { shell.AllowClose = true; shell.Close(); preferences.Dispose(); folders.Dispose(); unlock.Stop(); app.Shutdown(); }
        return code;
    }

    /// <summary>Loads only production styles without constructing the application's service host</summary>
    /// <param name="path">Production application XAML</param><returns>Shared UI resources</returns>
    private static ResourceDictionary LoadResources(string path)
    {
        var document = new XmlDocument();
        document.Load(path);
        var root = document.DocumentElement;
        var dictionary = (XmlElement)root.FirstChild.FirstChild;
        foreach (XmlAttribute attribute in root.Attributes)
            if (attribute.Prefix == "xmlns" || attribute.Name == "xmlns")
                dictionary.SetAttribute(attribute.Name, attribute.Value);
        var assembly = typeof(DesktopApplication).Assembly;
        var settings = new XamlXmlReaderSettings { LocalAssembly = assembly };
        using (var text = new StringReader(dictionary.OuterXml))
        using (var reader = new XamlXmlReader(text, System.Windows.Markup.XamlReader.GetWpfSchemaContext(), settings))
        using (var writer = new XamlObjectWriter(reader.SchemaContext,
            new XamlObjectWriterSettings { AccessLevel = XamlAccessLevel.AssemblyAccessTo(assembly) }))
        {
            XamlServices.Transform(reader, writer);
            return (ResourceDictionary)writer.Result;
        }
    }

    /// <summary>Supplies bounded fake occupancy without opening any path or process</summary>
    /// <param name="request">Synthetic paths</param><param name="progress">Unused progress</param><param name="token">Unused cancellation</param><returns>Fake report</returns>
    private static Task<UnlockReport> FakeQuery(UnlockRequest request, Action<int> progress, CancellationToken token)
    {
        return Task.FromResult(new UnlockReport {
            Incomplete = true,
            Results = request.Paths.Select(path => new UnlockResult { Path = path, Reason = "unlock.occupied" }).ToList(),
            References = request.Paths.Select((path, index) => new UnlockReference { ProcessId = 101 + index, Started = 1,
                ProcessName = "Example " + index, ProcessPath = @"C:\Fixture\Applications\Long application directory\Nested runtime directory\Example.exe", Kind = "handle", Handle = (ulong)index,
                Path = path, Targets = new[] { path } }).ToList() });
    }

    /// <summary>Lets finite Fluent layout animations settle before measuring the realized controls</summary>
    private static void Pump()
    {
        var frame = new DispatcherFrame(); var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (sender, args) => { timer.Stop(); frame.Continue = false; };
        timer.Start(); Dispatcher.PushFrame(frame);
    }
}
