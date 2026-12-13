// Launch at login and the global shortcut.
//
//   * Launch at login: a value under HKCU\...\CurrentVersion\Run, so no admin rights. If the
//     exe moves, the value is pointed at the new place the next time it starts.
//   * Shortcuts: Ctrl+Alt+N cycles the display modes (see Modes.cs); Ctrl+Alt+M shows only the
//     music view, until pressed again. Taken by another app? The notch says so.

using System;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WinNotch
{
    static class Autostart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "WinNotch";

        static string Command { get { return "\"" + Application.ExecutablePath + "\""; } }

        public static bool IsOn
        {
            get
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                    return key != null && key.GetValue(ValueName) != null;
            }
        }

        public static void Set(bool on)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) key.SetValue(ValueName, Command);
                else key.DeleteValue(ValueName, false);
            }
        }

        /// Keeps an existing entry pointing at this exe (it may have been moved or rebuilt elsewhere).
        public static void Repair()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    var value = key == null ? null : key.GetValue(ValueName) as string;
                    if (value != null && !string.Equals(value, Command, StringComparison.OrdinalIgnoreCase))
                        key.SetValue(ValueName, Command);
                }
            }
            catch { }
        }
    }

    /// Shortcut text ("Ctrl+Alt+N") to and from WinForms key values.
    static class Shortcut
    {
        public const Keys Default = Keys.Control | Keys.Alt | Keys.N;
        public const Keys MusicDefault = Keys.Control | Keys.Alt | Keys.M;
        public const Keys TerminalDefault = Keys.Control | Keys.Alt | Keys.T;

        public static string Format(Keys keys)
        {
            if (keys == Keys.None) return "None";
            string text = "";
            if ((keys & Keys.Control) != 0) text += "Ctrl+";
            if ((keys & Keys.Alt) != 0) text += "Alt+";
            if ((keys & Keys.Shift) != 0) text += "Shift+";
            var key = keys & Keys.KeyCode;
            if (key >= Keys.D0 && key <= Keys.D9) return text + (char)('0' + (key - Keys.D0));
            return text + key;
        }

        public static Keys Parse(string text, Keys fallback)
        {
            if (string.IsNullOrEmpty(text)) return fallback;
            if (text == "None") return Keys.None;
            Keys keys = Keys.None;
            foreach (var part in text.Split('+'))
            {
                string p = part.Trim();
                Keys key;
                if (p == "Ctrl") keys |= Keys.Control;
                else if (p == "Alt") keys |= Keys.Alt;
                else if (p == "Shift") keys |= Keys.Shift;
                else if (p.Length == 1 && char.IsDigit(p[0])) keys |= Keys.D0 + (p[0] - '0');
                else if (Enum.TryParse(p, out key)) keys |= key;
                else return fallback;
            }
            return IsValid(keys) ? keys : fallback;
        }

        /// A key plus Ctrl or Alt (Shift alone would steal ordinary typing).
        public static bool IsValid(Keys keys)
        {
            var key = keys & Keys.KeyCode;
            bool modifierKey = key == Keys.ControlKey || key == Keys.Menu || key == Keys.ShiftKey
                || key == Keys.LWin || key == Keys.RWin || key == Keys.None;
            return !modifierKey && (keys & (Keys.Control | Keys.Alt)) != 0;
        }
    }

    sealed partial class NotchWindow
    {
        // Three global shortcuts: 0 cycles the display modes, 1 shows only the music view, 2 opens
        // the quick terminal.
        static readonly string[] ShortcutSettings = { "shortcut", "musicShortcut", "terminalShortcut" };
        static readonly Keys[] ShortcutDefaults = { Shortcut.Default, Shortcut.MusicDefault, Shortcut.TerminalDefault };
        readonly Keys[] shortcuts = { Shortcut.Default, Shortcut.MusicDefault, Shortcut.TerminalDefault };
        readonly bool[] shortcutRegistered = new bool[3];
        internal const int ShortcutCount = 3;

        internal Keys GetShortcut(int which) { return shortcuts[which]; }
        internal bool ShortcutWorks(int which) { return shortcutRegistered[which] || shortcuts[which] == Keys.None; }
        internal static Keys DefaultShortcut(int which) { return ShortcutDefaults[which]; }

        void LoadShortcuts()
        {
            for (int i = 0; i < shortcuts.Length; i++)
                shortcuts[i] = Shortcut.Parse(Settings.Get(ShortcutSettings[i]), ShortcutDefaults[i]);
        }

        /// If a default is taken by another app (and the user never picked one), these are tried
        /// in turn, for this run only, rather than complaining at every launch.
        static readonly Keys[][] ShortcutFallbacks =
        {
            new[] { Keys.Control | Keys.Alt | Keys.Shift | Keys.N },
            new[] { Keys.Control | Keys.Alt | Keys.Shift | Keys.M, Keys.Control | Keys.Alt | Keys.K },
            new[] { Keys.Control | Keys.Alt | Keys.Shift | Keys.T, Keys.Control | Keys.Alt | Keys.Y },
        };

        /// Whether another of the shortcuts already has these keys.
        bool ShortcutUsedElsewhere(int which, Keys keys)
        {
            for (int i = 0; i < shortcuts.Length; i++) if (i != which && shortcuts[i] == keys) return true;
            return false;
        }

        void RegisterShortcuts()
        {
            for (int i = 0; i < shortcuts.Length; i++)
            {
                RegisterShortcut(i, false);
                if (shortcutRegistered[i] || Settings.Get(ShortcutSettings[i]) != null) continue;
                foreach (var keys in ShortcutFallbacks[i])
                {
                    if (ShortcutUsedElsewhere(i, keys)) continue;
                    var taken = shortcuts[i];
                    shortcuts[i] = keys;
                    RegisterShortcut(i, false);
                    if (shortcutRegistered[i])
                    {
                        Program.Log("shortcut: " + Shortcut.Format(taken) + " is taken; using " + Shortcut.Format(keys));
                        break;
                    }
                }
                if (!shortcutRegistered[i]) shortcuts[i] = ShortcutDefaults[i];
            }
            for (int i = 0; i < shortcuts.Length; i++)
                if (!shortcutRegistered[i] && shortcuts[i] != Keys.None)
                    ShowMessage("shortcut", Shortcut.Format(shortcuts[i]), "is already used by another app");
        }

        void RegisterShortcut(int which, bool complain = true)
        {
            UnregisterShortcut(which);
            var keys = shortcuts[which];
            if (keys == Keys.None || !IsHandleCreated) return;
            uint modifiers = 0x4000; // MOD_NOREPEAT
            if ((keys & Keys.Alt) != 0) modifiers |= 0x1;
            if ((keys & Keys.Control) != 0) modifiers |= 0x2;
            if ((keys & Keys.Shift) != 0) modifiers |= 0x4;
            shortcutRegistered[which] = Native.RegisterHotKey(Handle, which + 1, modifiers, (uint)(keys & Keys.KeyCode));
            Program.Log("shortcut: " + Shortcut.Format(keys) + (shortcutRegistered[which] ? " registered" : " taken"));
            if (!shortcutRegistered[which] && complain)
                ShowMessage("shortcut", Shortcut.Format(keys), "is already used by another app");
        }

        void UnregisterShortcuts()
        {
            for (int i = 0; i < shortcuts.Length; i++) UnregisterShortcut(i);
        }

        void UnregisterShortcut(int which)
        {
            if (shortcutRegistered[which]) Native.UnregisterHotKey(Handle, which + 1);
            shortcutRegistered[which] = false;
        }

        /// Returns whether the new shortcut could be registered.
        internal bool SetShortcut(int which, Keys keys)
        {
            // The same keys can't do two things: the other one is turned off.
            for (int other = 0; other < shortcuts.Length; other++)
            {
                if (other == which || keys == Keys.None || shortcuts[other] != keys) continue;
                shortcuts[other] = Keys.None;
                Settings.Set(ShortcutSettings[other], Shortcut.Format(Keys.None));
                UnregisterShortcut(other);
            }
            shortcuts[which] = keys;
            Settings.Set(ShortcutSettings[which], Shortcut.Format(keys));
            RegisterShortcut(which);
            return ShortcutWorks(which);
        }

        /// While the settings window records a new shortcut, the old ones mustn't fire.
        internal void PauseShortcuts(bool pause)
        {
            if (pause) UnregisterShortcuts();
            else RegisterShortcuts();
        }

        internal void SetAutostart(bool on)
        {
            try
            {
                Autostart.Set(on);
                ShowMessage("autostart", on ? "Launch at login on" : "Launch at login off", null);
            }
            catch (Exception e)
            {
                ShowMessage("autostart", "Couldn't change launch at login", e.Message);
            }
        }

        protected override void WndProc(ref Message m)
        {
            // Playing a script: the real mouse is ignored (the script's pointer is used instead).
            if (Program.Script != null && ((m.Msg >= 0x0200 && m.Msg <= 0x020E) || m.Msg == 0x02A3)) return;
            if (m.Msg == 0x0312) // WM_HOTKEY
            {
                int id = m.WParam.ToInt32();
                if (id == 1) CycleMode();
                else if (id == 2) ToggleMusic();
                else if (id == 3) ToggleTerminal();
                return;
            }
            if (m.Msg == 0x004A) // WM_COPYDATA: from a Claude Code hook
            {
                var data = (AgentHook.CopyData)System.Runtime.InteropServices.Marshal.PtrToStructure(m.LParam, typeof(AgentHook.CopyData));
                if (data.Tag.ToInt64() == AgentHook.Magic && data.Size > 0 && data.Size < 1 << 20)
                {
                    string text = System.Runtime.InteropServices.Marshal.PtrToStringUni(data.Data, data.Size / 2).TrimEnd('\0');
                    try { OnAgentHookMessage(text); } catch (Exception e) { Program.Log("agent hook: " + e.Message); }
                    m.Result = new IntPtr(1);
                    return;
                }
            }
            base.WndProc(ref m);
        }
    }
}
