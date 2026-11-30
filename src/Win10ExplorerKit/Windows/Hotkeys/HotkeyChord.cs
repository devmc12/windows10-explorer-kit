// Parses portable shortcut settings and rejects common editing and system combinations
using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace Win10ExplorerKit.Windows.Hotkeys
{
    internal sealed class HotkeyChord
    {
        // Default Explorer copy-path shortcut for existing installations
        internal const string Default = "Ctrl+Shift+C";
        internal uint Modifiers { get; private set; }
        internal uint Key { get; private set; }
        internal string Text { get; private set; }

        /// <summary>Validates a chord and normalizes its modifier order</summary>
        /// <param name="text">Modifier names and a letter, digit or function key</param>
        /// <param name="chord">Validated shortcut, or null on failure</param>
        /// <returns>Whether the combination is supported and not reserved by policy</returns>
        internal static bool TryParse(string text, out HotkeyChord chord)
        {
            chord = null;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string[] parts = text.Split('+');
            uint modifiers = 0;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                string part = parts[i].Trim();
                uint flag = part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ? 2u :
                    part.Equals("Alt", StringComparison.OrdinalIgnoreCase) ? 1u :
                    part.Equals("Shift", StringComparison.OrdinalIgnoreCase) ? 4u : 0u;
                if (flag == 0 || (modifiers & flag) != 0) return false;
                modifiers |= flag;
            }
            if ((modifiers & 3) == 0) return false;
            string keyName = parts[parts.Length - 1].Trim().ToUpperInvariant();
            uint key;
            if (keyName.Length == 1 && ((keyName[0] >= 'A' && keyName[0] <= 'Z') ||
                (keyName[0] >= '0' && keyName[0] <= '9'))) key = keyName[0];
            else if (keyName.StartsWith("F") && int.TryParse(keyName.Substring(1), out int number) && number >= 1 && number <= 11)
                key = (uint)Keys.F1 + (uint)number - 1;
            else return false;
            if (modifiers == 2 && "ACEFLNOPRSVWXYZ".IndexOf((char)key) >= 0) return false;
            if (modifiers == 1 && (key == (uint)Keys.F4 || key == (uint)Keys.F6 || key == 'D' || key == 'P')) return false;
            if (modifiers == 6 && key == 'N') return false;
            var names = new List<string>();
            if ((modifiers & 2) != 0) names.Add("Ctrl");
            if ((modifiers & 1) != 0) names.Add("Alt");
            if ((modifiers & 4) != 0) names.Add("Shift");
            names.Add(keyName);
            chord = new HotkeyChord { Modifiers = modifiers, Key = key, Text = string.Join("+", names) };
            return true;
        }
    }
}
