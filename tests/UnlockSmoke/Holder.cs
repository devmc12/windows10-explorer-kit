// Holds only harness-created files, directories and mappings for native unlock checks
using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Threading;
using Microsoft.Win32.SafeHandles;

internal static class Holder
{
    /// <summary>Creates known locks and waits until the owning harness releases its event</summary>
    /// <param name="args">Owned root, ready event, stop event and fixture mode</param><returns>Process result</returns>
    private static int Main(string[] args)
    {
        string root = Path.GetFullPath(args[0]);
        if (!Path.GetFileName(root).StartsWith("unlock-fixtures-", StringComparison.Ordinal)) return 2;
        using (var ready = EventWaitHandle.OpenExisting(args[1]))
        using (var stop = EventWaitHandle.OpenExisting(args[2]))
        {
            if (args[3] == "mapping")
            {
                Assembly.LoadFrom(Path.Combine(root, "Fixture.dll")).GetType("Fixture").GetMethod("Value").Invoke(null, null);
                using (var mapped = MemoryMappedFile.CreateFromFile(Path.Combine(root, "mapped.bin"), FileMode.Open))
                using (var view = mapped.CreateViewAccessor()) { ready.Set(); stop.WaitOne(); }
            }
            else if (args[3] == "independent" || args[3] == "shared")
            {
                bool shared = args[3] == "shared";
                using (var file = new FileStream(Path.Combine(root, shared ? "shared.txt" : "independent.txt"), FileMode.Open,
                    shared ? FileAccess.Read : FileAccess.ReadWrite, shared ? FileShare.Read : FileShare.None))
                { ready.Set(); stop.WaitOne(); }
            }
            else
            {
                using (var first = new FileStream(Path.Combine(root, "folder 中文", "locked file.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                using (var other = new FileStream(Path.Combine(root, "folder 中文-other", "untouched.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                using (var directory = CreateFile(Path.Combine(root, "folder 中文"), 0x80, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
                {
                    SafeFileHandle duplicate;
                    if (directory.IsInvalid || !DuplicateHandle(new IntPtr(-1), first.SafeFileHandle, new IntPtr(-1), out duplicate, 0, false, 2)) return 3;
                    using (duplicate) { ready.Set(); stop.WaitOne(); }
                }
            }
        }
        return 0;
    }

    /// <summary>Opens only a newly created directory fixture without delete sharing</summary>
    /// <param name="path">Fixture</param><param name="access">Attributes</param><param name="share">Sharing</param><param name="security">Null</param>
    /// <param name="creation">Open existing</param><param name="flags">Directory flag</param><param name="template">Null</param><returns>Owned handle</returns>
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    /// <summary>Creates a second handle to the same owned fixture</summary><param name="source">Self</param><param name="file">Fixture</param><param name="target">Self</param><param name="copy">Owned duplicate</param><param name="access">Same access</param><param name="inherit">No inheritance</param><param name="options">Duplicate options</param><returns>Success</returns>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(IntPtr source, SafeFileHandle file, IntPtr target, out SafeFileHandle copy, uint access, bool inherit, uint options);
}
