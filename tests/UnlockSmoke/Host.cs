// Invokes production unlock workers against owned fixture processes without touching user programs
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Win10ExplorerKit.Features.Unlocking;
using Win10ExplorerKit.Windows.Unlocking;

internal static class UnlockSmoke
{
    private static string _root;
    private static readonly List<string> Report = new List<string>();
    private static readonly List<Process> Owned = new List<Process>();
    private static readonly List<EventWaitHandle> Events = new List<EventWaitHandle>();
    private static int _checks;
    private static bool _coreOnly;

    /// <summary>Resolves the unchanged production assembly before native worker entry points run</summary>
    /// <param name="args">Worker mode or empty harness arguments</param><returns>Exit status</returns>
    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        return Run(args);
    }

    /// <summary>Loads product dependencies from the isolated copy</summary>
    /// <param name="sender">Domain</param><param name="args">Assembly identity</param><returns>Copied assembly</returns>
    private static Assembly Resolve(object sender, ResolveEventArgs args)
    {
        string name = new AssemblyName(args.Name).Name;
        string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "product", name + (name == "Win10ExplorerKit" ? ".exe" : ".dll"));
        return File.Exists(path) ? Assembly.LoadFrom(path) : null;
    }

    /// <summary>Creates disposable targets and dispatches production worker modes without starting WPF</summary>
    /// <param name="args">Worker mode</param><returns>Zero after verification and cleanup</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string[] args)
    {
        if (args.Length == 3 && args[0] == "--unlock-worker")
            return File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fake-worker")) ? FakeWorker(int.Parse(args[1]), args[2]) : UnlockService.RunWorker(int.Parse(args[1]), args[2]);
        if (args.Length == 3 && args[0] == "--unlock-probe")
            return File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "delay-probe")) ? DelayedProbe(int.Parse(args[1]), args[2]) : UnlockProbe.Run(int.Parse(args[1]), args[2]);
        if (args.Length == 2 && args[0] == "--query") return ReadOnlyQuery(args[1]);
        _coreOnly = args.Contains("--core-only");
        string workspace = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".."));
        _root = Path.Combine(workspace, "unlock-fixtures-" + Guid.NewGuid().ToString("N"));
        int code = 0;
        try
        {
            Directory.CreateDirectory(Path.Combine(_root, "folder 中文"));
            Directory.CreateDirectory(Path.Combine(_root, "folder 中文-other"));
            string target = Path.Combine(_root, "folder 中文", "locked file.txt");
            string other = Path.Combine(_root, "folder 中文-other", "untouched.txt");
            File.WriteAllText(target, "fixture"); File.WriteAllText(other, "untouched");
            File.WriteAllBytes(Path.Combine(_root, "mapped.bin"), new byte[4096]);
            string independentFile = Path.Combine(_root, "independent.txt");
            string sharedFile = Path.Combine(_root, "shared.txt");
            File.WriteAllText(independentFile, "unrelated fixture"); File.WriteAllText(sharedFile, "shared fixture");
            string holder = Path.Combine(_root, "Holder.exe"); File.Copy(Path.Combine(workspace, "Holder.exe"), holder);
            string module = Path.Combine(_root, "Fixture.dll"); File.Copy(Path.Combine(workspace, "Fixture.dll"), module);
            string originalAcl = File.GetAccessControl(target).GetSecurityDescriptorSddlForm(AccessControlSections.All);
            if (args.Contains("--elevation-boundary"))
                VerifyElevationBoundary(holder, target, other, originalAcl);
            else
            {
                var independent = Start(holder, "independent");
                var process = Start(holder, "file");
                Expect(IsLocked(target) && IsLocked(other), "fixture holds both selected and unselected files");
                var scan = Operate("scan", target);
                Expect(scan.References.Any(item => item.ProcessId == process.Id && item.Targets.Contains(target)), "production scan finds the selected file's owner");
                Expect(scan.References.Count(item => item.ProcessId == process.Id && item.Kind == "resource") == 1, "file query returns one direct owner without scanning every handle");
                Expect(!process.HasExited, "query does not terminate its occupant");
                using (var probe = new UnlockProbe(CancellationToken.None))
                {
                    var existing = scan.References.First(item => item.ProcessId == process.Id);
                    var mismatch = probe.Query(new UnlockReference { ProcessId = process.Id, Started = existing.Started + 1, Handle = existing.Handle }, 1000);
                    Expect(mismatch.ErrorCode == 1168, "reused PID identity is rejected before querying its handle");
                }
                var unlocked = Operate("unlock", target);
                Expect(!IsLocked(target), "ordinary unlock releases actual exclusive file access");
                Expect(unlocked.Results.Single().Reason == "unlock.unlocked", "unrelated inaccessible processes do not hide a verified unlock result");
                Expect(!process.HasExited && IsLocked(other), "ordinary unlock retains the process and unrelated handle");
                Expect(File.ReadAllText(target) == "fixture", "ordinary unlock preserves content");
                Expect(File.GetAccessControl(target).GetSecurityDescriptorSddlForm(AccessControlSections.All) == originalAcl, "ordinary unlock preserves security descriptor");
                Stop(process);

                var folderHolder = Start(holder, "file");
                string folder = Path.GetDirectoryName(target);
                var folderScan = Operate("scan", folder);
                Expect(folderScan.References.Any(item => item.ProcessId == folderHolder.Id && item.Path == target), "folder query includes descendant file");
                Expect(!folderScan.References.Any(item => item.Path == other), "similar directory prefix remains outside the scope");
                Operate("force", folder);
                Expect(folderHolder.WaitForExit(5000), "force unlock terminates the exact fixture process");
                Expect(!IsLocked(target) && !IsLocked(other), "terminated fixture releases its handles");

                var mapped = Start(holder, "mapping");
                string mappedFile = Path.Combine(_root, "mapped.bin");
                var mappedScan = Operate("scan", mappedFile, holder, module);
                Expect(mappedScan.References.Any(item => item.ProcessId == mapped.Id && item.Targets.Contains(mappedFile)), "mapped-file occupancy is discovered");
                Expect(mappedScan.References.Any(item => item.ProcessId == mapped.Id && item.Targets.Contains(holder)), "running executable occupancy is discovered");
                Expect(mappedScan.References.Any(item => item.ProcessId == mapped.Id && item.Targets.Contains(module)), "loaded DLL occupancy is discovered");
                var ordinaryMapping = Operate("unlock", mappedFile);
                Expect(!mapped.HasExited && ordinaryMapping.References.Any(item => item.ProcessId == mapped.Id && item.Targets.Contains(mappedFile)), "ordinary unlocking retains a mapping and does not terminate its process");
                Operate("force", mappedFile);
                Expect(mapped.WaitForExit(5000), "force unlock handles a mapped-file occupant");
                Expect(File.ReadAllText(other) == "untouched", "unselected content stays unchanged");
                Expect(!independent.HasExited && IsLocked(independentFile), "unrelated process and its exclusive handle remain untouched");
                var sharedFirst = Start(holder, "shared"); var sharedSecond = Start(holder, "shared");
                var sharedScan = Operate("scan", sharedFile);
                Expect(sharedScan.References.Any(item => item.ProcessId == sharedFirst.Id) && sharedScan.References.Any(item => item.ProcessId == sharedSecond.Id),
                    "one batch discovers multiple occupants of the same file");
                Operate("unlock", sharedFile);
                Expect(!IsLocked(sharedFile) && !sharedFirst.HasExited && !sharedSecond.HasExited, "ordinary unlocking releases all matching processes without terminating them");
                VerifyQueryCancellation();
                VerifyWorkerProtocol(target);
            }
            Log("PASS: " + _checks + " native assertions");
        }
        catch (Exception error) { Log("FAIL: " + error.GetType().Name + ": " + error.Message + Environment.NewLine + error.StackTrace); code = 1; }
        finally
        {
            foreach (var process in Owned) { try { Stop(process); } finally { process.Dispose(); } }
            foreach (var handle in Events) handle.Dispose();
            try
            {
                string resolved = Path.GetFullPath(_root);
                if (Path.GetDirectoryName(resolved) != workspace || !Path.GetFileName(resolved).StartsWith("unlock-fixtures-", StringComparison.Ordinal))
                    throw new InvalidOperationException("Unexpected cleanup root");
                if (Directory.Exists(resolved)) Directory.Delete(resolved, true);
                Log("PASS: all owned fixture processes and files cleaned up");
            }
            catch (Exception error) { Log("CLEANUP FAILED: " + error.Message); code = 1; }
            File.WriteAllLines(Path.Combine(workspace, "report.txt"), Report);
        }
        return code;
    }

    /// <summary>Measures the production discovery route without enabling either unlock operation</summary>
    /// <param name="path">Explicitly supplied file</param><returns>Zero when the query completed</returns>
    private static int ReadOnlyQuery(string path)
    {
        var watch = Stopwatch.StartNew();
        var report = UnlockService.RunAsync(new UnlockRequest { Operation = "scan", Paths = new[] { Path.GetFullPath(path) } }, null,
            CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine("Read-only query: " + watch.ElapsedMilliseconds + " ms; " + string.Join(",", report.Results.Select(item => item.Reason)));
        foreach (var reference in report.References.GroupBy(item => item.ProcessId).Select(group => group.First()))
            Console.WriteLine("Owner: " + reference.ProcessName + "; PID " + reference.ProcessId);
        return report.Incomplete ? 1 : 0;
    }

    /// <summary>Checks one real unlock from an ordinary parent with worker elevation only when required</summary>
    /// <param name="holder">Owned fixture executable</param><param name="target">Selected fixture</param>
    /// <param name="other">Unselected fixture</param><param name="originalAcl">Original target descriptor</param>
    private static void VerifyElevationBoundary(string holder, string target, string other, string originalAcl)
    {
        using (var identity = WindowsIdentity.GetCurrent())
            Expect(!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator), "parent remains unelevated");
        var process = Start(holder, "file");
        Expect(IsLocked(target) && IsLocked(other), "fixture holds selected and unselected files");
        Operate("unlock", target);
        Expect(!IsLocked(target), "production worker unlocks the selected file");
        Expect(!process.HasExited && IsLocked(other), "production unlock preserves the occupant and unrelated handle");
        Expect(File.ReadAllText(target) == "fixture", "production unlock preserves content");
        Expect(File.GetAccessControl(target).GetSecurityDescriptorSddlForm(AccessControlSections.All) == originalAcl,
            "production unlock preserves the security descriptor");
    }

    /// <summary>Starts a holder restricted to this harness's new root and private event names</summary>
    /// <param name="executable">New fixture executable</param><param name="mode">File or mapping occupancy</param><returns>Owned process</returns>
    private static Process Start(string executable, string mode)
    {
        string nonce = Guid.NewGuid().ToString("N"); string readyName = "Local\\UnlockSmoke.Ready." + nonce;
        string stopName = "Local\\UnlockSmoke.Stop." + nonce;
        var ready = new EventWaitHandle(false, EventResetMode.ManualReset, readyName);
        var stop = new EventWaitHandle(false, EventResetMode.ManualReset, stopName);
        Events.Add(ready); Events.Add(stop);
        var process = Process.Start(new ProcessStartInfo(executable, "\"" + _root + "\" " + readyName + " " + stopName + " " + mode)
            { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
        Owned.Add(process);
        Expect(ready.WaitOne(10000), "owned fixture signals readiness");
        return process;
    }

    /// <summary>Stops only a process created by this test</summary><param name="process">Owned holder</param>
    private static void Stop(Process process)
    {
        if (!Owned.Contains(process)) throw new InvalidOperationException("Cannot stop an unowned process");
        if (!process.HasExited) { process.Kill(); process.WaitForExit(); }
    }

    /// <summary>Submits only fixture paths to the actual service</summary>
    /// <param name="operation">Operation</param><param name="paths">Owned targets</param><returns>Worker report</returns>
    private static UnlockReport Operate(string operation, params string[] paths)
    {
        if (paths.Any(path => !Path.GetFullPath(path).StartsWith(_root + "\\", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Unexpected unlock target");
        var watch = Stopwatch.StartNew();
        var request = new UnlockRequest { Operation = operation, Paths = paths };
        // Suppressing the elevation retry exercises ordinary-token native actions without granting any extra rights
        var report = _coreOnly ? UnlockEngine.Run(request, (uint)Process.GetCurrentProcess().SessionId, true, CancellationToken.None, null, () => { })
            : UnlockService.RunAsync(request, null, CancellationToken.None).GetAwaiter().GetResult();
        if (_coreOnly) foreach (var reference in report.References) reference.Path = UnlockInspection.DisplayPath(reference.Path);
        Log(operation + ": " + string.Join(",", report.Results.Select(item => item.Reason)) + "; references " + report.References.Count + "; seconds " + watch.Elapsed.TotalSeconds.ToString("F1"));
        return report;
    }

    /// <summary>Simulates a hung read-only metadata API inside an authenticated disposable probe</summary>
    /// <param name="parent">Expected coordinator</param><param name="nonce">Private channel</param><returns>Exit code</returns>
    private static int DelayedProbe(int parent, string nonce)
    {
        using (var pipe = UnlockWire.Connect(parent, nonce))
        {
            while (UnlockWire.ReadAsync(pipe).GetAwaiter().GetResult().Command != "ready") { }
            UnlockWire.Write(pipe, new UnlockFrame { Command = "ready" });
            UnlockWire.ReadAsync(pipe).GetAwaiter().GetResult(); Thread.Sleep(30000);
        }
        return 0;
    }

    /// <summary>Checks timeout and cancellation reclaim only the owned query child</summary>
    private static void VerifyQueryCancellation()
    {
        string marker = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "delay-probe");
        File.WriteAllText(marker, "fixture");
        try
        {
            using (var self = Process.GetCurrentProcess())
            {
                var identity = new UnlockReference { ProcessId = self.Id, Started = self.StartTime.ToUniversalTime().ToFileTimeUtc(), Handle = 0 };
                using (var probe = new UnlockProbe(CancellationToken.None))
                {
                    var watch = Stopwatch.StartNew();
                    Expect(probe.Query(identity, 100).Incomplete, "timed-out handle query remains explicitly incomplete");
                    Expect(watch.Elapsed < TimeSpan.FromSeconds(5), "hung query child is reclaimed within its bounded wait");
                }
                using (var stop = new CancellationTokenSource())
                using (var probe = new UnlockProbe(stop.Token))
                {
                    stop.CancelAfter(300);
                    bool canceled = false;
                    try { probe.Query(identity, 1000); } catch (OperationCanceledException) { canceled = true; }
                    Expect(canceled, "cancel interrupts an outstanding read-only query");
                }
            }
        }
        finally { File.Delete(marker); }
    }

    /// <summary>Exercises authenticated mutation acknowledgment and recovery without any native action</summary>
    /// <param name="path">Owned fixture path carried by the production transport</param>
    private static void VerifyWorkerProtocol(string path)
    {
        string marker = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fake-worker");
        string calls = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fake-calls");
        File.WriteAllText(marker, "normal");
        try
        {
            var result = UnlockService.RunAsync(new UnlockRequest { Operation = "unlock", Paths = new[] { path } }, null, CancellationToken.None).GetAwaiter().GetResult();
            Expect(result.Results.Single().Reason == "unlock.free", "authenticated worker acknowledges mutation ownership and returns bounded results");
            File.WriteAllText(marker, "interrupt"); File.WriteAllText(calls, "");
            var recovered = UnlockService.RunAsync(new UnlockRequest { Operation = "force", Paths = new[] { path } }, null, CancellationToken.None).GetAwaiter().GetResult();
            Expect(recovered.Results.Single().Reason == "unlock.free", "interrupted mutation replies trigger a read-only verification");
            Expect(File.ReadAllLines(calls).SequenceEqual(new[] { "force", "scan" }), "uncertain mutations are never automatically repeated");
            using (var stop = new CancellationTokenSource())
            {
                stop.Cancel();
                var canceled = UnlockService.RunAsync(new UnlockRequest { Operation = "unlock", Paths = new[] { path } }, null, stop.Token).GetAwaiter().GetResult();
                Expect(canceled.Canceled && File.ReadAllLines(calls).Length == 2, "pre-canceled batches do not start an action worker");
            }
            File.WriteAllText(marker, "needs-elevation"); File.WriteAllText(calls, "");
            var deniedQuery = UnlockService.RunAsync(new UnlockRequest { Operation = "scan", Paths = new[] { path } }, null,
                CancellationToken.None).GetAwaiter().GetResult();
            Expect(deniedQuery.Results.Single().Reason == "unlock.denied", "denied discovery preserves its result without requesting UAC");
            Expect(File.ReadAllLines(calls).SequenceEqual(new[] { "scan" }), "read-only discovery never repeats as an elevated scan");
        }
        finally { File.Delete(marker); if (File.Exists(calls)) File.Delete(calls); }
    }

    /// <summary>Implements a test-only peer at the production authenticated process boundary</summary>
    /// <param name="parent">Harness identity</param><param name="nonce">Private channel</param><returns>Exit status</returns>
    private static int FakeWorker(int parent, string nonce)
    {
        using (var pipe = UnlockWire.Connect(parent, nonce))
        {
            var begin = UnlockWire.ReadAsync(pipe).GetAwaiter().GetResult(); var paths = new List<string>();
            while (true)
            {
                var frame = UnlockWire.ReadAsync(pipe).GetAwaiter().GetResult();
                if (frame.Command == "execute") break;
                paths.AddRange(frame.Paths);
            }
            File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fake-calls"), begin.Operation + Environment.NewLine);
            if (File.ReadAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fake-worker")) == "needs-elevation")
            {
                foreach (string path in paths) UnlockWire.Write(pipe, new UnlockFrame { Command = "result",
                    Result = new UnlockResult { Path = path, Reason = "unlock.denied" } });
                UnlockWire.Write(pipe, new UnlockFrame { Command = "done", NeedsElevation = true });
                return 0;
            }
            if (begin.Operation != "scan")
            {
                UnlockWire.Write(pipe, new UnlockFrame { Command = "mutating" });
                if (UnlockWire.ReadAsync(pipe).GetAwaiter().GetResult().Command != "continue") return 2;
                if (File.ReadAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fake-worker")) == "interrupt") return 0;
            }
            foreach (string path in paths) UnlockWire.Write(pipe, new UnlockFrame { Command = "result", Result = new UnlockResult { Path = path, Reason = "unlock.free" } });
            UnlockWire.Write(pipe, new UnlockFrame { Command = "done" });
        }
        return 0;
    }

    /// <summary>Verifies actual sharing enforcement instead of trusting displayed status</summary>
    /// <param name="path">Fixture</param><returns>Whether another process still prevents an exclusive open</returns>
    private static bool IsLocked(string path)
    {
        try { using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return false; }
        catch (IOException) { return true; }
    }

    /// <summary>Records native assertions</summary><param name="condition">Observed outcome</param><param name="message">Description</param>
    private static void Expect(bool condition, string message) { _checks++; if (!condition) throw new InvalidOperationException(message); }
    /// <summary>Writes only test summaries without user paths or account details</summary><param name="message">Summary</param>
    private static void Log(string message) { Report.Add(message); Console.WriteLine(message); }
}
