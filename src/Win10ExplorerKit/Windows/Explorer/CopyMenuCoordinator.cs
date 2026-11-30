// Serializes copy-menu changes, preference commits and label refreshes
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Win10ExplorerKit.Windows.Explorer
{
    internal sealed class CopyMenuCoordinator
    {
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private readonly Action<bool> _setEnabled;
        private readonly Action _refreshLabels;

        /// <summary>Connects menu operations to one shared serialization boundary</summary>
        /// <param name="setEnabled">Creates or removes only copy-path menus</param>
        /// <param name="refreshLabels">Reads committed preferences and refreshes existing menus</param>
        internal CopyMenuCoordinator(Action<bool> setEnabled, Action refreshLabels)
        { _setEnabled = setEnabled; _refreshLabels = refreshLabels; }

        /// <summary>Keeps menu mutation and preference persistence indivisible to label refreshes</summary>
        /// <param name="settings">Preferences owned by the caller</param><param name="enabled">Requested feature state</param>
        /// <returns>Completion after menu and configuration updates, or rollback on failure</returns>
        internal async Task SetEnabledAsync(SettingsService settings, bool enabled)
        {
            await _gate.WaitAsync();
            try
            {
                bool previous = settings.CopyEnabled;
                try
                {
                    await Task.Run(() => _setEnabled(enabled));
                    await settings.SetCopyOptionsAsync(enabled: enabled);
                }
                catch
                {
                    await Task.Run(() => _setEnabled(previous));
                    throw;
                }
                await Task.Run(_refreshLabels);
            }
            finally { _gate.Release(); }
        }

        /// <summary>Serializes installer menu changes without changing user preferences</summary>
        /// <param name="enabled">Whether the copy menus should exist</param>
        internal void SetMenuEnabled(bool enabled)
        {
            _gate.Wait();
            try { _setEnabled(enabled); }
            finally { _gate.Release(); }
        }

        /// <summary>Reads and applies labels only after any pending feature commit finishes</summary>
        internal void RefreshLabels()
        {
            _gate.Wait();
            try { _refreshLabels(); }
            finally { _gate.Release(); }
        }

        /// <summary>Applies the final saved labels after queued edits and an older refresh have finished</summary>
        /// <param name="preferences">Preference queue frozen by application shutdown</param>
        /// <param name="pendingRefresh">Last background refresh started before shutdown</param>
        /// <returns>Completion after the final serialized refresh</returns>
        internal async Task CompleteAsync(Task preferences, Task pendingRefresh)
        {
            await preferences.ConfigureAwait(false);
            try { await pendingRefresh.ConfigureAwait(false); }
            catch (Exception ex) { AppLogger.Write("Previous shell labels update failed", ex); }
            await Task.Run(RefreshLabels).ConfigureAwait(false);
        }
    }
}
