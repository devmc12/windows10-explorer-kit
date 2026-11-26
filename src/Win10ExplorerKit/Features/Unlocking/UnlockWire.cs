// Authenticates short-lived unlock helpers and bounds every pipe frame
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Win10ExplorerKit.Features.Unlocking
{
    internal sealed class UnlockFrame
    {
        public string Command { get; set; }
        public string Operation { get; set; }
        public string[] Paths { get; set; }
        public UnlockTarget[] Targets { get; set; }
        public UnlockReference Reference { get; set; }
        public int[] ProcessIds { get; set; }
        public ulong[] Handles { get; set; }
        public UnlockResult Result { get; set; }
        public bool Incomplete { get; set; }
        public bool NeedsElevation { get; set; }
        public bool RestartExplorer { get; set; }
        public bool Canceled { get; set; }
        public int Count { get; set; }
        public int ErrorCode { get; set; }
    }

    internal static class UnlockWire
    {
        // One MiB bounds a single framed JSON allocation
        internal const int MaximumFrameBytes = 1024 * 1024;
        // Only these endpoint names belong to this feature
        internal const string PipePrefix = "Win10ExplorerKit.Unlock.";

        /// <summary>Writes one bounded DTO to a private channel</summary>
        /// <param name="pipe">Connected channel</param><param name="frame">Typed payload</param>
        internal static void Write(Stream pipe, UnlockFrame frame)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = MaximumFrameBytes };
            byte[] bytes = Encoding.UTF8.GetBytes(json.Serialize(frame));
            if (bytes.Length > MaximumFrameBytes) throw new InvalidDataException();
            byte[] size = BitConverter.GetBytes(bytes.Length);
            pipe.Write(size, 0, size.Length); pipe.Write(bytes, 0, bytes.Length); pipe.Flush();
        }

        /// <summary>Reads a complete frame while rejecting truncation and oversized payloads</summary>
        /// <param name="pipe">Connected channel</param><returns>Typed frame</returns>
        internal static async Task<UnlockFrame> ReadAsync(Stream pipe)
        {
            byte[] header = await ReadBytesAsync(pipe, 4).ConfigureAwait(false);
            int count = BitConverter.ToInt32(header, 0);
            if (count < 1 || count > MaximumFrameBytes) throw new InvalidDataException();
            byte[] body = await ReadBytesAsync(pipe, count).ConfigureAwait(false);
            return new JavaScriptSerializer { MaxJsonLength = MaximumFrameBytes }.Deserialize<UnlockFrame>(Encoding.UTF8.GetString(body))
                ?? throw new InvalidDataException();
        }

        /// <summary>Handles short reads without retaining excess input</summary>
        /// <param name="pipe">Input stream</param><param name="count">Required bytes</param><returns>Complete buffer</returns>
        private static async Task<byte[]> ReadBytesAsync(Stream pipe, int count)
        {
            var bytes = new byte[count];
            for (int offset = 0; offset < count;)
            {
                int read = await pipe.ReadAsync(bytes, offset, count - offset).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
            }
            return bytes;
        }

        /// <summary>Connects only to the expected same-executable parent and verifies its pipe PID</summary>
        /// <param name="parentId">Initiating process</param><param name="nonce">Random channel identity</param>
        /// <returns>Authenticated child-side pipe</returns>
        internal static NamedPipeClientStream Connect(int parentId, string nonce)
        {
            if (!Guid.TryParseExact(nonce, "N", out _)) throw new InvalidDataException();
            using (var parent = Process.GetProcessById(parentId))
                if (!string.Equals(parent.MainModule.FileName, AppPaths.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException();
            var pipe = new NamedPipeClientStream(".", PipePrefix + nonce, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                pipe.Connect(15000);
                if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid != parentId) throw new UnauthorizedAccessException();
                return pipe;
            }
            catch { pipe.Dispose(); throw; }
        }

        /// <summary>Identifies an authenticated client</summary><param name="pipe">Server channel</param><param name="pid">Client identity</param><returns>Success</returns>
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
        /// <summary>Identifies an authenticated server</summary><param name="pipe">Client channel</param><param name="pid">Server identity</param><returns>Success</returns>
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    }

    internal sealed class UnlockConnection : IDisposable
    {
        // Allow an interactive UAC prompt without blocking the main dispatcher
        private const int ConnectMilliseconds = 120000;
        // Read-only children must connect quickly enough to fit inside the whole scan budget
        private const int ProbeConnectMilliseconds = 1000;
        // Ordinary coordinators never need an interactive consent wait
        private const int WorkerConnectMilliseconds = 10000;
        // Read-only termination must not turn a query timeout into an unlimited process wait
        private const int ReadOnlyExitMilliseconds = 2000;
        internal NamedPipeServerStream Pipe { get; private set; }
        internal Process Process { get; private set; }
        internal bool MutationStarted { get; set; }
        private EventWaitHandle _cancel;
        private CancellationTokenRegistration _registration;
        private SafeFileHandle _probeJob;

        /// <summary>Starts one read-only probe or operation worker with a protected channel</summary>
        /// <param name="probe">Whether the child is restricted to metadata queries</param><param name="elevated">Whether to request UAC</param>
        /// <param name="token">Batch cancellation</param><returns>Authenticated connection</returns>
        internal static UnlockConnection Start(bool probe, bool elevated, CancellationToken token)
        {
            var result = new UnlockConnection();
            string nonce = Guid.NewGuid().ToString("N");
            var pipeSecurity = new PipeSecurity(); pipeSecurity.SetAccessRuleProtection(true, false);
            var eventSecurity = new EventWaitHandleSecurity(); eventSecurity.SetAccessRuleProtection(true, false);
            using (var identity = WindowsIdentity.GetCurrent())
            foreach (var sid in new[] { identity.User, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
            {
                pipeSecurity.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.FullControl, AccessControlType.Allow));
                eventSecurity.AddAccessRule(new EventWaitHandleAccessRule(sid, EventWaitHandleRights.FullControl, AccessControlType.Allow));
            }
            try
            {
                result.Pipe = new NamedPipeServerStream(UnlockWire.PipePrefix + nonce, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536, pipeSecurity);
                result._cancel = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\" + UnlockWire.PipePrefix + nonce,
                    out bool created, eventSecurity);
                if (!created) throw new InvalidOperationException();
                result._registration = token.Register(() => result._cancel.Set());
                token.ThrowIfCancellationRequested();
                int parent; using (var process = System.Diagnostics.Process.GetCurrentProcess()) parent = process.Id;
                var start = new ProcessStartInfo(AppPaths.ExecutablePath, (probe ? "--unlock-probe " : "--unlock-worker ") + parent + " " + nonce)
                    { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };
                if (elevated) start.Verb = "runas";
                result.Process = System.Diagnostics.Process.Start(start);
                if (probe) result._probeJob = Windows.Unlocking.UnlockProbeJob.Attach(result.Process);
                Task waiting = result.Pipe.WaitForConnectionAsync();
                if (!waiting.Wait(elevated ? ConnectMilliseconds : probe ? ProbeConnectMilliseconds : WorkerConnectMilliseconds, token))
                { _ = ObserveAsync(waiting); throw new TimeoutException(); }
                if (!UnlockWire.GetNamedPipeClientProcessId(result.Pipe.SafePipeHandle, out uint peer) || peer != result.Process.Id)
                    throw new UnauthorizedAccessException();
                token.ThrowIfCancellationRequested();
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        /// <summary>Waits for one query reply within the caller's budget</summary>
        /// <param name="milliseconds">Remaining timeout</param><param name="token">Cancellation</param><returns>Complete frame</returns>
        internal UnlockFrame Read(int milliseconds, CancellationToken token)
        {
            Task<UnlockFrame> read = UnlockWire.ReadAsync(Pipe);
            try
            {
                if (!read.Wait(milliseconds, token)) throw new TimeoutException();
                return read.GetAwaiter().GetResult();
            }
            catch
            {
                Pipe.Dispose();
                _ = ObserveAsync(read);
                throw;
            }
        }

        /// <summary>Observes reads interrupted by a disposed or timed-out pipe</summary>
        /// <param name="read">Abandoned read</param><returns>Observed completion</returns>
        private static async Task ObserveAsync(Task read) { try { await read.ConfigureAwait(false); } catch { } }

        /// <summary>Stops only owned helpers, allowing an in-flight mutation to finish before releasing ownership</summary>
        public void Dispose()
        {
            _registration.Dispose();
            _cancel?.Set(); Pipe?.Dispose();
            _probeJob?.Dispose(); _probeJob = null;
            try
            {
                if (Process == null) return;
                try
                {
                    if (MutationStarted) Process.WaitForExit();
                    else if (!Process.WaitForExit(200))
                    {
                        try { Process.Kill(); }
                        catch (Win32Exception error) when (error.NativeErrorCode == 5 && Process.WaitForExit(ReadOnlyExitMilliseconds)) { }
                        if (!Process.WaitForExit(ReadOnlyExitMilliseconds)) throw new TimeoutException("Read-only worker termination pending");
                    }
                }
                catch (InvalidOperationException) { }
                finally { Process.Dispose(); Process = null; }
            }
            finally { _cancel?.Dispose(); _cancel = null; }
        }
    }
}
