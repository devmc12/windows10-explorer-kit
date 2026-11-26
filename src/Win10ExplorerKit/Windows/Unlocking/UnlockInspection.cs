// Resolves local targets and snapshots native identities without reading file contents
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Win10ExplorerKit.Features.Unlocking;
using Win10ExplorerKit.Windows.Permissions;

namespace Win10ExplorerKit.Windows.Unlocking
{
    internal static class UnlockInspection
    {
        // Attribute lookup failure, distinguished from a missing object by its native error code
        private const uint InvalidAttributes = uint.MaxValue;
        // Protected process information class and its unprotected sentinel
        private const int ProtectionInformation = 7;
        private const uint UnprotectedProcess = 0xFFFFFFFE;

        /// <summary>Validates one target and obtains its native path and stable file identity</summary>
        /// <param name="path">Selected local path</param><returns>Resolved target or localized rejection</returns>
        internal static UnlockTarget Target(string path)
        {
            var target = new UnlockTarget { Path = path };
            try
            {
                if (path.Length < 3 || !char.IsLetter(path[0]) || path[1] != ':' || path[2] != '\\' || path.IndexOf(':', 2) >= 0)
                    throw new NotSupportedException();
                target.Path = Path.GetFullPath(path).TrimEnd('\\');
                if (target.Path.Length <= 2) { target.Reason = "unlock.protectedTarget"; return target; }
                foreach (string part in target.Path.Substring(3).Split('\\'))
                    if (part.EndsWith(" ") || part.EndsWith(".")) throw new NotSupportedException();
                var drive = new DriveInfo(Path.GetPathRoot(target.Path));
                if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable) throw new NotSupportedException();
                foreach (string root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), AppPaths.DataDirectory.TrimEnd('\\') })
                    if (!string.IsNullOrEmpty(root) && (root.Equals(target.Path, StringComparison.OrdinalIgnoreCase) ||
                        root.StartsWith(target.Path + "\\", StringComparison.OrdinalIgnoreCase)))
                    { target.Reason = "unlock.protectedTarget"; return target; }
                for (string current = target.Path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
                {
                    uint attributes = UnlockNative.GetFileAttributes(current);
                    if (attributes == InvalidAttributes) throw new Win32Exception(Marshal.GetLastWin32Error());
                    if ((attributes & (uint)FileAttributes.ReparsePoint) != 0) { target.Reason = "unlock.link"; return target; }
                    if (current == target.Path) target.Directory = (attributes & (uint)FileAttributes.Directory) != 0;
                    if ((attributes & (uint)FileAttributes.Directory) != 0) ValidateDirectoryCase(current);
                }
                using (var file = PermissionNative.Open(target.Path, 0, 7, IntPtr.Zero, 3, UnlockNative.FileFlags, IntPtr.Zero))
                {
                    if (file.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                    var info = FileInfo(file);
                    if (string.IsNullOrEmpty(info.Path)) throw new NotSupportedException();
                    target.NativePath = info.Path.TrimEnd('\\'); target.Identity = info.Identity;
                }
            }
            catch (Win32Exception error)
            {
                target.ErrorCode = error.NativeErrorCode;
                target.Reason = error.NativeErrorCode == 2 || error.NativeErrorCode == 3 ? "unlock.missing" :
                    error.NativeErrorCode == 5 ? "unlock.denied" : "unlock.incomplete";
                // Zero-access opens can still be rejected by a competing share mode
                if (error.NativeErrorCode == 32 || error.NativeErrorCode == 33)
                { target.NativePath = ToNative(target.Path); target.Reason = target.NativePath == null ? "unlock.incomplete" : null; }
            }
            catch (Exception error) when (error is ArgumentException || error is NotSupportedException || error is IOException)
            { target.Reason = "unlock.unsupported"; }
            return target;
        }

        /// <summary>Rejects ambiguous case-sensitive targets before using case-insensitive path boundaries</summary>
        /// <param name="path">Target directory or one of its ancestors</param>
        private static void ValidateDirectoryCase(string path)
        {
            using (var directory = PermissionNative.Open(path, 0, 7, IntPtr.Zero, 3, UnlockNative.FileFlags, IntPtr.Zero))
            {
                if (directory.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 32 || error == 33) throw new NotSupportedException();
                    throw new Win32Exception(error);
                }
                if (UnlockNative.GetFileInformationByHandleEx(directory, UnlockNative.CaseSensitiveInformation, out uint flags, sizeof(uint)))
                {
                    if ((flags & UnlockNative.CaseSensitiveDirectory) != 0) throw new NotSupportedException();
                    return;
                }
                int code = Marshal.GetLastWin32Error();
                // Older Windows versions and filesystems without this feature use insensitive names
                if (code != 87 && code != 50 && code != 1) throw new Win32Exception(code);
            }
        }

        /// <summary>Reads only a disk handle's path and file identity inside a killable query process</summary>
        /// <param name="file">Owned duplicate</param><returns>File metadata</returns>
        internal static UnlockReference FileInfo(SafeFileHandle file)
        {
            if (UnlockNative.GetFileType(file) != 1) return new UnlockReference();
            var path = new StringBuilder(32768);
            uint size = UnlockNative.GetFinalPathNameByHandle(file, path, (uint)path.Capacity, 2);
            if (size == 0 || size >= path.Capacity) throw new Win32Exception(Marshal.GetLastWin32Error());
            string identity = null;
            if (PermissionNative.GetFileInformationByHandle(file, out var info))
                identity = FileIdentity(info, path.ToString());
            return new UnlockReference { Path = path.ToString(), Identity = identity, Kind = "handle" };
        }

        /// <summary>Scopes nonzero file IDs to their native volume even when disks share a serial number</summary>
        /// <param name="info">Handle metadata</param><param name="nativePath">Resolved device path</param><returns>Scoped identity or null when unreliable</returns>
        internal static string FileIdentity(PermissionNative.FileInformation info, string nativePath)
        {
            if ((info.IndexHigh == 0 && info.IndexLow == 0) || string.IsNullOrEmpty(nativePath) ||
                !nativePath.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return null;
            int boundary = nativePath.IndexOf('\\', 8);
            if (boundary < 0) return null;
            return nativePath.Substring(0, boundary).ToUpperInvariant() + ":" + info.Volume.ToString("X8") + ":" +
                info.IndexHigh.ToString("X8") + info.IndexLow.ToString("X8");
        }

        /// <summary>Converts a DOS path to a device path without opening the target</summary>
        /// <param name="path">Canonical local path</param><returns>Native name or null</returns>
        internal static string ToNative(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length < 3) return null;
            var device = new StringBuilder(32768);
            return UnlockNative.QueryDosDevice(path.Substring(0, 2), device, device.Capacity) == 0 ? null : device + path.Substring(2);
        }

        /// <summary>Converts a native name for display without changing its matching identity</summary>
        /// <param name="path">Native file name</param><returns>DOS name when a drive mapping exists</returns>
        internal static string DisplayPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            foreach (string drive in Environment.GetLogicalDrives())
            {
                string root = ToNative(drive)?.TrimEnd('\\');
                if (root != null && path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return drive.TrimEnd('\\') + path.Substring(root.Length);
            }
            return path;
        }

        /// <summary>Copies pointer-sized native entries from a strictly bounded system table</summary>
        /// <returns>Stable managed snapshot</returns>
        internal static List<UnlockNative.HandleEntry> Snapshot()
        {
            int length = 1024 * 1024;
            while (length <= UnlockNative.MaximumSnapshotBytes)
            {
                IntPtr memory = Marshal.AllocHGlobal(length);
                try
                {
                    int status = UnlockNative.NtQuerySystemInformation(UnlockNative.ExtendedHandles, memory, length, out int needed);
                    if (status == UnlockNative.LengthMismatch)
                    { length = checked(Math.Max(length * 2, needed + 65536)); continue; }
                    if (status != 0) throw new Win32Exception(status);
                    long count = IntPtr.Size == 8 ? Marshal.ReadInt64(memory) : (uint)Marshal.ReadInt32(memory);
                    int entrySize = Marshal.SizeOf<UnlockNative.HandleEntry>();
                    int header = 2 * IntPtr.Size;
                    if (count < 0 || count > (length - header) / entrySize) throw new InvalidDataException();
                    var entries = new List<UnlockNative.HandleEntry>((int)count);
                    for (int index = 0; index < count; index++)
                        entries.Add(Marshal.PtrToStructure<UnlockNative.HandleEntry>(IntPtr.Add(memory, header + index * entrySize)));
                    return entries;
                }
                finally { Marshal.FreeHGlobal(memory); }
            }
            throw new InvalidDataException();
        }

        /// <summary>Captures a live process identity and computes mutation exclusions</summary>
        /// <param name="process">Query handle</param><param name="pid">Process identity</param><param name="session">Initiating session</param>
        /// <param name="callerSid">Unelevated initiator identity</param><returns>Identity and protection metadata</returns>
        internal static UnlockReference ProcessInfo(SafeProcessHandle process, int pid, uint session, string callerSid = null)
        {
            if (!UnlockNative.GetProcessTimes(process, out long started, out _, out _, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var image = new StringBuilder(32768); int size = image.Capacity;
            if (!UnlockNative.QueryFullProcessImageName(process, 0, image, ref size)) throw new Win32Exception(Marshal.GetLastWin32Error());
            string path = image.ToString(); string name = Path.GetFileName(path);
            string protection = null;
            if (!UnlockNative.IsProcessCritical(process, out bool critical) || critical ||
                !UnlockNative.GetProcessInformation(process, ProtectionInformation, out uint level, sizeof(uint)) || level != UnprotectedProcess ||
                !UnlockNative.ProcessIdToSessionId(pid, out uint processSession) || processSession == 0 ||
                name.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase) ||
                path.Equals(AppPaths.ExecutablePath, StringComparison.OrdinalIgnoreCase) ||
                (string.Equals(Path.GetDirectoryName(path), AppPaths.DataDirectory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) && name.StartsWith("Win10ExplorerKit.", StringComparison.OrdinalIgnoreCase)) ||
                (name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) &&
                    (processSession != session || !string.Equals(ProcessUser(process), callerSid ?? CurrentUser(), StringComparison.Ordinal))))
                protection = "unlock.protectedProcess";
            return new UnlockReference { ProcessId = pid, Started = started, ProcessName = name,
                ProcessPath = path, Protection = protection };
        }

        /// <summary>Captures the unelevated initiating account without persisting it</summary><returns>Current account SID</returns>
        internal static string CurrentUser() { using (var identity = WindowsIdentity.GetCurrent()) return identity.User.Value; }

        /// <summary>Checks an Explorer owner through its live process token</summary>
        /// <param name="process">Validated process handle</param><returns>Account SID or null when unavailable</returns>
        internal static string ProcessUser(SafeProcessHandle process)
        {
            if (!PermissionNative.OpenProcessToken(process.DangerousGetHandle(), 8, out var token)) return null;
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle())) return identity.User?.Value;
        }
    }
}
