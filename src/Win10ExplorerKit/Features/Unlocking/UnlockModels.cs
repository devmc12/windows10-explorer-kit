// Defines bounded in-memory unlock requests and native discovery results
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Win10ExplorerKit.Features.Unlocking
{
    internal sealed class UnlockRequest
    {
        // Match the maximum complete selection accepted by the shell transport
        internal const int MaximumTargets = 10000;
        // Bound retained path data independently of the per-frame transport limit
        internal const int MaximumCharacters = 4000000;
        public string Operation { get; set; }
        public string[] Paths { get; set; }

        /// <summary>Rejects unknown operations and excessive input before opening native objects</summary>
        /// <returns>Whether the complete batch is valid</returns>
        internal bool IsValid() => (Operation == "scan" || Operation == "unlock" || Operation == "force") &&
            Paths != null && Paths.Length > 0 && Paths.Length <= MaximumTargets &&
            Paths.All(path => !string.IsNullOrWhiteSpace(path) && path.Length <= 32767 && Path.IsPathRooted(path)) &&
            Paths.Sum(path => (long)path.Length) <= MaximumCharacters;
    }

    internal sealed class UnlockTarget
    {
        public string Path { get; set; }
        public string NativePath { get; set; }
        public bool Directory { get; set; }
        public string Identity { get; set; }
        public string Reason { get; set; }
        public int ErrorCode { get; set; }
    }

    internal sealed class UnlockReference
    {
        public int ProcessId { get; set; }
        public long Started { get; set; }
        public string ProcessName { get; set; }
        public string ProcessPath { get; set; }
        public string Path { get; set; }
        public string Identity { get; set; }
        public string Kind { get; set; }
        public ulong Handle { get; set; }
        public ulong Object { get; set; }
        public string Protection { get; set; }
        public string[] Targets { get; set; }
    }

    internal sealed class UnlockResult
    {
        public string Path { get; set; }
        public string Reason { get; set; }
        public int ErrorCode { get; set; }
    }

    internal sealed class UnlockReport
    {
        public List<UnlockReference> References { get; set; } = new List<UnlockReference>();
        public List<UnlockResult> Results { get; set; } = new List<UnlockResult>();
        public bool Incomplete { get; set; }
        public bool NeedsElevation { get; set; }
        public bool RestartExplorer { get; set; }
        public bool Canceled { get; set; }
    }

    internal static class UnlockMatching
    {
        /// <summary>Matches exact file identities and directory boundaries without substring collisions</summary>
        /// <param name="target">Validated target</param><param name="path">Native object path</param>
        /// <param name="identity">Optional volume and file identity</param><returns>Whether the object belongs to this target</returns>
        internal static bool Matches(UnlockTarget target, string path, string identity)
        {
            if (target.Reason != null) return false;
            if (!target.Directory && !string.IsNullOrEmpty(identity) && !string.IsNullOrEmpty(target.Identity))
                return identity == target.Identity;
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(target.NativePath)) return false;
            string normalized = path.TrimEnd('\\');
            return normalized.Equals(target.NativePath, StringComparison.OrdinalIgnoreCase) ||
                (target.Directory && normalized.StartsWith(target.NativePath + "\\", StringComparison.OrdinalIgnoreCase));
        }
    }
}
