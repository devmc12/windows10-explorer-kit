// Runs authenticated background unlock batches and keeps the visible application unelevated
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Win10ExplorerKit.Windows.Unlocking;
using Win10ExplorerKit.Windows.Permissions;

namespace Win10ExplorerKit.Features.Unlocking
{
    internal sealed class UnlockUncertainException : Exception
    {
        internal bool RestartExplorer { get; }
        /// <summary>Retains shell recovery intent when a mutation reply is interrupted</summary>
        /// <param name="error">Transport failure</param><param name="restart">Whether Explorer termination was prepared</param>
        internal UnlockUncertainException(Exception error, bool restart) : base("Unlock result unavailable", error) => RestartExplorer = restart;
    }

    internal static class UnlockService
    {
        // Allow a complete scan plus bounded worker startup before reporting a broken channel
        private const int ResponseMilliseconds = 40000;

        /// <summary>Runs one fixed batch off the dispatcher with at most one elevation prompt</summary>
        /// <param name="request">Captured target scope</param><param name="progress">Background progress callback</param>
        /// <param name="token">Cancellation</param><returns>Final results and remaining occupants</returns>
        internal static Task<UnlockReport> RunAsync(UnlockRequest request, Action<int> progress, CancellationToken token)
            => Task.Run(() => Run(request, progress, token));

        /// <summary>Keeps transport, UAC and native waits away from UI callbacks</summary>
        /// <param name="request">Validated operation</param><param name="progress">Progress callback</param><param name="token">Cancellation</param>
        /// <returns>Sanitized batch outcome</returns>
        private static UnlockReport Run(UnlockRequest request, Action<int> progress, CancellationToken token)
        {
            if (!request.IsValid()) throw new ArgumentException(nameof(request));
            try
            {
                AppLogger.Write("Unlock batch " + request.Operation + " started, count " + request.Paths.Length, null);
                var result = Execute(request, false, progress, token);
                if (request.Operation != "scan" && result.NeedsElevation && !token.IsCancellationRequested)
                    result = Execute(request, true, progress, token);
                if (result.RestartExplorer) RestartShell();
                AppLogger.Write("Unlock batch finished, result count " + result.Results.Count, null);
                return result;
            }
            catch (UnlockUncertainException error)
            {
                AppLogger.Write("Unlock result unavailable; querying without repeating actions", error);
                if (error.RestartExplorer) RestartShell();
                try { return Execute(new UnlockRequest { Operation = "scan", Paths = request.Paths }, false, progress, token); }
                catch (Exception failure) { AppLogger.Write("Unlock verification unavailable", failure); return Failure(request, "unlock.incomplete"); }
            }
            catch (OperationCanceledException) { return Failure(request, "unlock.canceled"); }
            catch (Win32Exception error) when (error.NativeErrorCode == 1223) { return Failure(request, "unlock.canceled"); }
            catch (Exception error) { AppLogger.Write("Unlock batch failed", error); return Failure(request, "unlock.incomplete"); }
        }

        /// <summary>Restores a stopped desktop shell from the unelevated application only</summary>
        private static void RestartShell()
        {
            if (GetShellWindow() != IntPtr.Zero) return;
            try
            {
                using (Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
                    { UseShellExecute = true })) { }
            }
            catch (Exception error) { AppLogger.Write("Explorer restart failed", error); }
        }

        /// <summary>Checks whether the current interactive desktop still has a shell</summary><returns>Shell window or zero</returns>
        [DllImport("user32.dll")]
        private static extern IntPtr GetShellWindow();

        /// <summary>Transfers complete input and reads a streamed result without retrying mutations</summary>
        /// <param name="request">Fixed batch</param><param name="elevated">Whether to request administrator access</param>
        /// <param name="progress">Progress callback</param><param name="token">Cancellation</param><returns>Worker report</returns>
        private static UnlockReport Execute(UnlockRequest request, bool elevated, Action<int> progress, CancellationToken token)
        {
            using (var child = UnlockConnection.Start(false, elevated, token))
            {
                UnlockWire.Write(child.Pipe, new UnlockFrame { Command = "begin", Operation = request.Operation, Count = request.Paths.Length });
                foreach (string path in request.Paths) UnlockWire.Write(child.Pipe, new UnlockFrame { Command = "append", Paths = new[] { path } });
                UnlockWire.Write(child.Pipe, new UnlockFrame { Command = "execute" });
                var report = new UnlockReport(); var references = new Dictionary<string, UnlockReference>();
                var groups = new Dictionary<string, List<string>>();
                var scope = request.Paths.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(path => path, path => path, StringComparer.OrdinalIgnoreCase);
                var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int associations = 0, characters = 0;
                try
                {
                    while (true)
                    {
                        var reply = child.Read(child.MutationStarted ? Timeout.Infinite : ResponseMilliseconds, CancellationToken.None);
                        switch (reply.Command)
                        {
                            case "progress": progress?.Invoke(reply.Count); break;
                            case "mutating":
                                child.MutationStarted = true;
                                UnlockWire.Write(child.Pipe, new UnlockFrame { Command = "continue" });
                                break;
                            case "explorer-stopping": report.RestartExplorer = true; break;
                            case "result":
                                if (reply.Result?.Path == null || !scope.ContainsKey(reply.Result.Path) || !results.Add(reply.Result.Path)) throw new InvalidDataException();
                                report.Results.Add(reply.Result); break;
                            case "reference":
                                var reference = reply.Reference;
                                if (reference?.Targets?.Length != 1 || reference.Path == null || reference.Targets[0] == null ||
                                    !scope.TryGetValue(reference.Targets[0], out string target) || ++associations > UnlockEngine.MaximumAssociations)
                                    throw new InvalidDataException();
                                string key = reference.ProcessId + ":" + reference.Started + ":" + reference.Kind + ":" + reference.Handle + ":" + reference.Path;
                                if (references.ContainsKey(key)) groups[key].Add(target);
                                else
                                {
                                    if (report.References.Count >= 20000) throw new InvalidDataException();
                                    characters += reference.Path.Length + (reference.ProcessName?.Length ?? 0) + (reference.ProcessPath?.Length ?? 0);
                                    if (characters > UnlockEngine.MaximumReferenceCharacters) throw new InvalidDataException();
                                    references.Add(key, reference); groups.Add(key, new List<string> { target }); report.References.Add(reference);
                                }
                                break;
                            case "done":
                                if (report.Results.Count != request.Paths.Length) throw new InvalidDataException();
                                foreach (var pair in references) pair.Value.Targets = groups[pair.Key].Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                                report.Incomplete = reply.Incomplete; report.NeedsElevation = reply.NeedsElevation;
                                report.RestartExplorer |= reply.RestartExplorer; report.Canceled = reply.Canceled;
                                return report;
                            default: throw new InvalidDataException();
                        }
                    }
                }
                catch (Exception error) when (child.MutationStarted) { throw new UnlockUncertainException(error, report.RestartExplorer); }
            }
        }

        /// <summary>Retains every target when a worker cannot complete the batch</summary>
        /// <param name="request">Original targets</param><param name="reason">Localized outcome</param><returns>Per-target failure report</returns>
        private static UnlockReport Failure(UnlockRequest request, string reason) => new UnlockReport {
            Incomplete = true, Canceled = reason == "unlock.canceled",
            Results = request.Paths.Select(path => new UnlockResult { Path = path, Reason = reason }).ToList() };

        /// <summary>Runs the headless operation endpoint before initializing WPF or user configuration</summary>
        /// <param name="parentId">Authenticated main application</param><param name="nonce">Private endpoint identity</param><returns>Worker exit status</returns>
        internal static int RunWorker(int parentId, string nonce)
        {
            try
            {
                using (var pipe = UnlockWire.Connect(parentId, nonce))
                using (var cancelEvent = EventWaitHandle.OpenExisting(@"Local\" + UnlockWire.PipePrefix + nonce))
                using (var stop = new CancellationTokenSource())
                using (var parent = Process.GetProcessById(parentId))
                {
                    Action cancel = () => { try { stop.Cancel(); } catch (ObjectDisposedException) { } };
                    var registered = ThreadPool.RegisterWaitForSingleObject(cancelEvent, (state, timedOut) => cancel(), null, Timeout.Infinite, true);
                    EventHandler exited = (sender, args) => cancel();
                    parent.Exited += exited; parent.EnableRaisingEvents = true;
                    try
                    {
                        if (!UnlockNative.ProcessIdToSessionId(parentId, out uint session)) return 2;
                        bool elevated;
                        using (var identity = WindowsIdentity.GetCurrent())
                            elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                        if (elevated) EnableDebugPrivilege();
                        string callerSid;
                        using (var parentHandle = UnlockNative.OpenProcess(UnlockNative.QueryProcess, false, parentId))
                            callerSid = parentHandle.IsInvalid ? null : UnlockInspection.ProcessUser(parentHandle);
                        if (callerSid == null) return 2;
                        UnlockFrame first = UnlockWire.ReadAsync(pipe).GetAwaiter().GetResult();
                        if (first.Command != "begin" || first.Count < 1 || first.Count > UnlockRequest.MaximumTargets) return 2;
                        var paths = new List<string>(); int characters = 0;
                        while (true)
                        {
                            UnlockFrame frame = UnlockWire.ReadAsync(pipe).GetAwaiter().GetResult();
                            if (frame.Command == "execute") break;
                            if (frame.Command != "append" || frame.Paths?.Length != 1 || paths.Count >= first.Count ||
                                string.IsNullOrWhiteSpace(frame.Paths[0]) || frame.Paths[0].Length > 32767) return 2;
                            characters += frame.Paths[0].Length;
                            if (characters > UnlockRequest.MaximumCharacters) return 2;
                            paths.Add(frame.Paths[0]);
                        }
                        var request = new UnlockRequest { Operation = first.Operation, Paths = paths.ToArray() };
                        if (paths.Count != first.Count || !request.IsValid()) return 2;
                        var report = UnlockEngine.Run(request, session, elevated, stop.Token,
                            count => UnlockWire.Write(pipe, new UnlockFrame { Command = "progress", Count = count }),
                            () =>
                            {
                                UnlockWire.Write(pipe, new UnlockFrame { Command = "mutating" });
                                if (UnlockWire.ReadAsync(pipe).GetAwaiter().GetResult().Command != "continue") throw new InvalidDataException();
                            }, callerSid,
                            () => UnlockWire.Write(pipe, new UnlockFrame { Command = "explorer-stopping" }));
                        foreach (var result in report.Results) UnlockWire.Write(pipe, new UnlockFrame { Command = "result", Result = result });
                        foreach (var reference in report.References)
                        {
                            var targets = reference.Targets;
                            reference.Path = UnlockInspection.DisplayPath(reference.Path);
                            foreach (string target in targets)
                            {
                                reference.Targets = new[] { target };
                                UnlockWire.Write(pipe, new UnlockFrame { Command = "reference", Reference = reference });
                            }
                        }
                        UnlockWire.Write(pipe, new UnlockFrame { Command = "done", Incomplete = report.Incomplete,
                            NeedsElevation = report.NeedsElevation && !elevated, RestartExplorer = report.RestartExplorer, Canceled = report.Canceled });
                    }
                    finally { registered.Unregister(null); parent.Exited -= exited; }
                }
                return 0;
            }
            catch (IOException) { return 0; }
            catch (Exception error) { AppLogger.Write("Unlock worker failed", error); return 2; }
        }

        /// <summary>Enables only process-inspection privilege when the elevated token actually holds it</summary>
        internal static void EnableDebugPrivilege()
        {
            if (!PermissionNative.OpenProcessToken(new IntPtr(-1), 0x28, out var token)) throw new Win32Exception(Marshal.GetLastWin32Error());
            using (token)
            {
                if (!PermissionNative.LookupPrivilegeValue(null, "SeDebugPrivilege", out long luid)) throw new Win32Exception(Marshal.GetLastWin32Error());
                var state = new PermissionNative.TokenPrivilege { Count = 1, Luid = luid, Attributes = 2 };
                if (!PermissionNative.AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
                int error = Marshal.GetLastWin32Error();
                if (error != 0) throw new Win32Exception(error);
            }
        }
    }
}
