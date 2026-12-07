// Coordinates in-memory list cleanup after active workers have safely retired
using System.Threading.Tasks;

namespace Win10ExplorerKit.UI.ViewModels
{
    internal static class ToolListLifetime
    {
        /// <summary>Cancels queued work and clears results without reverting completed file operations</summary>
        /// <param name="hash">Hash readers and results</param>
        /// <param name="permissions">Permission batches and results</param>
        /// <param name="unlock">Occupancy queries and results</param>
        /// <returns>Completion after worker cleanup and list removal on the owning dispatcher</returns>
        internal static async Task ClearAsync(HashViewModel hash, PermissionViewModel permissions, UnlockViewModel unlock)
        {
            permissions.Cancel();
            unlock.Cancel();
            await Task.WhenAll(hash.ClearForWindowAsync(), permissions.Completion, unlock.Completion);
            permissions.Remove(true);
            unlock.Clear();
        }
    }
}
