// Scans whole batches once and revalidates native identities immediately before unlock actions
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Win10ExplorerKit.Features.Unlocking;
using Win10ExplorerKit.Windows.Permissions;

namespace Win10ExplorerKit.Windows.Unlocking
{
    internal sealed class UnlockSnapshot
    {
        internal UnlockTarget[] Targets;
        internal UnlockReport Report = new UnlockReport();
        internal int Associations;
        internal int ReferenceCharacters;
    }

    internal static class UnlockEngine
    {
        // Each on-demand scan has a thirty-second wall-clock budget
        private const int ScanMilliseconds = 30000;
        // Bound retained matches independently of potentially very large system handle tables
        private const int MaximumReferences = 20000;
        // Overlapping folder selections must not multiply retained associations without a bound
        internal const int MaximumAssociations = 100000;
        // Bound copied file and executable names to sixteen million UTF-16 characters
        internal const int MaximumReferenceCharacters = 16000000;
        // Synchronize allows waiting on exactly the process identity already validated
        private const uint SynchronizeProcess = 0x100000;

        /// <summary>Queries a complete selection and optionally releases its freshly discovered occupants</summary>
        /// <param name="request">Validated operation</param><param name="session">Initiating logon session</param>
        /// <param name="elevated">Whether recovery privileges are available</param><param name="token">Cancellation between actions</param>
        /// <param name="progress">Bounded progress notification</param><param name="mutating">Signals that native mutation is starting</param>
        /// <param name="callerSid">Unelevated initiating account</param><param name="explorerStopped">Records a completed shell termination</param>
        /// <returns>Reverified per-target results and remaining occupants</returns>
        internal static UnlockReport Run(UnlockRequest request, uint session, bool elevated, CancellationToken token,
            Action<int> progress, Action mutating, string callerSid = null, Action explorerStopped = null)
        {
            if (!request.IsValid()) throw new InvalidDataException();
            callerSid = callerSid ?? UnlockInspection.CurrentUser();
            UnlockSnapshot before = Scan(request.Paths, session, token, progress, callerSid, request.Operation == "unlock");
            if (request.Operation == "scan" || token.IsCancellationRequested || (before.Report.NeedsElevation && !elevated)) return before.Report;
            if (!elevated && NeedsMutationAccess(before, request.Operation))
            { before.Report.NeedsElevation = true; return before.Report; }
            var reasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var errors = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var acted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool restartExplorer = false;
            using (var probe = new UnlockProbe(token))
            {
                probe.SetTargets(before.Targets.Where(target => target.Reason == null).ToArray());
                var references = request.Operation == "force" ? before.Report.References.GroupBy(item => item.ProcessId).Select(group => group.First()).ToArray()
                    : before.Report.References.Where(item => item.Kind == "handle").ToArray();
                if (references.Length > 0 && !token.IsCancellationRequested) mutating();
                foreach (var reference in references)
                {
                    if (token.IsCancellationRequested) break;
                    string[] targets = before.Report.References.Where(item => item.ProcessId == reference.ProcessId &&
                        (request.Operation == "force" || item.Handle == reference.Handle)).SelectMany(item => item.Targets).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    try
                    {
                        if (reference.Protection != null) { foreach (string path in targets) reasons[path] = reference.Protection; continue; }
                        using (var process = UnlockNative.OpenProcess(UnlockNative.QueryProcess | (request.Operation == "force" ?
                            UnlockNative.TerminateAccess | SynchronizeProcess : UnlockNative.DuplicateAccess), false, reference.ProcessId))
                        {
                            if (process.IsInvalid)
                            {
                                int error = Marshal.GetLastWin32Error();
                                if (error == 87 || error == 1168) continue;
                                throw new Win32Exception(error);
                            }
                            var identity = UnlockInspection.ProcessInfo(process, reference.ProcessId, session, callerSid);
                            if (identity.Started != reference.Started) continue;
                            if (identity.Protection != null) { foreach (string path in targets) reasons[path] = identity.Protection; continue; }
                            if (request.Operation == "force")
                            {
                                if (!StillOccupies(reference.ProcessId, reference.Started, before, probe)) continue;
                                token.ThrowIfCancellationRequested();
                                if (identity.ProcessName.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)) explorerStopped?.Invoke();
                                if (!UnlockNative.TerminateProcess(process, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
                                UnlockNative.WaitForSingleObject(process, 2000);
                                restartExplorer |= identity.ProcessName.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase);
                            }
                            else if (!CloseHandle(process, identity, reference, before.Targets, probe, token)) continue;
                            foreach (string path in targets) acted.Add(path);
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Win32Exception error)
                    {
                        foreach (string path in targets)
                        { reasons[path] = error.NativeErrorCode == 5 ? "unlock.denied" : "unlock.incomplete"; errors[path] = error.NativeErrorCode; }
                        AppLogger.Write("Unlock action failed, code " + error.NativeErrorCode, error);
                    }
                    catch (Exception error)
                    { foreach (string path in targets) reasons[path] = "unlock.incomplete"; AppLogger.Write("Unlock action failed", error); }
                }
            }
            // Verification must not repeat a close operation even when the original native call reported an error
            var after = Scan(request.Paths, session, CancellationToken.None, progress, callerSid);
            after.Report.NeedsElevation = false;
            after.Report.RestartExplorer = restartExplorer;
            after.Report.Canceled = token.IsCancellationRequested;
            foreach (var result in after.Report.Results)
            {
                if (token.IsCancellationRequested && !acted.Contains(result.Path) && !reasons.ContainsKey(result.Path) &&
                    before.Report.References.Any(item => item.Targets.Contains(result.Path, StringComparer.OrdinalIgnoreCase))) result.Reason = "unlock.canceled";
                else if (result.Reason == "unlock.occupied")
                    result.Reason = reasons.TryGetValue(result.Path, out string reason) ? reason : "unlock.stillOccupied";
                else if (result.Reason == "unlock.free" && acted.Contains(result.Path)) result.Reason = "unlock.unlocked";
                if (errors.TryGetValue(result.Path, out int code)) result.ErrorCode = code;
            }
            return after.Report;
        }

        /// <summary>Queries file owners directly and scans open-object metadata only for directories or unlock actions</summary>
        /// <param name="paths">Selected local objects</param><param name="session">Initiating session</param>
        /// <param name="token">Cancellation</param><param name="progress">Bounded progress callback</param>
        /// <param name="callerSid">Unelevated initiating account</param><param name="details">Whether matching file handles are needed for normal unlocking</param>
        /// <returns>Complete or explicitly partial snapshot</returns>
        internal static UnlockSnapshot Scan(string[] paths, uint session, CancellationToken token, Action<int> progress,
            string callerSid = null, bool details = false)
        {
            var result = new UnlockSnapshot(); var targets = new List<UnlockTarget>();
            var watch = Stopwatch.StartNew(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var probe = new UnlockProbe(token))
            {
                try
                {
                    foreach (string path in paths)
                    {
                        token.ThrowIfCancellationRequested();
                        var target = watch.ElapsedMilliseconds < ScanMilliseconds ? probe.Resolve(path, Remaining(watch))
                            : new UnlockTarget { Path = path, Reason = "unlock.incomplete" };
                        targets.Add(target);
                        result.Report.NeedsElevation |= target.Reason == "unlock.denied";
                        result.Report.Incomplete |= target.Reason == "unlock.incomplete";
                    }
                    result.Targets = targets.ToArray();
                    var valid = targets.Where(target => target.Reason == null).ToArray();
                    var directories = valid.Where(target => target.Directory).ToArray();
                    var identities = new Dictionary<int, UnlockReference>();
                    var owners = new HashSet<int>();
                    int completed = 0;
                    foreach (var target in valid.Where(target => !target.Directory))
                    {
                        token.ThrowIfCancellationRequested();
                        if (watch.ElapsedMilliseconds >= ScanMilliseconds) { target.Reason = "unlock.incomplete"; result.Report.Incomplete = true; continue; }
                        var reply = probe.Users(target.Path, Remaining(watch));
                        if (reply.Incomplete || reply.ErrorCode != 0 || reply.ProcessIds == null)
                        {
                            target.Reason = reply.ErrorCode == 5 ? "unlock.denied" : "unlock.incomplete";
                            target.ErrorCode = reply.ErrorCode;
                            result.Report.NeedsElevation |= reply.ErrorCode == 5;
                            result.Report.Incomplete = true;
                            continue;
                        }
                        foreach (int pid in reply.ProcessIds)
                        {
                            if (!identities.TryGetValue(pid, out var identity))
                            {
                                using (var process = UnlockNative.OpenProcess(UnlockNative.QueryProcess, false, pid))
                                {
                                    try
                                    {
                                        if (process.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                                        identity = UnlockInspection.ProcessInfo(process, pid, session, callerSid);
                                    }
                                    catch (Win32Exception error)
                                    {
                                        if (error.NativeErrorCode == 87 || error.NativeErrorCode == 1168) continue;
                                        identity = new UnlockReference { ProcessId = pid, ProcessName = pid.ToString() };
                                        result.Report.NeedsElevation |= error.NativeErrorCode == 5;
                                    }
                                }
                                identities[pid] = identity;
                            }
                            if (string.Equals(identity.ProcessPath, AppPaths.ExecutablePath, StringComparison.OrdinalIgnoreCase)) continue;
                            owners.Add(pid);
                            Add(result, new[] { target }, identity, new UnlockReference { Path = target.NativePath,
                                Identity = target.Identity, Kind = "resource" }, seen);
                        }
                        progress?.Invoke(++completed);
                    }
                    if (directories.Length > 0 || (details && owners.Count > 0))
                    {
                        var scope = details ? valid : directories;
                        probe.SetTargets(scope);
                        InspectHandles(result, scope, directories, identities, owners, session, callerSid, probe, watch, seen, token, progress);
                    }
                }
                catch (OperationCanceledException) { result.Report.Canceled = true; }
                catch (Exception error) { result.Report.Incomplete = true; AppLogger.Write("Unlock scan failed", error); }
            }
            result.Targets = targets.ToArray();
            return Complete(result, paths, token);
        }

        /// <summary>Inspects only known file owners unless directory descendants require a system handle snapshot</summary>
        /// <param name="result">Collected evidence</param><param name="scope">Handle matching scope</param><param name="directories">Directory matching scope</param>
        /// <param name="identities">Cached process metadata</param><param name="owners">Known file owners</param><param name="session">Caller session</param>
        /// <param name="callerSid">Caller account</param><param name="probe">Disposable query worker</param><param name="watch">Whole scan clock</param>
        /// <param name="seen">Duplicate suppression</param><param name="token">Cancellation</param><param name="progress">Progress callback</param>
        private static void InspectHandles(UnlockSnapshot result, UnlockTarget[] scope, UnlockTarget[] directories,
            Dictionary<int, UnlockReference> identities, HashSet<int> owners, uint session, string callerSid, UnlockProbe probe,
            Stopwatch watch, HashSet<string> seen, CancellationToken token, Action<int> progress)
        {
            List<UnlockNative.HandleEntry> table; ushort fileType;
            using (var typeFile = PermissionNative.Open(AppPaths.ExecutablePath, 0, 7, IntPtr.Zero, 3, UnlockNative.FileFlags, IntPtr.Zero))
            {
                if (typeFile.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                int self; using (var process = Process.GetCurrentProcess()) self = process.Id;
                table = UnlockInspection.Snapshot();
                ulong value = UnlockProbe.Value(typeFile.DangerousGetHandle());
                fileType = table.First(entry => entry.ProcessId.ToUInt64() == (ulong)self && entry.Value.ToUInt64() == value).Type;
            }
            var byProcess = table.Where(entry => entry.Type == fileType && entry.ProcessId.ToUInt64() > 4 && entry.ProcessId.ToUInt64() <= int.MaxValue)
                .GroupBy(entry => (int)entry.ProcessId.ToUInt64()).ToDictionary(group => group.Key, group => group.ToArray());
            var processIds = new HashSet<int>(owners);
            if (directories.Length > 0)
            {
                processIds.UnionWith(byProcess.Keys);
                foreach (var process in Process.GetProcesses()) { using (process) if (process.Id > 4) processIds.Add(process.Id); }
            }
            int completed = 0;
            foreach (int pid in processIds)
            {
                token.ThrowIfCancellationRequested();
                if (watch.ElapsedMilliseconds >= ScanMilliseconds || result.Report.References.Count >= MaximumReferences)
                { result.Report.Incomplete = true; break; }
                if (!identities.TryGetValue(pid, out var identity))
                {
                    using (var process = UnlockNative.OpenProcess(UnlockNative.QueryProcess, false, pid))
                    {
                        try
                        {
                            if (process.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                            identity = UnlockInspection.ProcessInfo(process, pid, session, callerSid);
                        }
                        catch (Win32Exception error)
                        {
                            if (error.NativeErrorCode != 87 && error.NativeErrorCode != 1168) result.Report.Incomplete = true;
                            result.Report.NeedsElevation |= error.NativeErrorCode == 5;
                            continue;
                        }
                    }
                }
                if (string.Equals(identity.ProcessPath, AppPaths.ExecutablePath, StringComparison.OrdinalIgnoreCase)) continue;
                if (identity.Started == 0) { result.Report.Incomplete = true; continue; }
                if (directories.Length > 0)
                    Add(result, directories, identity, new UnlockReference { Path = UnlockInspection.ToNative(identity.ProcessPath), Kind = "image" }, seen);
                if (byProcess.TryGetValue(pid, out var entries))
                for (int offset = 0; offset < entries.Length; offset += 64)
                {
                    token.ThrowIfCancellationRequested();
                    if (watch.ElapsedMilliseconds >= ScanMilliseconds || result.Report.References.Count >= MaximumReferences)
                    { result.Report.Incomplete = true; break; }
                    var reply = probe.Handles(identity, entries.Skip(offset).Take(64).Select(entry => entry.Value.ToUInt64()).ToArray(), Remaining(watch),
                        item => Add(result, scope, identity, item, seen));
                    AccountFailure(result.Report, reply, owners.Contains(pid) || directories.Length > 0);
                    if (reply.ErrorCode == 5) break;
                }
                if (directories.Length > 0 && watch.ElapsedMilliseconds < ScanMilliseconds)
                    AccountFailure(result.Report, probe.Mappings(identity, Remaining(watch), item => Add(result, directories, identity, item, seen)), true);
                progress?.Invoke(++completed);
            }
        }

        /// <summary>Retains incomplete coverage instead of reporting unavailable process metadata as free</summary>
        /// <param name="report">Scan summary</param><param name="reply">Probe outcome</param><param name="knownOwner">Whether this process is known to use a selected file</param>
        private static void AccountFailure(UnlockReport report, UnlockFrame reply, bool knownOwner)
        {
            report.Incomplete |= reply.Incomplete;
            if (reply.ErrorCode == 5) { report.NeedsElevation |= knownOwner; report.Incomplete = true; }
            else if (reply.ErrorCode != 0 && reply.ErrorCode != 5 && reply.ErrorCode != 6 && reply.ErrorCode != 87 && reply.ErrorCode != 1168 && reply.ErrorCode != 299)
                report.Incomplete = true;
        }

        /// <summary>Adds only selected objects and bounds accumulated discovery state</summary>
        /// <param name="snapshot">Current report</param><param name="targets">Validated scope</param><param name="process">Process identity</param>
        /// <param name="item">File metadata</param><param name="seen">Duplicate suppression</param>
        private static void Add(UnlockSnapshot snapshot, UnlockTarget[] targets, UnlockReference process, UnlockReference item, HashSet<string> seen)
        {
            if (item.Path == null) return;
            string[] matches = targets.Where(target => UnlockMatching.Matches(target, item.Path, item.Identity)).Select(target => target.Path).ToArray();
            if (matches.Length == 0) return;
            string key = process.ProcessId + ":" + process.Started + ":" + item.Kind + ":" + (item.Kind == "handle" ? item.Handle.ToString() : item.Path);
            if (!seen.Add(key)) return;
            int characters = item.Path.Length + (process.ProcessPath?.Length ?? 0) + (process.ProcessName?.Length ?? 0);
            if (snapshot.Report.References.Count >= MaximumReferences || snapshot.Associations + matches.Length > MaximumAssociations ||
                snapshot.ReferenceCharacters + characters > MaximumReferenceCharacters)
            { snapshot.Report.Incomplete = true; return; }
            snapshot.Associations += matches.Length;
            snapshot.ReferenceCharacters += characters;
            item.ProcessId = process.ProcessId; item.Started = process.Started; item.ProcessName = process.ProcessName;
            item.ProcessPath = process.ProcessPath; item.Protection = process.Protection; item.Targets = matches;
            snapshot.Report.References.Add(item);
        }

        /// <summary>Builds per-target status without interpreting failed discovery as no occupancy</summary>
        /// <param name="snapshot">Native discovery</param><param name="paths">Original selection</param><param name="token">Cancellation</param>
        /// <returns>Finalized snapshot</returns>
        private static UnlockSnapshot Complete(UnlockSnapshot snapshot, string[] paths, CancellationToken token)
        {
            snapshot.Targets = snapshot.Targets ?? Array.Empty<UnlockTarget>();
            foreach (string path in paths)
            {
                var target = snapshot.Targets.FirstOrDefault(item => item.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
                string reason = target?.Reason;
                if (reason == null)
                    reason = token.IsCancellationRequested ? "unlock.canceled" : snapshot.Report.References.Any(item => item.Targets.Contains(path, StringComparer.OrdinalIgnoreCase))
                        ? "unlock.occupied" : snapshot.Report.Incomplete || target == null ? "unlock.incomplete" : "unlock.free";
                snapshot.Report.Results.Add(new UnlockResult { Path = path, Reason = reason, ErrorCode = target?.ErrorCode ?? 0 });
            }
            return snapshot;
        }

        /// <summary>Requires live evidence that an identified process still occupies this batch</summary>
        /// <param name="pid">Process identity</param><param name="started">Expected creation time</param><param name="snapshot">Candidate references</param>
        /// <param name="probe">Bounded query child</param><returns>Whether current occupancy was confirmed</returns>
        private static bool StillOccupies(int pid, long started, UnlockSnapshot snapshot, UnlockProbe probe)
        {
            foreach (var target in snapshot.Targets.Where(item => !item.Directory && item.Reason == null))
            {
                var current = probe.Resolve(target.Path, 1000);
                if (current.Reason != null || (target.Identity != null && current.Identity != target.Identity)) continue;
                if (probe.Users(target.Path, 1000).ProcessIds?.Contains(pid) == true) return true;
            }
            foreach (var reference in snapshot.Report.References.Where(item => item.ProcessId == pid && item.Kind == "handle"))
            {
                var reply = probe.Query(reference, 1000);
                if (reply.Reference?.Path != null && snapshot.Targets.Any(target => UnlockMatching.Matches(target, reply.Reference.Path, reply.Reference.Identity))) return true;
            }
            bool found = false;
            probe.Mappings(new UnlockReference { ProcessId = pid, Started = started }, 3000, item => found = true);
            return found;
        }

        /// <summary>Requests elevation only for identified occupants before any irreversible action starts</summary>
        /// <param name="snapshot">Fresh target evidence</param><param name="operation">Normal or force unlock</param><returns>Whether known targets require an elevated worker</returns>
        private static bool NeedsMutationAccess(UnlockSnapshot snapshot, string operation)
        {
            foreach (var reference in snapshot.Report.References.GroupBy(item => item.ProcessId).Select(group => group.First()))
            {
                if (reference.Protection != null) continue;
                using (var process = UnlockNative.OpenProcess(UnlockNative.QueryProcess |
                    (operation == "force" ? UnlockNative.TerminateAccess : UnlockNative.DuplicateAccess), false, reference.ProcessId))
                    if (process.IsInvalid && Marshal.GetLastWin32Error() == 5) return true;
            }
            return false;
        }

        /// <summary>Validates a held duplicate and a fresh handle-table identity before one close attempt</summary>
        /// <param name="process">Authorized source process</param><param name="identity">Current process identity</param><param name="reference">Candidate handle</param>
        /// <param name="targets">Fixed target scope</param><param name="probe">Bounded metadata query</param><param name="token">Cancellation</param>
        /// <returns>Whether a close attempt succeeded</returns>
        private static bool CloseHandle(SafeProcessHandle process, UnlockReference identity, UnlockReference reference,
            UnlockTarget[] targets, UnlockProbe probe, CancellationToken token)
        {
            if (!UnlockNative.DuplicateHandle(process, UnlockProbe.Pointer(reference.Handle), UnlockNative.GetCurrentProcess(), out var held, 0, false, 2))
            { int error = Marshal.GetLastWin32Error(); if (error == 6) return false; throw new Win32Exception(error); }
            using (held)
            using (var self = Process.GetCurrentProcess())
            {
                var reply = probe.Query(new UnlockReference { ProcessId = self.Id, Started = self.StartTime.ToUniversalTime().ToFileTimeUtc(),
                    Handle = unchecked((ulong)held.DangerousGetHandle().ToInt64()) }, 1000);
                if (reply.Reference?.Path == null || !targets.Any(target => UnlockMatching.Matches(target, reply.Reference.Path, reply.Reference.Identity))) return false;
                var table = UnlockInspection.Snapshot();
                var original = table.FirstOrDefault(entry => entry.ProcessId.ToUInt64() == (ulong)identity.ProcessId && entry.Value.ToUInt64() == reference.Handle);
                var local = table.FirstOrDefault(entry => entry.ProcessId.ToUInt64() == (ulong)self.Id && entry.Value.ToUInt64() == unchecked((ulong)held.DangerousGetHandle().ToInt64()));
                if (original.Object == IntPtr.Zero || original.Object != local.Object) return false;
                token.ThrowIfCancellationRequested();
                // Windows offers no atomic compare-and-close; never retry a possibly completed close after an error
                bool success = UnlockNative.DuplicateHandle(process, UnlockProbe.Pointer(reference.Handle), UnlockNative.GetCurrentProcess(), out var closed, 0, false, 3);
                int error = Marshal.GetLastWin32Error(); closed?.Dispose();
                if (!success) throw new Win32Exception(error);
                return true;
            }
        }

        /// <summary>Computes a positive remaining budget for a bounded query</summary>
        /// <param name="watch">Current scan clock</param><returns>Remaining milliseconds</returns>
        private static int Remaining(Stopwatch watch) => Math.Max(1, ScanMilliseconds - (int)watch.ElapsedMilliseconds);
    }
}
