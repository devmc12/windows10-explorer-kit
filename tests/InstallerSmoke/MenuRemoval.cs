// Exercises menu maintenance in a child process with an isolated current-user registry
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Win10ExplorerKit.Windows.Explorer;

internal static class MenuRemoval
{
    // Predefined current-user handle remapped only inside this test process
    private static readonly IntPtr CurrentUser = new IntPtr(unchecked((int)0x80000001));
    // Disposable registry namespace unrelated to the real Explorer registrations
    private const string TestRoot = @"Software\Win10ExplorerKit.Tests\MenuRemoval\";
    // Login registration that menu removal must preserve
    private const string StartupPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    // Legacy preference key that full uninstallation would remove
    private const string PreferencePath = @"Software\Win10ExplorerKit";
    // Retired hash class must be removed together with the current hash class
    private const string LegacyHashId = "{D9E1835A-DA54-488B-BC60-CE691468E49B}";

    /// <summary>Redirects this process's registry and exercises the actual maintenance entry point</summary>
    /// <returns>Zero when all selected-menu removals preserve unrelated state</returns>
    [STAThread]
    private static int Main()
    {
        string path = TestRoot + Guid.NewGuid().ToString("N");
        try
        {
            using (RegistryKey sandbox = Registry.CurrentUser.CreateSubKey(path))
            {
                sandbox.SetValue("IsolationMarker", path);
                CheckNative(RegOverridePredefKey(CurrentUser, sandbox.Handle.DangerousGetHandle()));
                try
                {
                    Assert((string)Registry.CurrentUser.GetValue("IsolationMarker") == path, "Registry isolation failed");
                    VerifyMenus();
                }
                finally { CheckNative(RegOverridePredefKey(CurrentUser, IntPtr.Zero)); }
            }
            Console.WriteLine("Menu removal passed in " + (IntPtr.Size * 8) + "-bit process");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { Registry.CurrentUser.DeleteSubKeyTree(path, false); }
    }

    /// <summary>Checks each menu independently, including repeat calls and malformed commands</summary>
    private static void VerifyMenus()
    {
        var expected = new Dictionary<string, string>();
        foreach (string kind in new[] { "*", "Directory", "Drive" })
            expected.Add(@"Software\Classes\" + kind + @"\shell\Win10ExplorerKit", "shell");
        foreach (string kind in new[] { "*", "Directory" })
        {
            string root = @"Software\Classes\" + kind + @"\shell\Win10ExplorerKit";
            expected.Add(root + ".Hash", "hash");
            expected.Add(root + ".Permissions", "permissions");
            expected.Add(root + ".Unlock", "unlock");
        }
        expected.Add(@"Software\Classes\CLSID\" + HashShellRegistration.ClassId, "hash");
        expected.Add(@"Software\Classes\CLSID\" + LegacyHashId, "hash");
        expected.Add(@"Software\Classes\CLSID\" + UnlockShellRegistration.ClassId, "unlock");
        foreach (string id in PermissionShellRegistration.ClassIds)
            expected.Add(@"Software\Classes\CLSID\" + id, "permissions");
        var views = Environment.Is64BitOperatingSystem ? new[] { RegistryView.Registry32, RegistryView.Registry64 } : new[] { RegistryView.Registry32 };
        string config = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config.ini");
        File.WriteAllText(config, "; preserve\r\n[Future]\r\nValue=unchanged\r\n");
        byte[] original = File.ReadAllBytes(config);
        foreach (string feature in new[] { "shell", "hash", "permissions", "unlock" })
        {
            ShellIntegration.Install();
            foreach (RegistryView view in views)
            using (RegistryKey user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view))
            using (RegistryKey legacy = user.CreateSubKey(@"Software\Classes\CLSID\" + LegacyHashId))
                legacy.SetValue("", "legacy");
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(PreferencePath)) key.SetValue("Keep", "preference");
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\*\shell\OtherApplication")) key.SetValue("", "other");
            object startup;
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(StartupPath)) startup = key.GetValue("Win10ExplorerKitHotkey");
            Assert(Win10ExplorerKit.Program.Main(new[] { "--unregister-menu", "unknown" }) == 1, "Unknown menu was accepted");
            Assert(Win10ExplorerKit.Program.Main(new[] { "--unregister-menu" }) == 1, "Missing menu was accepted");
            Assert(Win10ExplorerKit.Program.Main(new[] { "--unregister-menu", feature, "extra" }) == 1, "Extra argument was accepted");
            for (int pass = 0; pass < 2; pass++)
            {
                Assert(Win10ExplorerKit.Program.Main(new[] { "--unregister-menu", feature }) == 0, "Removal failed");
                foreach (RegistryView view in views)
                using (RegistryKey user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view))
                foreach (var entry in expected)
                using (RegistryKey key = user.OpenSubKey(entry.Key))
                    Assert((key == null) == (entry.Value == feature), "Unexpected menu or COM registration change: " + entry.Key);
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(StartupPath))
                    Assert(Equals(startup, key.GetValue("Win10ExplorerKitHotkey")), "Startup preference changed");
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(PreferencePath))
                    Assert(key != null && (string)key.GetValue("Keep") == "preference", "Legacy preference changed");
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\*\shell\OtherApplication"))
                    Assert(key != null, "Unrelated menu changed");
                Assert(Convert.ToBase64String(original) == Convert.ToBase64String(File.ReadAllBytes(config)), "Config changed");
            }
        }
        File.Delete(config);
        Assert(Win10ExplorerKit.Program.Main(new[] { "--unregister-menu", "shell" }) == 0, "Fresh removal failed");
        Assert(!File.Exists(config), "Removal created configuration");
    }

    /// <summary>Fails on an unexpected test outcome</summary>
    /// <param name="condition">Expected condition</param>
    /// <param name="message">Failure description</param>
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>Stops immediately when registry isolation cannot be established or restored</summary>
    /// <param name="error">Native result code</param>
    private static void CheckNative(int error)
    {
        if (error != 0) throw new Win32Exception(error);
    }

    /// <summary>Replaces a predefined registry root only in the calling process</summary>
    /// <param name="key">Predefined root</param>
    /// <param name="replacement">Temporary root or zero to restore normal mapping</param>
    /// <returns>Win32 result code</returns>
    [DllImport("advapi32.dll")]
    private static extern int RegOverridePredefKey(IntPtr key, IntPtr replacement);
}
