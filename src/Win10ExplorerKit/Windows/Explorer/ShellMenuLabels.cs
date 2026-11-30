// Captures saved menu preferences and translations without mutating application language
using Win10ExplorerKit.Windows.Hotkeys;

namespace Win10ExplorerKit.Windows.Explorer
{
    internal sealed class ShellMenuLabels
    {
        internal bool CopyEnabled { get; }
        internal string CopyPaths { get; }
        internal string Hash { get; }
        internal string Permissions { get; }
        internal string DenyPermissions { get; }
        internal string AllowPermissions { get; }
        internal string ManagePermissions { get; }
        internal string Unlock { get; }

        /// <summary>Resolves every menu label from one immutable configuration snapshot</summary>
        /// <param name="document">Saved preferences from a single file read</param>
        private ShellMenuLabels(IniDocument document)
        {
            string language = TranslationService.Resolve(document.Get("General", "Language", "en"));
            string hotkey = HotkeyChord.TryParse(document.Get("Copy", "Hotkey", HotkeyChord.Default), out var chord)
                ? chord.Text : HotkeyChord.Default;
            CopyEnabled = document.GetBoolean("Copy", "Enabled", true);
            CopyPaths = TranslationService.TForLanguage(language, "shell.copyPaths", hotkey);
            Hash = TranslationService.TForLanguage(language, "hash.menu");
            Permissions = TranslationService.TForLanguage(language, "permissions.title");
            DenyPermissions = TranslationService.TForLanguage(language, "permissions.deny");
            AllowPermissions = TranslationService.TForLanguage(language, "permissions.allow");
            ManagePermissions = TranslationService.TForLanguage(language, "permissions.manage");
            Unlock = TranslationService.TForLanguage(language, "unlock.menu");
        }

        /// <summary>Reads menu preferences without migration, configuration writes or global language changes</summary>
        /// <param name="path">INI location, including isolated test files</param>
        /// <returns>Labels sharing the same saved language and copy preferences</returns>
        internal static ShellMenuLabels Read(string path) => new ShellMenuLabels(new ConfigStore(path).Read());
    }
}
