// Registers the per-user unlock command without scanning from Explorer callbacks
using System;
using System.IO;
using Microsoft.Win32;

namespace Win10ExplorerKit.Windows.Explorer
{
    internal static class UnlockShellRegistration
    {
        // Stable identity for the unlock command in both COM registry views
        internal const string ClassId = "{41B5612C-279B-4CE1-927D-9E46BC994C80}";
        // Selection-only menus, excluding drive roots and directory backgrounds
        private static readonly string[] Roots = { @"Software\Classes\*\shell\Win10ExplorerKit.Unlock", @"Software\Classes\Directory\shell\Win10ExplorerKit.Unlock" };

        /// <summary>Registers one multi-selection command in the native shell host</summary>
        internal static void Install()
        {
            string host = Path.Combine(AppPaths.DataDirectory, HashShellRegistration.HostFileName(Environment.Is64BitOperatingSystem));
            if (!File.Exists(host)) throw new FileNotFoundException("Missing shell host");
            foreach (var view in Views())
            using (var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view))
            using (var key = user.CreateSubKey(@"Software\Classes\CLSID\" + ClassId + @"\LocalServer32"))
            { key.SetValue("", "\"" + host + "\""); key.SetValue("ServerExecutable", host); }
            foreach (string root in Roots)
            using (var key = Registry.CurrentUser.CreateSubKey(root))
            {
                key.SetValue("Icon", "\"" + AppPaths.ExecutablePath + "\",0"); key.SetValue("MultiSelectModel", "Player");
                using (var command = key.CreateSubKey("command")) command.SetValue("DelegateExecute", ClassId);
            }
            RefreshLabels(); NativeMethods.SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Updates only an installed unlock menu when the language changes</summary>
        /// <param name="labels">Shared snapshot, or saved preferences for a standalone registration</param>
        internal static void RefreshLabels(ShellMenuLabels labels = null)
        {
            labels = labels ?? ShellMenuLabels.Read(SettingsService.FilePath);
            foreach (string root in Roots)
            using (var key = Registry.CurrentUser.OpenSubKey(root, true)) key?.SetValue("MUIVerb", labels.Unlock);
        }

        /// <summary>Removes only this feature's verb and COM registration</summary>
        internal static void Uninstall()
        {
            foreach (string root in Roots) Registry.CurrentUser.DeleteSubKeyTree(root, false);
            foreach (var view in Views())
            using (var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view)) user.DeleteSubKeyTree(@"Software\Classes\CLSID\" + ClassId, false);
        }

        /// <summary>Returns registry views used by native shell clients</summary><returns>Available views</returns>
        private static RegistryView[] Views() => Environment.Is64BitOperatingSystem ? new[] { RegistryView.Registry64, RegistryView.Registry32 } : new[] { RegistryView.Registry32 };
    }
}
