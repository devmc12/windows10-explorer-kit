// Declares handle, process and memory metadata APIs used by isolated unlock workers
using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Win10ExplorerKit.Windows.Unlocking
{
    internal static class UnlockNative
    {
        // File objects are opened without following their final reparse point
        internal const uint FileFlags = 0x02200000;
        // Limited process metadata access does not request memory or mutation rights
        internal const uint QueryProcess = 0x1000;
        // Remote handles require PROCESS_DUP_HANDLE
        internal const uint DuplicateAccess = 0x40;
        // Remote memory region metadata requires query and read access
        internal const uint MemoryAccess = 0x410;
        // Only this flag terminates an explicitly validated process
        internal const uint TerminateAccess = 1;
        // Native system table class with pointer-sized handle entries
        internal const int ExtendedHandles = 64;
        // Native result requesting a larger system table buffer
        internal const int LengthMismatch = unchecked((int)0xC0000004);
        // Hard allocation limit for a whole-system handle snapshot
        internal const int MaximumSnapshotBytes = 64 * 1024 * 1024;
        // Directory case-sensitivity metadata introduced in Windows 10
        internal const int CaseSensitiveInformation = 23;
        // Directory names are case-sensitive when this flag is set
        internal const uint CaseSensitiveDirectory = 1;

        [StructLayout(LayoutKind.Sequential)]
        internal struct HandleEntry
        {
            internal IntPtr Object;
            internal UIntPtr ProcessId, Value;
            internal uint Access;
            internal ushort BackTrace, Type;
            internal uint Attributes, Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MemoryRegion
        {
            internal IntPtr Base, AllocationBase;
            internal uint AllocationProtect;
            internal UIntPtr RegionSize;
            internal uint State, Protect, Type;
        }

        /// <summary>Reads a bounded snapshot of native system handles</summary>
        /// <param name="kind">Information class</param><param name="buffer">Output allocation</param><param name="length">Allocation size</param>
        /// <param name="needed">Required bytes</param><returns>NTSTATUS</returns>
        [DllImport("ntdll.dll")]
        internal static extern int NtQuerySystemInformation(int kind, IntPtr buffer, int length, out int needed);

        /// <summary>Opens a process for the minimum required operation</summary>
        /// <param name="access">Access mask</param><param name="inherit">Whether children inherit the handle</param><param name="pid">Process identity</param>
        /// <returns>Owned process handle</returns>
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

        /// <summary>Copies or closes one remote handle through an already-authorized process</summary>
        /// <param name="source">Source process</param><param name="value">Remote handle</param><param name="target">Destination process</param>
        /// <param name="copy">Owned duplicate</param><param name="access">Requested access</param><param name="inherit">Inheritance</param>
        /// <param name="options">Duplicate options</param><returns>Native success</returns>
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool DuplicateHandle(SafeProcessHandle source, IntPtr value, IntPtr target, out SafeFileHandle copy,
            uint access, bool inherit, uint options);

        /// <summary>Returns the current process pseudo handle</summary><returns>Borrowed pseudo handle</returns>
        [DllImport("kernel32.dll")]
        internal static extern IntPtr GetCurrentProcess();

        /// <summary>Obtains process creation time to detect PID reuse</summary>
        /// <param name="process">Owned handle</param><param name="created">Creation time</param><param name="exited">Exit time</param>
        /// <param name="kernel">Kernel time</param><param name="user">User time</param><returns>Native success</returns>
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);

        /// <summary>Obtains a process executable path without reading its memory</summary>
        /// <param name="process">Query handle</param><param name="flags">DOS or native format</param><param name="path">Output buffer</param>
        /// <param name="size">Character count</param><returns>Native success</returns>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "QueryFullProcessImageNameW")]
        internal static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);

        /// <summary>Checks whether terminating a process would compromise the operating system</summary>
        /// <param name="process">Query handle</param><param name="critical">Critical status</param><returns>Native success</returns>
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool IsProcessCritical(SafeProcessHandle process, out bool critical);

        /// <summary>Reads process protection metadata</summary>
        /// <param name="process">Query handle</param><param name="kind">Protection information class</param><param name="value">Protection level</param>
        /// <param name="size">Structure size</param><returns>Native success</returns>
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool GetProcessInformation(SafeProcessHandle process, int kind, out uint value, int size);

        /// <summary>Reads the logon session containing a process</summary>
        /// <param name="pid">Process identity</param><param name="session">Session identity</param><returns>Native success</returns>
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool ProcessIdToSessionId(int pid, out uint session);

        /// <summary>Terminates only a validated ordinary process</summary>
        /// <param name="process">Handle with terminate access</param><param name="code">Exit code</param><returns>Native success</returns>
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool TerminateProcess(SafeProcessHandle process, uint code);

        /// <summary>Waits for process termination without opening its executable again</summary>
        /// <param name="process">Synchronizable process handle</param><param name="milliseconds">Wait bound</param><returns>Wait status</returns>
        [DllImport("kernel32.dll")]
        internal static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

        /// <summary>Reads file object type inside a disposable query process</summary>
        /// <param name="file">Duplicated file handle</param><returns>Native file type</returns>
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern uint GetFileType(SafeFileHandle file);

        /// <summary>Reads file attributes without interpreting access denial as absence</summary>
        /// <param name="path">Local path</param><returns>Attributes or invalid sentinel</returns>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFileAttributesW")]
        internal static extern uint GetFileAttributes(string path);

        /// <summary>Checks directory case semantics without enumerating its children</summary>
        /// <param name="file">Directory handle</param><param name="kind">Information class</param>
        /// <param name="flags">Case-sensitivity flags</param><param name="size">Buffer size</param><returns>Native success</returns>
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out uint flags, uint size);

        /// <summary>Reads native file names through duplicated handles</summary>
        /// <param name="file">Owned handle</param><param name="path">Output</param><param name="size">Capacity</param><param name="flags">Native volume format</param>
        /// <returns>Character count</returns>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW")]
        internal static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);

        /// <summary>Reads virtual region metadata without copying process memory</summary>
        /// <param name="process">Query handle</param><param name="address">Region cursor</param><param name="region">Region metadata</param>
        /// <param name="size">Structure size</param><returns>Written bytes</returns>
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern UIntPtr VirtualQueryEx(SafeProcessHandle process, IntPtr address, out MemoryRegion region, UIntPtr size);

        /// <summary>Identifies a file-backed memory region</summary>
        /// <param name="process">Query handle</param><param name="address">Mapped region</param><param name="name">Output</param><param name="size">Capacity</param>
        /// <returns>Character count</returns>
        [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetMappedFileNameW")]
        internal static extern uint GetMappedFileName(SafeProcessHandle process, IntPtr address, StringBuilder name, int size);

        /// <summary>Resolves drive letters to the same device paths returned by file and mapping queries</summary>
        /// <param name="device">DOS device</param><param name="target">Output</param><param name="size">Capacity</param><returns>Character count</returns>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "QueryDosDeviceW")]
        internal static extern uint QueryDosDevice(string device, StringBuilder target, int size);
    }
}
