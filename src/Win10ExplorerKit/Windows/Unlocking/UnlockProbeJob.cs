// Reclaims read-only query children even if their coordinating process exits unexpectedly
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Win10ExplorerKit.Windows.Unlocking
{
    internal static class UnlockProbeJob
    {
        // Closing the last job handle must terminate its read-only query children
        private const uint KillOnClose = 0x2000;
        // Extended job limits include the kill-on-close flag
        private const int ExtendedLimitInformation = 9;

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimits
        {
            internal long ProcessTime, JobTime;
            internal uint Flags;
            internal UIntPtr MinimumWorkingSet, MaximumWorkingSet;
            internal uint ActiveProcesses;
            internal UIntPtr Affinity;
            internal uint Priority, Scheduling;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            internal BasicLimits Basic;
            internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
            internal UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }

        /// <summary>Assigns an owned read-only probe to a coordinator-owned lifetime</summary>
        /// <param name="process">New query child, never a mutation worker</param><returns>Job handle retained by the coordinator</returns>
        internal static SafeFileHandle Attach(Process process)
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            try
            {
                if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = KillOnClose } };
                if (!SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>()) ||
                    !AssignProcessToJobObject(job, process.Handle)) throw new Win32Exception(Marshal.GetLastWin32Error());
                return job;
            }
            catch { job.Dispose(); throw; }
        }

        /// <summary>Creates an unnamed process job</summary><param name="security">Default security</param><param name="name">No shared name</param><returns>Owned job</returns>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateJobObject(IntPtr security, string name);
        /// <summary>Sets bounded lifetime flags</summary><param name="job">Owned job</param><param name="kind">Information class</param><param name="limits">Limits</param><param name="size">Structure bytes</param><returns>Native success</returns>
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits limits, int size);
        /// <summary>Associates the read-only child with the lifetime job</summary><param name="job">Owned job</param><param name="process">Child handle</param><returns>Native success</returns>
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
    }
}
