// Manages per-user Explorer menus independently from login startup
using System;
using System.Threading.Tasks;
using Microsoft.Win32;
using Win10ExplorerKit.Windows.Startup;

namespace Win10ExplorerKit.Windows.Explorer
{
    internal static class ShellIntegration
    {
        // Registry locations for file, directory and drive verbs in the current account
        private static readonly string[] MenuRoots = {
        @"Software\Classes\*\shell\Win10ExplorerKit",
        @"Software\Classes\Directory\shell\Win10ExplorerKit",
        @"Software\Classes\Drive\shell\Win10ExplorerKit"
    };
        // Shell association-change event used after updating registered verbs
        private const uint AssociationChanged = 0x08000000;
        private static readonly CopyMenuCoordinator CopyMenus = new CopyMenuCoordinator(SetCopyMenuEnabledCore, RefreshLabelsCore);

        /// <summary>
        /// Registers per-user verbs and login startup for the executable at its current path
        /// </summary>
        public static void Install()
        {
            SetCopyMenuEnabled(ShellMenuLabels.Read(SettingsService.FilePath).CopyEnabled);
            HashShellRegistration.Install();
            PermissionShellRegistration.Install();
            UnlockShellRegistration.Install();
            new StartupRegistration(AppPaths.ExecutablePath).SetEnabled(true);
            RefreshLabels();
        }

        /// <summary>Changes only the copy menu in response to an explicit feature toggle</summary>
        /// <param name="enabled">Whether copy-path verbs should exist</param>
        internal static void SetCopyMenuEnabled(bool enabled)
            => CopyMenus.SetMenuEnabled(enabled);

        /// <summary>Commits the copy feature without racing background menu refreshes</summary>
        /// <param name="settings">Current preferences</param><param name="enabled">Requested feature state</param>
        /// <returns>Completion after the menu and saved state agree</returns>
        internal static Task SetCopyEnabledAsync(SettingsService settings, bool enabled)
            => CopyMenus.SetEnabledAsync(settings, enabled);

        /// <summary>Synchronizes menu labels with the final configuration before releasing application ownership</summary>
        /// <param name="preferences">Queued settings writes</param><param name="pendingRefresh">Existing label refresh</param>
        /// <returns>Completion after saved labels have been applied</returns>
        internal static Task CompleteLabelsAsync(Task preferences, Task pendingRefresh)
            => CopyMenus.CompleteAsync(preferences, pendingRefresh);

        /// <summary>Changes copy verbs while the coordinator owns menu synchronization</summary>
        /// <param name="enabled">Whether copy-path verbs should exist</param>
        private static void SetCopyMenuEnabledCore(bool enabled)
        {
            if (!enabled) { RemoveCopyMenu(); NativeMethods.SHChangeNotify(AssociationChanged, 0, IntPtr.Zero, IntPtr.Zero); return; }
            string quotedExe = "\"" + AppPaths.ExecutablePath + "\"";
            string label = ShellMenuLabels.Read(SettingsService.FilePath).CopyPaths;
            foreach (string path in MenuRoots)
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(path))
                {
                    key.SetValue("Icon", quotedExe + ",0");
                    key.SetValue("", label);
                    key.SetValue("MUIVerb", label);
                    key.SetValue("MultiSelectModel", "Player");
                    using (RegistryKey command = key.CreateSubKey("command"))
                    {
                        // Keep the single-item fallback for shells that do not expand %*
                        command.SetValue("", quotedExe + " --copy %* \"%1\"");
                    }
                }
            }
            NativeMethods.SHChangeNotify(AssociationChanged, 0, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>
        /// Updates only existing verbs so portable use does not silently install menus
        /// </summary>
        public static void RefreshLabels() => CopyMenus.RefreshLabels();

        /// <summary>Refreshes all existing menus from one snapshot within the copy-menu transaction boundary</summary>
        private static void RefreshLabelsCore()
        {
            var labels = ShellMenuLabels.Read(SettingsService.FilePath);
            HashShellRegistration.RefreshLabels(labels);
            PermissionShellRegistration.RefreshLabels(labels);
            UnlockShellRegistration.RefreshLabels(labels);
            if (!labels.CopyEnabled) RemoveCopyMenu();
            foreach (string path in MenuRoots)
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(path, true))
                {
                    if (key == null) continue;
                    key.SetValue("", labels.CopyPaths);
                    key.SetValue("MUIVerb", labels.CopyPaths);
                }
            }
            NativeMethods.SHChangeNotify(AssociationChanged, 0, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>
        /// Removes one installer-selected menu without changing other integrations or user preferences
        /// </summary>
        /// <param name="feature">Installer task name identifying the menu to remove</param>
        /// <returns>Whether the task name is recognized</returns>
        internal static bool UnregisterMenu(string feature)
        {
            switch (feature)
            {
                case "shell":
                    SetCopyMenuEnabled(false);
                    break;
                case "hash":
                    HashShellRegistration.Uninstall();
                    break;
                case "permissions":
                    PermissionShellRegistration.Uninstall();
                    break;
                case "unlock":
                    UnlockShellRegistration.Uninstall();
                    break;
                default:
                    return false;
            }
            NativeMethods.SHChangeNotify(AssociationChanged, 0, IntPtr.Zero, IntPtr.Zero);
            return true;
        }

        /// <summary>Removes only the owned copy-path verbs</summary>
        private static void RemoveCopyMenu()
        {
            foreach (string path in MenuRoots) Registry.CurrentUser.DeleteSubKeyTree(path, false);
        }

        /// <summary>
        /// Removes owned verbs and login startup while retaining the language preference
        /// </summary>
        public static void Uninstall()
        {
            HashShellRegistration.Uninstall();
            PermissionShellRegistration.Uninstall();
            UnlockShellRegistration.Uninstall();
            SetCopyMenuEnabled(false);
            new StartupRegistration(AppPaths.ExecutablePath).SetEnabled(false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Win10ExplorerKit", false);
            NativeMethods.SHChangeNotify(AssociationChanged, 0, IntPtr.Zero, IntPtr.Zero);
        }
    }

}
