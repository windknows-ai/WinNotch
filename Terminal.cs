// The quick terminal: a shortcut (Ctrl+Alt+T by default) drops a small dark terminal under
// the notch; the same shortcut, Esc, or clicking elsewhere hides it again. It talks to one
// PowerShell session that lasts while WinNotch runs, so the folder you cd into and the
// variables you set are still there next time. Commands run without a console of their own:
// ordinary commands and scripts work; programs that need a real console (claude, vim, ssh,
// python with no script...) open in a terminal window of their own, in the same folder. What
// you type while a command runs goes to it (an answer to "Continue? [y/n]"). Ctrl+C stops what's running (by starting a fresh session in the same
// folder), Ctrl+L clears, Up and Down go through the history. The session and whatever it
// starts are in a job of their own, so stopping it (or WinNotch quitting) ends them all.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WinNotch
{
    sealed partial class NotchWindow
    {
        QuickTerminal terminal;

        /// Opened (not just warmed up for a script): the notch stays open above it, or it would
        /// hang on its own below a tiny bump.
        bool terminalOpen;

        bool TerminalUp { get { return terminal != null && !terminal.IsDisposed && terminal.Visible; } }

        void ToggleTerminal()
        {
            if (terminal == null || terminal.IsDisposed) NewTerminal();
            if (terminal.Visible && terminal.ContainsFocus) { terminal.HideTerminal(); return; }
            float s = displayScale;
            int w = (int)Math.Round(Math.Min(780 * s, screen.Width - 40 * s)), h = (int)Math.Round(340 * s);
            // Under the notch, as if it came out of it; under the charts or the music view too,
            // when they're held open.
            float drop = NotchH + (dTarget > 0.5 && KeepDetail ? DetailHeight : 0) + 10;
            var bounds = new Rectangle(screen.X + (screen.Width - w) / 2, screen.Y + (int)Math.Round(drop * s), w, h);
            terminalOpen = true;
            Evaluate();
            terminal.ShowTerminal(bounds, s);
            ScriptWindow("terminal", true, bounds);
            // Above the notch, which keeps itself on top of everything else.
            Native.SetWindowPos(Handle, terminal.Handle, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
        }

        void NewTerminal()
        {
            terminal = new QuickTerminal(this);
            terminal.Hidden += () =>
            {
                terminalOpen = false;
                Evaluate();
                ScriptWindow("terminal", false, Rectangle.Empty);
            };
        }

        void CloseTerminal()
        {
            if (terminal != null && !terminal.IsDisposed) terminal.Shutdown();
        }
    }

    sealed class QuickTerminal : Form
    {
        static readonly Color Back = Color.FromArgb(14, 14, 16), Ink = Color.FromArgb(214, 214, 214),
            Dim = Color.FromArgb(120, 124, 132), Error = Color.FromArgb(255, 128, 116), PromptColor = Color.FromArgb(110, 170, 255);
        // Printed after each command, with the folder it left the session in: "done".
        const string Marker = "\u0001WinNotch-done\u0001";

        readonly RichTextBox output;
        readonly Label prompt;
        readonly TextBox input;
        readonly Panel inputBar;
        readonly NotchWindow notch;
        bool fading;
        Task<Process> starting; // PowerShell, being started in the background
        readonly List<string> history = new List<string>();
        int historyIndex;
        Process shell;
        IntPtr job;
        string folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        bool busy;
        float dpi = 1;

        public QuickTerminal(NotchWindow notch)
        {
            this.notch = notch;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Back;
            KeyPreview = true;
            Text = "WinNotch terminal";

            output = new RichTextBox
            {
                Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = Back,
                ForeColor = Ink, DetectUrls = false, ScrollBars = RichTextBoxScrollBars.Vertical, WordWrap = true,
                TabStop = false,
            };
            inputBar = new Panel { Dock = DockStyle.Bottom, BackColor = Back };
            prompt = new Label { AutoSize = true, ForeColor = PromptColor, BackColor = Back };
            input = new TextBox { BorderStyle = BorderStyle.None, BackColor = Back, ForeColor = Color.White };
            inputBar.Controls.Add(input);
            inputBar.Controls.Add(prompt);
            Controls.Add(output);
            Controls.Add(inputBar);

            input.KeyDown += OnInputKey;
            output.MouseUp += delegate { if (output.SelectionLength == 0) input.Focus(); };
            Deactivate += delegate
            {
                if (Program.Debug)
                {
                    uint pid;
                    Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out pid);
                    string name = "?";
                    try { name = Process.GetProcessById((int)pid).ProcessName; } catch { }
                    Program.Log("terminal: lost focus to " + name);
                }
                HideTerminal();
            };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x80; // WS_EX_TOOLWINDOW: not in Alt+Tab
                p.ClassStyle |= 0x20000; // CS_DROPSHADOW
                return p;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int round = 2, dark = 1, border = 0x00302E2C; // DWMWCP_ROUND; a dark grey edge (COLORREF)
            Native.DwmSetWindowAttribute(Handle, 33, ref round, 4);
            Native.DwmSetWindowAttribute(Handle, 20, ref dark, 4);
            Native.DwmSetWindowAttribute(Handle, 34, ref border, 4);
            // A dark scrollbar, like Explorer's in dark mode.
            Native.SetWindowTheme(output.Handle, "DarkMode_Explorer", null);
        }

        /// Everything but showing it, ahead of time.
        internal void MakeReady(float scale)
        {
            Fit(scale);
            Opacity = 0; // it fades in
            var handles = new[] { Handle, output.Handle, inputBar.Handle, input.Handle, prompt.Handle };
        }

        void Fit(float scale)
        {
            if (scale != dpi || output.Font == null || output.Font.Size != 13 * scale)
            {
                dpi = scale;
                var font = MonoFont(13 * scale);
                output.Font = input.Font = prompt.Font = font;
                Padding = new Padding((int)Math.Round(14 * scale), (int)Math.Round(12 * scale), (int)Math.Round(10 * scale), (int)Math.Round(10 * scale));
                inputBar.Height = (int)Math.Round(26 * scale);
            }
        }

        internal void ShowTerminal(Rectangle bounds, float scale, bool activate = true)
        {
            Fit(scale);
            Bounds = bounds;
            LayoutInput();
            if (activate)
            {
                Opacity = 0;
                if (!Visible) Show();
                Activate();
                input.Focus();
                if (!fading) notch.EachFrame(FadeIn);
                fading = true;
            }
            if (starting == null && (shell == null || shell.HasExited)) StartShellSoon();
        }

        /// In 80 ms, a step for each frame the display shows.
        bool FadeIn(double dt)
        {
            if (!fading || IsDisposed) return false;
            Opacity = Math.Min(1, Opacity + dt / 0.08);
            fading = Opacity < 1;
            return fading;
        }

        internal void HideTerminal()
        {
            fading = false;
            Hide();
            if (Hidden != null) Hidden();
        }

        public event Action Hidden;

        /// Playing a script: shown at once under everything, so it can be filmed from before it's
        /// opened; opened, it comes forward as usual.
        internal void Warm(Rectangle bounds, float scale)
        {
            ShowTerminal(bounds, scale, false);
            Opacity = 1;
            // HWND_BOTTOM, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_SHOWWINDOW
            Native.SetWindowPos(Handle, new IntPtr(1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);
        }

        /// Playing a script: a key typed into the line.
        internal void ScriptType(string text)
        {
            input.SelectionStart = input.TextLength;
            input.SelectedText = text;
        }

        internal void ScriptEnter()
        {
            string command = input.Text;
            input.Clear();
            Run(command);
        }

        internal void Shutdown()
        {
            StopShell();
            Close();
        }

        static Font MonoFont(float pixels)
        {
            foreach (var name in new[] { "Cascadia Mono", "Consolas" })
            {
                var font = new Font(name, pixels, GraphicsUnit.Pixel);
                if (font.Name == name) return font;
                font.Dispose();
            }
            return new Font(FontFamily.GenericMonospace, pixels, GraphicsUnit.Pixel);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, string lParam);

        void LayoutInput()
        {
            // While a command runs, a grey hint in the empty line says what typing does, and how to stop it.
            if (input.IsHandleCreated) SendMessage(input.Handle, 0x1501, IntPtr.Zero, busy ? "running: type to answer it, Ctrl+C to stop" : ""); // EM_SETCUEBANNER
            prompt.Text = PromptText();
            prompt.Location = new Point(0, (int)Math.Round(4 * dpi));
            input.Location = new Point(prompt.PreferredWidth, (int)Math.Round(4 * dpi));
            input.Width = Math.Max(40, inputBar.ClientSize.Width - prompt.PreferredWidth);
        }

        /// "PS ~\Documents>": the folder, with the home folder shortened, its start cut if long.
        string PromptText()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string shown = folder.StartsWith(home, StringComparison.OrdinalIgnoreCase) ? "~" + folder.Substring(home.Length) : folder;
            if (shown.Length > 40) shown = "…" + shown.Substring(shown.Length - 39);
            return (busy ? "… " : "PS ") + shown + "> ";
        }

        // MARK: The session

        void StartShell()
        {
            StopShell();
            string from = folder;
            starting = Task.Run(() => Launch(from));
            TakeShell();
        }

        /// Without waiting for it: starting a process takes a few frames.
        void StartShellSoon()
        {
            StopShell();
            string from = folder;
            starting = Task.Run(() => Launch(from));
            starting.ContinueWith(task => Post(() => { if (starting == task) TakeShell(); }));
        }

        static Process Launch(string folder)
        {
            // The console's code page both ways, so native programs' output (ipconfig in Chinese)
            // comes through as it would in a console window.
            var encoding = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            var info = new ProcessStartInfo("powershell.exe", "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command -")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Directory.Exists(folder) ? folder : Environment.CurrentDirectory,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = encoding, StandardErrorEncoding = encoding,
            };
            return Process.Start(info);
        }

        /// The session that was being started is the one to talk to (waits for it if need be).
        void TakeShell()
        {
            if (starting == null) return;
            var task = starting;
            starting = null;
            try
            {
                var started = task.GetAwaiter().GetResult();
                shell = started;
                job = KillOnCloseJob(started);
                // A stopped session's last lines are dropped, not mixed into the new one's.
                started.OutputDataReceived += (s, e) => { if (e.Data != null) Post(() => { if (shell == started) OnOutput(e.Data, false); }); };
                started.ErrorDataReceived += (s, e) => { if (e.Data != null) Post(() => { if (shell == started) OnOutput(e.Data, true); }); };
                shell.BeginOutputReadLine();
                shell.BeginErrorReadLine();
                // Wide output (Get-Process tables) shouldn't be cut at 80 columns.
                shell.StandardInput.WriteLine("$PSDefaultParameterValues['Out-Default:Width'] = 160; $ProgressPreference = 'SilentlyContinue'");
                busy = false;
                Program.Log("terminal: session started");
            }
            catch (Exception e)
            {
                Append("Couldn't start PowerShell: " + e.Message + "\n", Error);
                shell = null;
            }
        }

        void StopShell()
        {
            TakeShell();
            if (job != IntPtr.Zero) { CloseHandle(job); job = IntPtr.Zero; } // ends everything in it
            if (shell == null) return;
            try { if (!shell.HasExited) shell.Kill(); } catch { }
            shell.Dispose();
            shell = null;
        }

        // A job that ends its processes when its handle is closed. PowerShell goes in as soon as
        // it starts, and what it runs (ping -t, a server) joins it, so Ctrl+C ends those too
        // rather than leaving them running unseen.
        [StructLayout(LayoutKind.Sequential)]
        struct JobLimits
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
            public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JobLimits info, int size);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);

        static IntPtr KillOnCloseJob(Process process)
        {
            IntPtr handle = CreateJobObject(IntPtr.Zero, null);
            if (handle == IntPtr.Zero) return IntPtr.Zero;
            var limits = new JobLimits { LimitFlags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (SetInformationJobObject(handle, 9, ref limits, Marshal.SizeOf(typeof(JobLimits))) && AssignProcessToJobObject(handle, process.Handle))
                return handle;
            Program.Log("terminal: no job (" + Marshal.GetLastWin32Error() + "); stopping ends PowerShell only");
            CloseHandle(handle);
            return IntPtr.Zero;
        }

        void Post(Action action)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(action); } catch (InvalidOperationException) { }
        }

        void OnOutput(string line, bool error)
        {
            int marker = line.IndexOf(Marker, StringComparison.Ordinal);
            if (marker >= 0)
            {
                if (marker > 0) Append(line.Substring(0, marker) + "\n", Ink);
                folder = line.Substring(marker + Marker.Length).Trim();
                busy = false;
                LayoutInput();
                return;
            }
            Append(line + "\n", error ? Error : Ink);
        }

        /// Need a real console: full-screen or interactive programs, opened in a window instead.
        static readonly HashSet<string> Interactive = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "claude", "codex", "gemini", "aider", "copilot", "vim", "nvim", "vi", "nano", "emacs", "micro", "hx", "less", "more",
            "top", "htop", "btop", "ssh", "telnet", "ftp", "sftp", "mosh", "tmux", "screen", "wsl", "bash", "zsh", "fish",
            "pwsh", "powershell", "cmd", "python", "python3", "py", "ipython", "node", "deno", "bun", "irb", "ghci", "lua",
            "sqlite3", "mysql", "psql", "mongosh", "redis-cli", "fzf", "lazygit",
        };
        /// Interactive only when run bare (python, node...); with a script or -c they just run.
        static readonly HashSet<string> BareOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "python", "python3", "py", "node", "deno", "bun", "lua", "irb", "ghci", "wsl", "bash", "zsh", "fish", "pwsh", "powershell", "cmd",
            "sqlite3", "mysql", "psql", "mongosh", "redis-cli",
        };

        static bool NeedsConsole(string command)
        {
            string[] words = command.Trim().TrimStart('&', ' ').Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) return false;
            string name;
            try { name = Path.GetFileNameWithoutExtension(words[0].Trim('"', '\'')); } catch { return false; }
            if (!Interactive.Contains(name)) return false;
            if (BareOnly.Contains(name)) return words.Length == 1;
            // claude -p "..." prints an answer and exits, and --version or --help just print: fine here.
            foreach (var w in words)
                if (w == "-p" || w == "--print" || w == "-v" || w == "--version" || w == "-h" || w == "--help") return false;
            return true;
        }

        /// Opens the command in Windows Terminal (or else a PowerShell window), in the current folder.
        void OpenInConsole(string command)
        {
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
            string where = Directory.Exists(folder) ? folder : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string shellArgs = "-NoLogo -NoExit -EncodedCommand " + encoded;
            try
            {
                Process.Start(new ProcessStartInfo("wt.exe", "-d \"" + where.TrimEnd('\\') + "\" powershell.exe " + shellArgs) { UseShellExecute = true });
            }
            catch
            {
                try { Process.Start(new ProcessStartInfo("powershell.exe", shellArgs) { UseShellExecute = true, WorkingDirectory = where }); }
                catch (Exception e) { Append("Couldn't open a terminal window: " + e.Message + "\n", Error); return; }
            }
            Append("Opened in a terminal window: it needs a real console.\n", Dim);
            Program.Log("terminal: opened a console window");
        }

        void Run(string command)
        {
            if (busy && shell != null && !shell.HasExited)
            {
                // Still running: the line is input for it.
                Append(command + "\n", Dim);
                shell.StandardInput.WriteLine(command);
                return;
            }
            Append(PromptText() + command + "\n", Dim);
            if (command.Length > 0 && (history.Count == 0 || history[history.Count - 1] != command)) history.Add(command);
            historyIndex = history.Count;
            string trimmed = command.Trim();
            if (trimmed == "cls" || trimmed == "clear") { output.Clear(); return; }
            if (trimmed == "exit") { StartShell(); HideTerminal(); return; }
            if (trimmed.Length == 0) return;
            if (NeedsConsole(trimmed)) { OpenInConsole(trimmed); return; }
            TakeShell();
            if (shell == null || shell.HasExited) StartShell();
            if (shell == null) return;
            busy = true;
            LayoutInput();
            // One line per command; then the marker, with the folder it ended in.
            shell.StandardInput.WriteLine(command);
            shell.StandardInput.WriteLine("Write-Output (\"" + Marker + "\" + (Get-Location).ProviderPath)");
        }

        void Append(string text, Color color)
        {
            output.SelectionStart = output.TextLength;
            output.SelectionLength = 0;
            output.SelectionColor = color;
            output.AppendText(text);
            // Keep it to a reasonable length.
            if (output.TextLength > 200000)
            {
                output.Select(0, output.TextLength - 150000);
                output.ReadOnly = false;
                output.SelectedText = "";
                output.ReadOnly = true;
            }
            output.SelectionStart = output.TextLength;
            output.ScrollToCaret();
        }

        void OnInputKey(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                string command = input.Text;
                input.Clear();
                Run(command);
            }
            else if (e.KeyCode == Keys.Escape) HideTerminal();
            else if (e.KeyCode == Keys.Up && history.Count > 0)
            {
                historyIndex = Math.Max(0, historyIndex - 1);
                input.Text = history[historyIndex];
                input.SelectionStart = input.TextLength;
            }
            else if (e.KeyCode == Keys.Down && history.Count > 0)
            {
                historyIndex = Math.Min(history.Count, historyIndex + 1);
                input.Text = historyIndex < history.Count ? history[historyIndex] : "";
                input.SelectionStart = input.TextLength;
            }
            else if (e.Control && e.KeyCode == Keys.L) output.Clear();
            else if (e.Control && e.KeyCode == Keys.C && input.SelectionLength == 0 && busy)
            {
                // Stops what's running: a new session, in the same folder.
                Append("^C\n", Dim);
                StartShell();
                LayoutInput();
            }
            else return;
            e.Handled = e.SuppressKeyPress = true;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            StopShell();
            base.OnFormClosed(e);
        }
    }
}
