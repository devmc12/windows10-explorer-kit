// Isolates potentially blocking file-name and mapped-image queries in a disposable child process
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Principal;
using System.Threading;
using Win10ExplorerKit.Features.Unlocking;
using Win10ExplorerKit.Windows.Permissions;
using Microsoft.Win32.SafeHandles;

namespace Win10ExplorerKit.Windows.Unlocking
{
    internal sealed class UnlockProbe : IDisposable
    {
        // Bound each individual file handle query to one second
        private const int HandleTimeoutMilliseconds = 1000;
        // Mapped-image enumeration gets a small per-process budget inside the total scan deadline
        private const int MappingTimeoutMilliseconds = 3000;
        private UnlockConnection _connection;
        private readonly CancellationToken _token;
        private UnlockTarget[] _targets = Array.Empty<UnlockTarget>();

        /// <summary>Creates a lazy read-only probe for one scan</summary><param name="token">Scan cancellation</param>
        internal UnlockProbe(CancellationToken token) => _token = token;

        /// <summary>Updates the scope sent to replacement query children</summary><param name="targets">Validated targets</param>
        internal void SetTargets(UnlockTarget[] targets) { _targets = targets; Dispose(); }

        /// <summary>Obtains a validated target without blocking the coordinator</summary>
        /// <param name="path">Input path</param><param name="remaining">Remaining scan budget</param><returns>Resolution or incomplete status</returns>
        internal UnlockTarget Resolve(string path, int remaining)
        {
            try
            {
                EnsureConnected();
                UnlockWire.Write(_connection.Pipe, new UnlockFrame { Command = "target", Paths = new[] { path } });
                return _connection.Read(Math.Min(remaining, HandleTimeoutMilliseconds), _token).Targets.Single();
            }
            catch (OperationCanceledException) { throw; }
            catch { Dispose(); return new UnlockTarget { Path = path, Reason = "unlock.incomplete" }; }
        }

        /// <summary>Gets file-specific owner candidates without querying unrelated processes</summary>
        /// <param name="path">Validated file path</param><param name="remaining">Remaining scan budget</param><returns>Bounded PID list or failure</returns>
        internal UnlockFrame Users(string path, int remaining)
        {
            try
            {
                EnsureConnected();
                UnlockWire.Write(_connection.Pipe, new UnlockFrame { Command = "users", Paths = new[] { path } });
                var reply = _connection.Read(Math.Min(remaining, HandleTimeoutMilliseconds), _token);
                if (reply.ProcessIds?.Length > 10000) throw new InvalidDataException();
                return reply;
            }
            catch (OperationCanceledException) { throw; }
            catch { Dispose(); return new UnlockFrame { Command = "result", Incomplete = true }; }
        }

        /// <summary>Streams matching metadata from one small handle batch instead of one pipe round trip per handle</summary>
        /// <param name="process">Expected process identity</param><param name="handles">At most 64 candidate handles</param>
        /// <param name="remaining">Scan budget</param><param name="report">Matched references</param><returns>Bounded batch outcome</returns>
        internal UnlockFrame Handles(UnlockReference process, ulong[] handles, int remaining, Action<UnlockReference> report)
        {
            try
            {
                EnsureConnected();
                UnlockWire.Write(_connection.Pipe, new UnlockFrame { Command = "handles", Reference = process, Handles = handles });
                var watch = Stopwatch.StartNew();
                int budget = Math.Min(remaining, HandleTimeoutMilliseconds);
                while (true)
                {
                    int left = budget - (int)watch.ElapsedMilliseconds;
                    if (left <= 0) throw new TimeoutException();
                    var reply = _connection.Read(left, _token);
                    if (reply.Command == "done") return reply;
                    if (reply.Command != "reference" || reply.Reference == null) throw new InvalidDataException();
                    report(reply.Reference);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { Dispose(); return new UnlockFrame { Command = "done", Incomplete = true }; }
        }

        /// <summary>Reads one current remote file handle through a bounded child</summary>
        /// <param name="reference">Expected process and handle identity</param><param name="remaining">Remaining scan budget</param>
        /// <returns>Query reply with metadata or a precise error</returns>
        internal UnlockFrame Query(UnlockReference reference, int remaining)
        {
            try
            {
                EnsureConnected();
                UnlockWire.Write(_connection.Pipe, new UnlockFrame { Command = "handle", Reference = reference });
                return _connection.Read(Math.Min(remaining, HandleTimeoutMilliseconds), _token);
            }
            catch (OperationCanceledException) { throw; }
            catch { Dispose(); return new UnlockFrame { Command = "result", Incomplete = true }; }
        }

        /// <summary>Streams only matching mapped files from a bounded process query</summary>
        /// <param name="process">Expected process identity</param><param name="remaining">Remaining scan budget</param>
        /// <param name="report">Matching mapped references</param><returns>Final query status</returns>
        internal UnlockFrame Mappings(UnlockReference process, int remaining, Action<UnlockReference> report)
        {
            try
            {
                EnsureConnected();
                UnlockWire.Write(_connection.Pipe, new UnlockFrame { Command = "mappings", Reference = process });
                var watch = Stopwatch.StartNew();
                int budget = Math.Min(remaining, MappingTimeoutMilliseconds);
                while (true)
                {
                    int left = budget - (int)watch.ElapsedMilliseconds;
                    if (left <= 0) throw new TimeoutException();
                    var reply = _connection.Read(left, _token);
                    if (reply.Command == "done") return reply;
                    if (reply.Command != "reference" || reply.Reference == null) throw new InvalidDataException();
                    report(reply.Reference);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { Dispose(); return new UnlockFrame { Command = "done", Incomplete = true }; }
        }

        /// <summary>Starts at most one active query child and transfers the bounded matching scope</summary>
        private void EnsureConnected()
        {
            _token.ThrowIfCancellationRequested();
            if (_connection != null) return;
            _connection = UnlockConnection.Start(true, false, _token);
            foreach (var target in _targets)
                UnlockWire.Write(_connection.Pipe, new UnlockFrame { Command = "scope", Targets = new[] { target } });
            UnlockWire.Write(_connection.Pipe, new UnlockFrame { Command = "ready" });
            if (_connection.Read(5000, _token).Command != "ready") throw new InvalidDataException();
        }

        /// <summary>Discards only the owned read-only query process when a query stalls</summary>
        public void Dispose() { try { _connection?.Dispose(); } finally { _connection = null; } }

        /// <summary>Serves authenticated metadata requests without exposing any mutation command</summary>
        /// <param name="parentId">Authenticated coordinator</param><param name="nonce">Private channel identity</param><returns>Exit code</returns>
        internal static int Run(int parentId, string nonce)
        {
            try
            {
                using (var pipe = UnlockWire.Connect(parentId, nonce))
                {
                    using (var identity = WindowsIdentity.GetCurrent())
                        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) UnlockService.EnableDebugPrivilege();
                    var targets = new List<UnlockTarget>(); int characters = 0;
                    while (true)
                    {
                        var frame = UnlockWire.ReadAsync(pipe).GetAwaiter().GetResult();
                        if (frame.Command == "ready") break;
                        if (frame.Command != "scope" || frame.Targets == null || frame.Targets.Length != 1 ||
                            targets.Count >= UnlockRequest.MaximumTargets) return 2;
                        var target = frame.Targets[0]; characters += target.Path?.Length ?? UnlockRequest.MaximumCharacters;
                        if (characters > UnlockRequest.MaximumCharacters) return 2;
                        targets.Add(target);
                    }
                    UnlockWire.Write(pipe, new UnlockFrame { Command = "ready" });
                    while (true)
                    {
                        var frame = UnlockWire.ReadAsync(pipe).GetAwaiter().GetResult();
                        try
                        {
                            if (frame.Command == "target" && frame.Paths?.Length == 1)
                            { UnlockWire.Write(pipe, new UnlockFrame { Command = "result", Targets = new[] { UnlockInspection.Target(frame.Paths[0]) } }); continue; }
                            if (frame.Command == "users" && frame.Paths?.Length == 1)
                            { UnlockWire.Write(pipe, new UnlockFrame { Command = "result", ProcessIds = UnlockFileUsers.Query(frame.Paths[0]) }); continue; }
                            var expected = frame.Reference;
                            if (expected == null || expected.ProcessId <= 0 || expected.Started <= 0) return 2;
                            uint access = UnlockNative.QueryProcess | (frame.Command == "handle" || frame.Command == "handles" ? UnlockNative.DuplicateAccess : UnlockNative.MemoryAccess);
                            using (var process = UnlockNative.OpenProcess(access, false, expected.ProcessId))
                            {
                                if (process.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                                if (!UnlockNative.GetProcessTimes(process, out long started, out _, out _, out _) || started != expected.Started)
                                    throw new Win32Exception(1168);
                                if (frame.Command == "handle")
                                {
                                    if (!UnlockNative.DuplicateHandle(process, Pointer(expected.Handle), UnlockNative.GetCurrentProcess(), out var copy, 0, false, 2))
                                        throw new Win32Exception(Marshal.GetLastWin32Error());
                                    using (copy) UnlockWire.Write(pipe, new UnlockFrame { Command = "result", Reference = UnlockInspection.FileInfo(copy) });
                                }
                                else if (frame.Command == "handles")
                                {
                                    if (frame.Handles == null || frame.Handles.Length > 64) return 2;
                                    bool incomplete = false;
                                    foreach (ulong handle in frame.Handles)
                                    {
                                        if (!UnlockNative.DuplicateHandle(process, Pointer(handle), UnlockNative.GetCurrentProcess(), out var copy, 0, false, 2))
                                        { if (Marshal.GetLastWin32Error() != 6) incomplete = true; continue; }
                                        using (copy)
                                        {
                                            try
                                            {
                                                var info = UnlockInspection.FileInfo(copy); info.Handle = handle;
                                                if (info.Path != null && targets.Any(target => UnlockMatching.Matches(target, info.Path, info.Identity)))
                                                    UnlockWire.Write(pipe, new UnlockFrame { Command = "reference", Reference = info });
                                            }
                                            catch (Win32Exception error) { if (error.NativeErrorCode != 6) incomplete = true; }
                                        }
                                    }
                                    UnlockWire.Write(pipe, new UnlockFrame { Command = "done", Incomplete = incomplete });
                                }
                                else if (frame.Command == "mappings")
                                {
                                    bool incomplete = ReadMappings(process, targets, value =>
                                        UnlockWire.Write(pipe, new UnlockFrame { Command = "reference", Reference = value }));
                                    UnlockWire.Write(pipe, new UnlockFrame { Command = "done", Incomplete = incomplete });
                                }
                                else return 2;
                            }
                        }
                        catch (Win32Exception error)
                        { UnlockWire.Write(pipe, new UnlockFrame { Command = frame.Command == "mappings" || frame.Command == "handles" ? "done" : "result", ErrorCode = error.NativeErrorCode }); }
                    }
                }
            }
            catch (IOException) { return 0; }
            catch (Exception error) { AppLogger.Write("Unlock probe failed", error); return 2; }
        }

        /// <summary>Enumerates mapped and image-backed regions without reading their contents</summary>
        /// <param name="process">Memory-query handle</param><param name="targets">Current target scope</param><param name="report">Matched references</param>
        /// <returns>Whether any mapped name could not be queried</returns>
        private static bool ReadMappings(SafeProcessHandle process, List<UnlockTarget> targets, Action<UnlockReference> report)
        {
            ulong cursor = 0; var allocations = new HashSet<ulong>(); var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool incomplete = false;
            while (UnlockNative.VirtualQueryEx(process, Pointer(cursor), out var region, (UIntPtr)Marshal.SizeOf<UnlockNative.MemoryRegion>()) != UIntPtr.Zero)
            {
                ulong next = Value(region.Base) + region.RegionSize.ToUInt64();
                if (next <= cursor || (IntPtr.Size == 4 && next > uint.MaxValue)) return incomplete;
                cursor = next;
                if (region.State != 0x1000 || (region.Type != 0x40000 && region.Type != 0x1000000) ||
                    !allocations.Add(Value(region.AllocationBase))) continue;
                var path = new StringBuilder(32768);
                if (UnlockNative.GetMappedFileName(process, region.Base, path, path.Capacity) == 0)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != 87 && error != 299) incomplete = true;
                    continue;
                }
                string name = path.ToString();
                if (!names.Add(name)) continue;
                string identity = null;
                bool matches = targets.Any(target => UnlockMatching.Matches(target, name, null));
                if (!matches && name.StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase) &&
                    targets.Any(target => !target.Directory && target.Identity != null))
                {
                    using (var file = PermissionNative.Open(@"\\?\GLOBALROOT" + name, 0, 7, IntPtr.Zero, 3, UnlockNative.FileFlags, IntPtr.Zero))
                        if (!file.IsInvalid && PermissionNative.GetFileInformationByHandle(file, out var info))
                            identity = UnlockInspection.FileIdentity(info, name);
                    matches = targets.Any(target => UnlockMatching.Matches(target, name, identity));
                }
                if (matches) report(new UnlockReference { Path = name, Identity = identity, Kind = region.Type == 0x1000000 ? "image" : "mapping" });
            }
            return incomplete || Marshal.GetLastWin32Error() != 87;
        }

        /// <summary>Preserves unsigned addresses above two GiB on native 32-bit Windows</summary>
        /// <param name="pointer">Native address</param><returns>Unsigned address</returns>
        internal static ulong Value(IntPtr pointer) => IntPtr.Size == 8 ? unchecked((ulong)pointer.ToInt64()) : unchecked((uint)pointer.ToInt32());

        /// <summary>Preserves all bits of a native-width unsigned handle or address</summary>
        /// <param name="value">Native scalar</param><returns>Pointer-sized representation</returns>
        internal static IntPtr Pointer(ulong value) => IntPtr.Size == 8 ? new IntPtr(unchecked((long)value)) : new IntPtr(unchecked((int)value));
    }
}
