// Claude Code asking for your permission (or a question, or to approve its plan) doesn't show in
// its transcript, so WinNotch can't see it there. If you turn it on, WinNotch adds a few hooks to
// Claude Code's own settings (%USERPROFILE%\.claude\settings.json): Claude Code then runs
// `WinNotch.exe --agent-hook` at those moments, which hands what happened to the running notch
// (a window message) and exits. The hooks run in the background, so they never hold Claude up,
// and they decide nothing. Hooks of other tools in that file are left as they are; turning it
// off takes out only WinNotch's.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace WinNotch
{
    static class AgentHook
    {
        public const string Arg = "--agent-hook";
        public const int Magic = 0x574E4831; // the window message's tag: "WNH1"

        static string Home { get { return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); } }
        static string SettingsPath { get { return Path.Combine(Home, @".claude\settings.json"); } }

        /// Whether Claude Code is on this computer.
        public static bool ClaudeInstalled { get { return Directory.Exists(Path.Combine(Home, ".claude")); } }

        /// The events, and which of them (a matcher) mean Claude waits for you.
        static readonly string[,] Events =
        {
            { "PermissionRequest", null },
            { "Notification", "permission_prompt|elicitation_dialog|elicitation_url_dialog" },
            { "PreToolUse", "^(AskUserQuestion|ExitPlanMode)$" },
        };

        // MARK: In the hook's own process

        [StructLayout(LayoutKind.Sequential)]
        internal struct CopyData { public IntPtr Tag; public int Size; public IntPtr Data; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindow(string className, string title);
        [DllImport("user32.dll")]
        static extern IntPtr SendMessageTimeout(IntPtr hwnd, int message, IntPtr wParam, ref CopyData lParam, int flags, int timeout, out IntPtr result);

        /// `WinNotch.exe --agent-hook`: reads what Claude Code says on stdin, passes the few
        /// things the notch needs to it, and exits. Never fails Claude: always exit code 0.
        public static int Run()
        {
            try
            {
                DateTime started;
                try { started = Process.GetCurrentProcess().StartTime.ToUniversalTime(); }
                catch { started = DateTime.UtcNow; }
                string input = null;
                var reader = new Thread(() =>
                {
                    try { using (var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false))) input = stdin.ReadToEnd(); }
                    catch { }
                }) { IsBackground = true };
                reader.Start();
                if (!reader.Join(3000) || string.IsNullOrEmpty(input)) return 0;
                IntPtr window = FindWindow(null, "WinNotch");
                if (window == IntPtr.Zero) return 0; // not running
                var o = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(input) as Dictionary<string, object>;
                if (o == null) return 0;
                string tool = Str(o, "tool_name");
                object toolInput;
                o.TryGetValue("tool_input", out toolInput);
                string[] parts =
                {
                    Str(o, "hook_event_name"), Str(o, "notification_type"), tool, Str(o, "transcript_path"), Str(o, "cwd"),
                    AgentWatcher.Describe(tool, toolInput as Dictionary<string, object>),
                    started.Ticks.ToString(CultureInfo.InvariantCulture),
                };
                for (int i = 0; i < parts.Length; i++) parts[i] = (parts[i] ?? "").Replace('\n', ' ').Replace('\r', ' ');
                string message = string.Join("\n", parts);
                IntPtr text = Marshal.StringToHGlobalUni(message);
                try
                {
                    var data = new CopyData { Tag = new IntPtr(Magic), Size = (message.Length + 1) * 2, Data = text };
                    IntPtr result;
                    SendMessageTimeout(window, 0x004A, IntPtr.Zero, ref data, 0x0002, 2000, out result); // WM_COPYDATA, abort if hung
                }
                finally { Marshal.FreeHGlobal(text); }
            }
            catch { }
            return 0;
        }

        static string Str(Dictionary<string, object> o, string key)
        {
            object value;
            return o != null && o.TryGetValue(key, out value) ? value as string : null;
        }

        // MARK: Claude Code's settings

        static string installedAt;  // the exe the hooks run (null: none), as last read
        static bool read;

        /// Whether WinNotch's hooks are in Claude Code's settings.
        public static bool Installed
        {
            get
            {
                if (!read) Refresh();
                return installedAt != null;
            }
        }

        static void Refresh()
        {
            read = true;
            installedAt = null;
            try
            {
                var settings = Load();
                if (settings != null) installedAt = FindOurs(settings);
            }
            catch { }
        }

        /// Adds the hooks (or points them at this exe). Null when done, else why not.
        public static string Install()
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            string error = Change(settings =>
            {
                RemoveOurs(settings);
                var hooks = Child(settings, "hooks");
                for (int i = 0; i < Events.GetLength(0); i++)
                {
                    var list = List(hooks, Events[i, 0]);
                    var entry = new Dictionary<string, object>();
                    if (Events[i, 1] != null) entry["matcher"] = Events[i, 1];
                    entry["hooks"] = new List<object>
                    {
                        new Dictionary<string, object>
                        {
                            { "type", "command" }, { "command", exe }, { "args", new List<object> { Arg } },
                            { "timeout", 10 }, { "async", true },
                        },
                    };
                    list.Add(entry);
                }
            });
            Refresh();
            Program.Log("agent hook: " + (error ?? "installed"));
            return error;
        }

        /// Takes WinNotch's hooks out (only those).
        public static string Remove()
        {
            string error = Change(settings => RemoveOurs(settings));
            Refresh();
            Program.Log("agent hook: " + (error ?? "removed"));
            return error;
        }

        /// At launch: hooks left pointing at an older copy of WinNotch (moved, or downloaded
        /// again somewhere else) are pointed at this one.
        public static void Repair()
        {
            try
            {
                if (!Installed) return;
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                if (!string.Equals(installedAt, exe, StringComparison.OrdinalIgnoreCase)) Install();
            }
            catch { }
        }

        // MARK: The status line (for the Claude weekly usage ring, see Usage.cs)

        public enum StatusLine { None, Ours, Petoken, Other, Unreadable }

        /// Whose status line Claude Code runs.
        public static StatusLine StatusLineOwner()
        {
            try
            {
                var settings = Load();
                if (settings == null) return StatusLine.Unreadable;
                object value;
                if (!settings.TryGetValue("statusLine", out value) || value == null) return StatusLine.None;
                string command = Str(value as Dictionary<string, object>, "command") ?? "";
                if (command.IndexOf(AgentUsage.StatusArg, StringComparison.Ordinal) >= 0) return StatusLine.Ours;
                if (command.IndexOf("claude-statusline.ps1", StringComparison.OrdinalIgnoreCase) >= 0) return StatusLine.Petoken;
                return StatusLine.Other;
            }
            catch { return StatusLine.Unreadable; }
        }

        static string StatusCommand
        {
            // Forward slashes: the same path works whether Claude Code runs it in Git Bash or cmd.
            get { return "\"" + Process.GetCurrentProcess().MainModule.FileName.Replace('\\', '/') + "\" " + AgentUsage.StatusArg; }
        }

        /// Makes WinNotch Claude Code's status line, unless it already has another one. Null when
        /// done (or nothing to do), else why not.
        public static string InstallStatusLine()
        {
            var owner = StatusLineOwner();
            if (owner == StatusLine.Unreadable) return "Claude Code's settings.json couldn't be read";
            if (owner == StatusLine.Petoken || owner == StatusLine.Other) return null; // never replaced
            string command = StatusCommand;
            string error = Change(settings =>
            {
                settings["statusLine"] = new Dictionary<string, object> { { "type", "command" }, { "command", command }, { "padding", 0 } };
            });
            Program.Log("status line: " + (error ?? "installed"));
            return error;
        }

        /// Takes WinNotch's status line out (only if it's still WinNotch's).
        public static string RemoveStatusLine()
        {
            if (StatusLineOwner() != StatusLine.Ours) return null;
            string error = Change(settings => settings.Remove("statusLine"));
            Program.Log("status line: " + (error ?? "removed"));
            return error;
        }

        /// At launch: WinNotch's status line, if it points at an older copy, follows this one.
        public static void RepairStatusLine()
        {
            try
            {
                if (StatusLineOwner() != StatusLine.Ours) return;
                var settings = Load();
                string command = Str(settings["statusLine"] as Dictionary<string, object>, "command");
                if (!string.Equals(command, StatusCommand, StringComparison.OrdinalIgnoreCase)) InstallStatusLine();
            }
            catch { }
        }

        static Dictionary<string, object> Load()
        {
            if (!File.Exists(SettingsPath)) return new Dictionary<string, object>();
            string text = File.ReadAllText(SettingsPath, Encoding.UTF8);
            if (text.Trim().Length == 0) return new Dictionary<string, object>();
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 256 }.DeserializeObject(text) as Dictionary<string, object>;
        }

        static string Change(Action<Dictionary<string, object>> change)
        {
            try
            {
                Dictionary<string, object> settings;
                try { settings = Load(); }
                catch { return "Claude Code's settings.json couldn't be read"; }
                if (settings == null) return "Claude Code's settings.json couldn't be read";
                string before = File.Exists(SettingsPath) ? File.ReadAllText(SettingsPath, Encoding.UTF8) : null;
                change(settings);
                var text = new StringBuilder();
                Write(text, settings, 0);
                text.Append('\n');
                if (before != null && before.Replace("\r\n", "\n") == text.ToString()) return null;
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath));
                string temp = SettingsPath + ".winnotch-tmp";
                File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));
                if (File.Exists(SettingsPath)) File.Replace(temp, SettingsPath, null);
                else File.Move(temp, SettingsPath);
                return null;
            }
            catch (Exception e) { return e.Message; }
        }

        static bool IsOurs(object hook)
        {
            var h = hook as Dictionary<string, object>;
            if (h == null) return false;
            object args;
            if (h.TryGetValue("args", out args) && args is IList)
                foreach (var a in (IList)args) if (a as string == Arg) return true;
            string command = Str(h, "command");
            return command != null && command.IndexOf(Arg, StringComparison.Ordinal) >= 0;
        }

        static string FindOurs(Dictionary<string, object> settings)
        {
            object value;
            if (!settings.TryGetValue("hooks", out value) || !(value is Dictionary<string, object>)) return null;
            foreach (var e in (Dictionary<string, object>)value)
                foreach (var entry in (e.Value as IList ?? new object[0]))
                {
                    var list = Value(entry, "hooks") as IList;
                    if (list != null)
                        foreach (var hook in list)
                            if (IsOurs(hook)) return Str(hook as Dictionary<string, object>, "command") ?? "";
                }
            return null;
        }

        static void RemoveOurs(Dictionary<string, object> settings)
        {
            object value;
            if (!settings.TryGetValue("hooks", out value)) return;
            var hooks = value as Dictionary<string, object>;
            if (hooks == null) return;
            foreach (string name in new List<string>(hooks.Keys))
            {
                var entries = hooks[name] as IList;
                if (entries == null) continue;
                var kept = new List<object>();
                bool changed = false;
                foreach (var entry in entries)
                {
                    var e = entry as Dictionary<string, object>;
                    var list = Value(entry, "hooks") as IList;
                    if (e == null || list == null) { kept.Add(entry); continue; }
                    var others = new List<object>();
                    foreach (var hook in list) if (!IsOurs(hook)) others.Add(hook);
                    if (others.Count == list.Count) { kept.Add(entry); continue; }
                    changed = true;
                    if (others.Count == 0) continue;
                    e["hooks"] = others;
                    kept.Add(e);
                }
                if (!changed) continue;
                if (kept.Count == 0) hooks.Remove(name);
                else hooks[name] = kept;
            }
            if (hooks.Count == 0) settings.Remove("hooks");
        }

        static object Value(object o, string key)
        {
            var d = o as Dictionary<string, object>;
            object value;
            return d != null && d.TryGetValue(key, out value) ? value : null;
        }

        /// The object under a key, made if it isn't there.
        static Dictionary<string, object> Child(Dictionary<string, object> o, string key)
        {
            object value;
            var child = o.TryGetValue(key, out value) ? value as Dictionary<string, object> : null;
            if (child == null) o[key] = child = new Dictionary<string, object>();
            return child;
        }

        /// The list under a key, made editable (and made if it isn't there).
        static List<object> List(Dictionary<string, object> o, string key)
        {
            object value;
            var list = new List<object>();
            if (o.TryGetValue(key, out value) && value is IList) foreach (var item in (IList)value) list.Add(item);
            o[key] = list;
            return list;
        }

        /// JSON as Claude Code writes it: two spaces, one value a line.
        static void Write(StringBuilder b, object v, int indent)
        {
            if (v == null) b.Append("null");
            else if (v is string) Quote(b, (string)v);
            else if (v is bool) b.Append((bool)v ? "true" : "false");
            else if (v is IDictionary<string, object>)
            {
                var d = (IDictionary<string, object>)v;
                if (d.Count == 0) { b.Append("{}"); return; }
                b.Append("{\n");
                int i = 0;
                foreach (var pair in d)
                {
                    b.Append(' ', 2 * (indent + 1));
                    Quote(b, pair.Key);
                    b.Append(": ");
                    Write(b, pair.Value, indent + 1);
                    if (++i < d.Count) b.Append(',');
                    b.Append('\n');
                }
                b.Append(' ', 2 * indent).Append('}');
            }
            else if (v is IList)
            {
                var list = (IList)v;
                if (list.Count == 0) { b.Append("[]"); return; }
                b.Append("[\n");
                for (int i = 0; i < list.Count; i++)
                {
                    b.Append(' ', 2 * (indent + 1));
                    Write(b, list[i], indent + 1);
                    if (i < list.Count - 1) b.Append(',');
                    b.Append('\n');
                }
                b.Append(' ', 2 * indent).Append(']');
            }
            else if (v is double) b.Append(((double)v).ToString("R", CultureInfo.InvariantCulture));
            else if (v is IFormattable) b.Append(((IFormattable)v).ToString(null, CultureInfo.InvariantCulture));
            else Quote(b, v.ToString());
        }

        static void Quote(StringBuilder b, string s)
        {
            b.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': b.Append("\\\""); break;
                    case '\\': b.Append("\\\\"); break;
                    case '\n': b.Append("\\n"); break;
                    case '\r': b.Append("\\r"); break;
                    case '\t': b.Append("\\t"); break;
                    case '\b': b.Append("\\b"); break;
                    case '\f': b.Append("\\f"); break;
                    default:
                        if (c < 0x20 || c == (char)0x2028 || c == (char)0x2029) b.Append("\\u").Append(((int)c).ToString("x4"));
                        else b.Append(c);
                        break;
                }
            }
            b.Append('"');
        }
    }

    sealed partial class NotchWindow
    {
        /// From WndProc: a hook's message (see AgentHook.Run).
        void OnAgentHookMessage(string message)
        {
            string[] parts = message.Split('\n');
            if (parts.Length < 7) return;
            long ticks;
            DateTime started = long.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks)
                ? new DateTime(ticks, DateTimeKind.Utc) : DateTime.UtcNow;
            agents.OnHook(parts[0], parts[1], parts[2], parts[3], parts[4], parts[5], started);
        }

        /// Once, the first time Claude Code is seen at work without the hooks: offers them, in the island.
        void OfferAgentHook()
        {
            if (!LiveOn(LiveKind.Agents) || AgentHook.Installed || Settings.Get("agentHookOffered") != null) return;
            Settings.Set("agentHookOffered", "1");
            Program.Log("agent hook: offered");
            ShowAgentHookOffer();
        }

        void ShowAgentHookOffer()
        {
            float s = scale;
            string title = "Know when Claude needs you", button = "Turn on";
            ShowActivity(new Activity
            {
                Key = "agent-hook", Priority = 2, Duration = 9, Interactive = true,
                Width = Math.Max(330, Math.Min(440, (Measure(title, fontValue) + Measure(button, fontSmall)) / s + 130)),
                Draw = (l, r, b, a) =>
                {
                    int x = AgentMark(l + (int)Math.Round(4 * s), b, a, ClaudeColor, AgentState.Waiting) + (int)Math.Round(10 * s);
                    int w = Measure(button, fontSmall) + (int)Math.Round(18 * s);
                    var rect = new RectangleF(r - 2 * s - w, (b - 20 * s) / 2f, w, 20 * s);
                    using (var fill = new SolidBrush(Dim(ClaudeColor, a * 0.9f)))
                    using (var round = RoundRect(rect, 10 * s)) cg.FillPath(fill, round);
                    PutText(button, fontSmall, Color.FromArgb(38, 16, 8), a, (int)Math.Round(rect.X + rect.Width / 2), (int)Math.Round(rect.Bottom), 0, true, (int)Math.Round(rect.Y));
                    AddActivityHit(RectangleF.Inflate(rect, 4 * s, 6 * s), pt => TurnOnAgentHook());
                    PutText(Fit(title, fontValue, (int)Math.Round(rect.X - 10 * s) - x), fontValue, 255, a, x, b, -1, true);
                },
            });
        }

        void TurnOnAgentHook()
        {
            DismissActivity("agent-hook");
            string error = AgentHook.Install();
            if (error == null) ShowMessage("agent-hook", "Claude Code will tell the notch", "from its next session", 2.2);
            else ShowMessage("agent-hook", "Couldn't change Claude Code's settings", error, 3);
        }
    }
}
