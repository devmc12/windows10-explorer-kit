// Queries the kernel's per-file owner list without scanning unrelated process memory
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Win10ExplorerKit.Windows.Permissions;

namespace Win10ExplorerKit.Windows.Unlocking
{
    internal static class UnlockFileUsers
    {
        // FileProcessIdsUsingFileInformation returns pointer-sized process IDs for one file
        private const int ProcessIdsInformation = 47;
        // Cap native owner metadata before copying it into a pipe frame
        private const int MaximumBufferBytes = 131072;
        // Limit unusually large ownership lists independently of byte allocation
        private const int MaximumProcesses = 10000;
        // A growing owner list can require a larger output buffer
        private const int BufferOverflow = unchecked((int)0x80000005);
        // A short fixed buffer is also reported with STATUS_BUFFER_TOO_SMALL
        private const int BufferTooSmall = unchecked((int)0xC0000023);

        [StructLayout(LayoutKind.Sequential)]
        private struct IoStatus
        {
            internal IntPtr Status;
            internal UIntPtr Information;
        }

        /// <summary>Reads only the selected file's owning PIDs, including mapped images</summary>
        /// <param name="path">Validated local file</param><returns>Distinct live owner candidates</returns>
        internal static int[] Query(string path)
        {
            using (var file = PermissionNative.Open(path, 0x80, 7, IntPtr.Zero, 3, UnlockNative.FileFlags, IntPtr.Zero))
            {
                if (file.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                for (int size = 4096; size <= MaximumBufferBytes; size *= 2)
                {
                    IntPtr buffer = Marshal.AllocHGlobal(size);
                    try
                    {
                        int status = NtQueryInformationFile(file, out var result, buffer, (uint)size, ProcessIdsInformation);
                        if (status == BufferOverflow || status == BufferTooSmall || status == UnlockNative.LengthMismatch) continue;
                        if (status != 0) throw new Win32Exception(unchecked((int)RtlNtStatusToDosError(status)));
                        int count = Marshal.ReadInt32(buffer);
                        if (count < 0 || count > MaximumProcesses || (long)(count + 1) * IntPtr.Size > size)
                            throw new InvalidOperationException("Invalid file owner list");
                        var owners = new HashSet<int>();
                        for (int index = 0; index < count; index++)
                        {
                            ulong value = UnlockProbe.Value(Marshal.ReadIntPtr(buffer, (index + 1) * IntPtr.Size));
                            if (value > 0 && value <= int.MaxValue) owners.Add((int)value);
                        }
                        var ids = new int[owners.Count]; owners.CopyTo(ids); return ids;
                    }
                    finally { Marshal.FreeHGlobal(buffer); }
                }
            }
            throw new InvalidOperationException("File owner list exceeded its bound");
        }

        /// <summary>Reads bounded native file metadata from an already opened object</summary>
        /// <param name="file">Selected file</param><param name="result">Native completion</param><param name="buffer">Output allocation</param>
        /// <param name="size">Allocation bytes</param><param name="kind">Information class</param><returns>NTSTATUS</returns>
        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationFile(SafeFileHandle file, out IoStatus result, IntPtr buffer, uint size, int kind);

        /// <summary>Converts native failures to the existing localized Win32 result model</summary>
        /// <param name="status">Native failure</param><returns>Win32 error code</returns>
        [DllImport("ntdll.dll")]
        private static extern uint RtlNtStatusToDosError(int status);
    }
}
