// Coordinates user-initiated update checks and suppresses work after application shutdown
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Win10ExplorerKit.Features.Updates;

namespace Win10ExplorerKit.UI.ViewModels
{
    internal sealed class UpdateViewModel : ObservableObject, IDisposable
    {
        private readonly Action<string> _notify;
        private readonly Func<CancellationToken, Task<GitHubRelease>> _fetch;
        private readonly Action<Uri> _open;
        private readonly Version _current;
        private CancellationTokenSource _cancellation;
        private bool _stopping;

        public bool IsChecking { get; private set; }
        public bool CanCheck => !IsChecking && !_stopping;
        internal Task Completion { get; private set; } = Task.CompletedTask;

        /// <summary>Connects release metadata and browser navigation to settings feedback</summary>
        /// <param name="notify">Localized user feedback</param>
        /// <param name="fetch">Optional metadata transport for isolated checks</param>
        /// <param name="open">Optional browser launcher for isolated checks</param>
        /// <param name="current">Optional installed file version for version comparison</param>
        internal UpdateViewModel(Action<string> notify, Func<CancellationToken, Task<GitHubRelease>> fetch = null,
            Action<Uri> open = null, Version current = null)
        {
            _notify = notify;
            _fetch = fetch ?? (token => new GitHubReleaseService().GetLatestAsync(token));
            _open = open ?? OpenRelease;
            _current = current ?? ProductInfo.FileVersion;
        }

        /// <summary>Starts one check and shares its completion with repeated requests</summary>
        /// <returns>Completion after feedback or browser navigation</returns>
        internal Task CheckAsync()
        {
            if (!CanCheck) return Completion;
            IsChecking = true;
            _cancellation = new CancellationTokenSource();
            Changed(nameof(IsChecking)); Changed(nameof(CanCheck));
            Completion = CheckCoreAsync(_cancellation);
            return Completion;
        }

        /// <summary>Fetches metadata off the dispatcher and opens only a newer stable release</summary>
        /// <param name="cancellation">Cancellation source owned by this check</param>
        /// <returns>Completion after releasing request resources</returns>
        private async Task CheckCoreAsync(CancellationTokenSource cancellation)
        {
            CancellationToken token = cancellation.Token;
            try
            {
                GitHubRelease release = await Task.Run(() => _fetch(token), token);
                token.ThrowIfCancellationRequested();
                if (release == null) Report("updates.noRelease");
                else if (release.Version <= _current) Report("updates.upToDate");
                else
                    await Task.Run(() => { token.ThrowIfCancellationRequested(); _open(release.Page); }, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!_stopping)
                {
                    AppLogger.Write("Release update check failed", ex);
                    Report("updates.failed");
                }
            }
            finally
            {
                _cancellation = null;
                cancellation.Dispose();
                IsChecking = false;
                if (!_stopping) { Changed(nameof(IsChecking)); Changed(nameof(CanCheck)); }
            }
        }

        /// <summary>Shows feedback only while the application is accepting interaction</summary>
        /// <param name="key">Localized message key</param>
        private void Report(string key) { if (!_stopping) _notify(TranslationService.T(key)); }

        /// <summary>Opens a validated release page using the default browser</summary>
        /// <param name="page">Project release URL derived from its numeric version tag</param>
        private static void OpenRelease(Uri page)
        {
            using (Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true })) { }
        }

        /// <summary>Cancels pending network work and prevents subsequent checks</summary>
        internal void Stop()
        {
            if (_stopping) return;
            _stopping = true;
            _cancellation?.Cancel();
        }

        /// <summary>Stops requests while their completion path releases owned resources</summary>
        public void Dispose() => Stop();
    }
}
