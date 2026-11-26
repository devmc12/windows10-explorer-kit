// Maintains dispatcher-owned unlock targets and serial background batches
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Win10ExplorerKit.Features.Unlocking;

namespace Win10ExplorerKit.UI.ViewModels
{
    internal sealed class UnlockRow : ObservableObject
    {
        public string Path { get; }
        public string Name => System.IO.Path.GetFileName(Path.TrimEnd('\\'));
        private string _reason = "unlock.querying";
        private int _code;
        public string Status => TranslationService.T(_reason) + (_code == 0 ? "" : " (" + _code + ")");
        /// <summary>Creates an in-memory row without opening the target</summary><param name="path">Selected path</param>
        internal UnlockRow(string path) => Path = path;
        /// <summary>Updates localized status on the owning dispatcher</summary><param name="reason">Locale key</param><param name="code">Optional native code</param>
        internal void Set(string reason, int code = 0) { _reason = reason; _code = code; Changed(nameof(Status)); }
        /// <summary>Refreshes the current language without rescanning</summary>
        internal void RefreshLanguage() => Changed(nameof(Status));
    }

    internal sealed class UnlockProcessRow
    {
        public string Name { get; set; }
        public int ProcessId { get; set; }
        public string ProcessPath { get; set; }
    }

    internal sealed class UnlockViewModel : ObservableObject
    {
        // Keep results bounded when many separate shell requests accumulate in one page
        private const int MaximumReferences = 20000;
        private readonly Action<string> _notify;
        private readonly Func<UnlockRequest, Action<int>, CancellationToken, Task<UnlockReport>> _execute;
        private readonly Dictionary<string, UnlockRow> _byPath = new Dictionary<string, UnlockRow>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<UnlockReference> _references = new List<UnlockReference>();
        private CancellationTokenSource _cancel;
        private Task _running = Task.CompletedTask;
        private bool _busy, _stopping, _force;
        public ObservableCollection<UnlockRow> Rows { get; } = new ObservableCollection<UnlockRow>();
        public ObservableCollection<UnlockProcessRow> Processes { get; } = new ObservableCollection<UnlockProcessRow>();
        public bool IsBusy => _busy;
        public bool CanEdit => !_busy && !_stopping;
        public bool CanApply => CanEdit && Rows.Count > 0;
        public bool Force { get => _force; set { _force = value; Changed(); Changed(nameof(ActionLabel)); Changed(nameof(ActionHint)); } }
        public string ActionLabel => TranslationService.T(Force ? "unlock.forceAction" : "unlock.action");
        public string ActionHint => TranslationService.T(Force ? "unlock.forceHint" : "unlock.actionHint");
        public Task Completion => _running;

        /// <summary>Owns page state while workers query or unlock a fixed batch</summary>
        /// <param name="notify">UI feedback</param><param name="execute">Optional isolated runner</param>
        internal UnlockViewModel(Action<string> notify, Func<UnlockRequest, Action<int>, CancellationToken, Task<UnlockReport>> execute = null)
        { _notify = notify; _execute = execute ?? UnlockService.RunAsync; }

        /// <summary>Adds complete bounded selections and queues discovery without unlocking</summary>
        /// <param name="paths">Dropped or forwarded paths</param><returns>Whether the complete addition was accepted</returns>
        internal bool AddPaths(IEnumerable<string> paths)
        {
            string[] normalized;
            try { normalized = paths.Select(path => Path.GetFullPath(path).TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(); }
            catch (Exception error) when (error is ArgumentException || error is NotSupportedException || error is IOException)
            { _notify(TranslationService.T("unlock.unsupported")); return false; }
            string[] additions = normalized.Where(path => !_byPath.ContainsKey(path)).ToArray();
            if (_stopping || Rows.Count + additions.Length > UnlockRequest.MaximumTargets ||
                Rows.Sum(row => (long)row.Path.Length) + additions.Sum(path => (long)path.Length) > UnlockRequest.MaximumCharacters)
            { _notify(TranslationService.T("permissions.limit")); return false; }
            foreach (string path in additions) { var row = new UnlockRow(path); _byPath.Add(path, row); Rows.Add(row); }
            _pending.UnionWith(normalized); Refresh(); StartPending(); return true;
        }

        /// <summary>Captures the entire current list for one fixed batch</summary><returns>Immutable target paths</returns>
        internal string[] SnapshotTargets() => Rows.Select(row => row.Path).ToArray();

        /// <summary>Queues a manual refresh for the current target scope</summary>
        internal void Scan() { if (CanApply) { _pending.UnionWith(SnapshotTargets()); StartPending(); } }

        /// <summary>Executes the chosen mode immediately without a confirmation dialog</summary>
        internal void Apply()
        {
            if (!CanApply) return;
            _busy = true; Refresh();
            _running = RunAsync(new UnlockRequest { Operation = Force ? "force" : "unlock", Paths = SnapshotTargets() });
        }

        /// <summary>Coalesces additions into the next read-only batch without altering an active mutation</summary>
        private void StartPending()
        {
            if (_busy || _stopping || _pending.Count == 0) return;
            var request = new UnlockRequest { Operation = "scan", Paths = _pending.ToArray() }; _pending.Clear();
            _busy = true; Refresh(); _running = RunAsync(request);
        }

        /// <summary>Processes one mutation followed by any later additions using fixed snapshots</summary>
        /// <param name="request">Initial batch</param><returns>Completion after all accepted work and helper cleanup</returns>
        private async Task RunAsync(UnlockRequest request)
        {
            try
            {
                while (request != null && !_stopping)
                {
                    foreach (string path in request.Paths) _byPath[path].Set("unlock.querying");
                    UnlockReport report;
                    using (_cancel = new CancellationTokenSource())
                        report = await _execute(request, null, _cancel.Token);
                    _cancel = null;
                    var scope = new HashSet<string>(request.Paths, StringComparer.OrdinalIgnoreCase);
                    foreach (var reference in _references) reference.Targets = reference.Targets.Where(path => !scope.Contains(path)).ToArray();
                    _references.RemoveAll(reference => reference.Targets.Length == 0);
                    int room = Math.Max(0, MaximumReferences - _references.Count);
                    _references.AddRange(report.References.Take(room));
                    int updated = 0;
                    foreach (var result in report.Results)
                    {
                        if (_byPath.TryGetValue(result.Path, out var row)) row.Set(report.References.Count > room ? "unlock.incomplete" : result.Reason, result.ErrorCode);
                        if (++updated % 128 == 0) await Dispatcher.Yield(DispatcherPriority.Background);
                    }
                    RefreshProcesses();
                    if (!_stopping && request.Operation != "scan")
                    {
                        int success = report.Results.Count(item => item.Reason == "unlock.unlocked" || item.Reason == "unlock.free");
                        int skipped = report.Results.Count(item => item.Reason == "unlock.protectedProcess" || item.Reason == "unlock.protectedTarget" || item.Reason == "unlock.unsupported" || item.Reason == "unlock.link");
                        int canceled = report.Results.Count(item => item.Reason == "unlock.canceled");
                        _notify(TranslationService.T("permissions.summary", success, report.Results.Count - success - skipped - canceled, skipped, canceled));
                    }
                    request = _pending.Count == 0 ? null : new UnlockRequest { Operation = "scan", Paths = _pending.ToArray() };
                    _pending.Clear();
                }
            }
            catch (Exception error) { AppLogger.Write("Unlock page operation failed", error); if (!_stopping) _notify(TranslationService.T("unlock.incomplete")); }
            finally { _cancel = null; _busy = false; Refresh(); }
        }

        /// <summary>Groups occupants of all current targets by process identity</summary>
        private void RefreshProcesses()
        {
            var scope = new HashSet<string>(SnapshotTargets(), StringComparer.OrdinalIgnoreCase);
            Processes.Clear();
            foreach (var group in _references.Where(item => item.Targets.Any(scope.Contains)).GroupBy(item => item.ProcessId + ":" + item.Started))
            {
                var first = group.First();
                Processes.Add(new UnlockProcessRow { Name = first.ProcessName, ProcessId = first.ProcessId, ProcessPath = first.ProcessPath });
            }
        }

        /// <summary>Cancels future actions and queued scans while allowing current native work to finish</summary>
        internal void Cancel()
        {
            foreach (string path in _pending) if (_byPath.TryGetValue(path, out var row)) row.Set("unlock.canceled");
            _pending.Clear(); _cancel?.Cancel();
        }

        /// <summary>Stops accepting targets before the application waits for worker release</summary>
        internal void Stop() { _stopping = true; Cancel(); Refresh(); }

        /// <summary>Clears in-memory targets and results without changing files or processes</summary>
        internal void Clear()
        {
            if (!CanEdit) return;
            Rows.Clear(); _byPath.Clear(); _pending.Clear(); _references.Clear();
            RefreshProcesses(); Refresh();
        }

        /// <summary>Refreshes displayed translations without rerunning native operations</summary>
        internal void RefreshLanguage() { foreach (var row in Rows) row.RefreshLanguage(); RefreshProcesses(); Refresh(); }

        /// <summary>Updates command availability and localized summary labels</summary>
        private void Refresh()
        { Changed(nameof(IsBusy)); Changed(nameof(CanEdit)); Changed(nameof(CanApply)); Changed(nameof(ActionLabel)); Changed(nameof(ActionHint)); }
    }
}
