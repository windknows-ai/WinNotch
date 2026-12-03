// Launch at login and the global shortcut.
//
//   * Launch at login: a value under HKCU\...\CurrentVersion\Run, so no admin rights. If the
//     exe moves, the value is pointed at the new place the next time it starts.
//   * Shortcut (default Ctrl+Alt+N): opens the notch and keeps it open until pressed again;
//     if the notch is already open (Notch mode, or Auto over the desktop) it opens the detail
//     view instead. Taken by another app? The notch says so.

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

        public static Keys Parse(string text)
        {
            if (string.IsNullOrEmpty(text)) return Default;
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
                else return Default;
            }
            return IsValid(keys) ? keys : Default;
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
        const int ShortcutId = 1;
        Keys shortcut = Shortcut.Default;
        bool shortcutRegistered;
        /// Opened by the shortcut: stays open until it's pressed again.
        bool pinned;

        internal Keys CurrentShortcut { get { return shortcut; } }
        internal bool ShortcutWorks { get { return shortcutRegistered || shortcut == Keys.None; } }
        internal bool ShortcutPinned { get { return pinned; } }

        void RegisterShortcut()
        {
            UnregisterShortcut();
            if (shortcut == Keys.None || !IsHandleCreated) return;
            uint modifiers = 0x4000; // MOD_NOREPEAT
            if ((shortcut & Keys.Alt) != 0) modifiers |= 0x1;
            if ((shortcut & Keys.Control) != 0) modifiers |= 0x2;
            if ((shortcut & Keys.Shift) != 0) modifiers |= 0x4;
            shortcutRegistered = Native.RegisterHotKey(Handle, ShortcutId, modifiers, (uint)(shortcut & Keys.KeyCode));
            Program.Log("shortcut: " + Shortcut.Format(shortcut) + (shortcutRegistered ? " registered" : " taken"));
            if (!shortcutRegistered)
                ShowMessage("shortcut", Shortcut.Format(shortcut), "is already used by another app");
        }

        void UnregisterShortcut()
        {
            if (shortcutRegistered) Native.UnregisterHotKey(Handle, ShortcutId);
            shortcutRegistered = false;
        }

        /// Returns whether the new shortcut could be registered.
        internal bool SetShortcut(Keys keys)
        {
            shortcut = keys;
            Settings.Set("shortcut", Shortcut.Format(keys));
            RegisterShortcut();
            return ShortcutWorks;
        }

        /// While the settings window records a new shortcut, the old one mustn't fire.
        internal void PauseShortcut(bool pause)
        {
            if (pause) UnregisterShortcut();
            else RegisterShortcut();
        }

        void OnShortcut()
        {
            bool openByMode = mode == NotchMode.AlwaysNotch || (mode == NotchMode.Auto && !covered);
            if (pinned)
            {
                pinned = false;
                SetDetail(false);
            }
            else
            {
                pinned = true;
                if (openByMode) SetDetail(true);
            }
            Program.Log("shortcut: pinned=" + pinned);
            Evaluate();
            if (settingsWindow != null && !settingsWindow.IsDisposed) settingsWindow.UpdateModeStatus();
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
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == ShortcutId) // WM_HOTKEY
            {
                OnShortcut();
                return;
            }
            base.WndProc(ref m);
        }
    }
}
