// WinNotch: a virtual notch for Windows, drawn at the top center of a screen (the primary one
// unless another is picked).
//
// Two looks, one shape:
//   * Bump:  a tiny black ledge on the screen edge. Push the pointer against it and it springs
//     open into the notch; move away and it tucks back.
//   * Notch: a black island hugging the top edge (concave top corners, rounded bottom).
//
// Modes (right-click menu, remembered in %APPDATA%\WinNotch\settings.ini):
//   * Bump (default): always the bump, opening on hover, whatever windows are open.
//   * Auto: the notch while nothing sits under it, the bump while a window covers that area.
//   * Notch: always the notch.
//
// Smoothness: frames are paced by the compositor (DwmFlush on a helper thread), so the
// morph runs at the display's refresh rate, and each frame draws into one persistent
// premultiplied DIB that goes straight to UpdateLayeredWindow, with no per-frame allocation.
//
// Latency: window moves, focus changes, minimize/restore and show/hide arrive as WinEvents,
// so "is it covered?" is re-checked the moment something changes instead of on a poll.
//
// Built with the C# 5 compiler that ships with Windows (see build.ps1). The rest of the window
// lives in Detail.cs, Activities.cs and Startup.cs (partial class); sensors in Sensors.cs.
// Command-line options are listed in README.md.

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

// Shown in the exe's Properties → Details; bump with each release.
[assembly: System.Reflection.AssemblyTitle("WinNotch")]
[assembly: System.Reflection.AssemblyProduct("WinNotch")]
[assembly: System.Reflection.AssemblyDescription("A notch for Windows")]
[assembly: System.Reflection.AssemblyCopyright("MIT License")]
[assembly: System.Reflection.AssemblyVersion("1.0.8.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.8.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("1.0.8")]

namespace WinNotch
{
    static class Program
    {
        public static bool Debug;
        public static bool Demo;
        /// --detail: open the detail view a few seconds after launch and keep it open (testing).
        public static bool ForceDetail;
        /// --hover: act as if the pointer came to rest on the notch 1.5 s after launch (videos).
        public static bool HoverDemo;
        /// --tour grow|shelf|modes [folder]: a scripted few seconds of use, for videos (Record.cs).
        public static string Tour, TourArg;
        /// --activity-test [name]: show a sample live activity a few seconds after launch
        /// (volume, muted, brightness, charging, unplugged, bluetooth, caps, mic, battery).
        public static string ActivityTest;
        /// --settings [content]: open the settings window at launch, on that page.
        public static string OpenSettingsPage;
        /// --snapshot file.png: once the notch has settled, save just it (transparent
        /// background) and exit. For documentation images.
        public static string SnapshotPath;
        public static string RecordDir;
        public static string Script, ScriptOut; // --script FILE OUT (Script.cs)

        static readonly DateTime launched = DateTime.Now;
        /// The time on the clock: playing a script, a made-up morning that starts at launch.
        public static DateTime Now
        {
            get { return Script == null ? DateTime.Now : new DateTime(2026, 12, 5, 10, 14, 40) + (DateTime.Now - launched); }
        }
        public static double RecordSeconds = 12;
        public static bool TimerTurn;
        /// --media-demo: made-up players instead of the real ones (for screenshots).
        public static bool MediaDemo;
        /// --music: open the music view (as the shortcut does) shortly after launch.
        public static bool ForceMusic, ForceTimer, ForceStopwatch, TimerOnlyOpen, TimerLaps;
        /// A mode forced from the command line for this run; null uses the saved one.
        public static NotchMode? StartMode;

        [STAThread]
        static int Main(string[] args)
        {
            // Run by Claude Code's hooks: pass the news on to the running notch and exit.
            if (args.Length > 0 && args[0] == AgentHook.Arg) return AgentHook.Run();
            // Claude Code's status line (when the Claude weekly usage ring is on): keep its usage.
            if (args.Length > 0 && args[0] == AgentUsage.StatusArg) return AgentUsage.RunStatusLine();
            // --claude-hook on|off: add or take out those hooks and exit (as the setting does).
            int hookArg = Array.IndexOf(args, "--claude-hook");
            if (hookArg >= 0)
            {
                bool on = hookArg + 1 < args.Length && args[hookArg + 1] == "on";
                return (on ? AgentHook.Install() : AgentHook.Remove()) == null ? 0 : 1;
            }

            // --autostart on|off: set launch at login and exit (for scripts and installers).
            int autostart = Array.IndexOf(args, "--autostart");
            if (autostart >= 0)
            {
                bool on = autostart + 1 < args.Length && args[autostart + 1] == "on";
                Autostart.Set(on);
                return 0;
            }

            Debug = Array.IndexOf(args, "--debug") >= 0;
            Demo = Array.IndexOf(args, "--demo") >= 0;
            ForceDetail = Array.IndexOf(args, "--detail") >= 0;
            HoverDemo = Array.IndexOf(args, "--hover") >= 0;
            int tour = Array.IndexOf(args, "--tour");
            if (tour >= 0 && tour + 1 < args.Length)
            {
                Tour = args[tour + 1];
                if (tour + 2 < args.Length && !args[tour + 2].StartsWith("--")) TourArg = args[tour + 2];
            }
            MediaDemo = Array.IndexOf(args, "--media-demo") >= 0;
            ForceMusic = Array.IndexOf(args, "--music") >= 0;
            int timer = Array.IndexOf(args, "--timer");
            ForceTimer = timer >= 0;
            string timerArg = ForceTimer && timer + 1 < args.Length ? args[timer + 1] : "";
            ForceStopwatch = timerArg == "stopwatch" || timerArg == "laps";
            TimerLaps = timerArg == "laps";
            TimerOnlyOpen = timerArg == "open";
            TimerTurn = timerArg == "turn";
            int test = Array.IndexOf(args, "--activity-test");
            if (test >= 0) ActivityTest = test + 1 < args.Length && !args[test + 1].StartsWith("--") ? args[test + 1] : "message";
            int settings = Array.IndexOf(args, "--settings");
            if (settings >= 0) OpenSettingsPage = settings + 1 < args.Length && !args[settings + 1].StartsWith("--") ? args[settings + 1] : "general";
            int snapshot = Array.IndexOf(args, "--snapshot");
            if (snapshot >= 0 && snapshot + 1 < args.Length) SnapshotPath = Path.GetFullPath(args[snapshot + 1]);
            int record = Array.IndexOf(args, "--record");
            if (record >= 0 && record + 1 < args.Length)
            {
                RecordDir = Path.GetFullPath(args[record + 1]);
                double seconds;
                if (record + 2 < args.Length && double.TryParse(args[record + 2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out seconds))
                    RecordSeconds = seconds;
            }
            int script = Array.IndexOf(args, "--script");
            if (script >= 0 && script + 2 < args.Length)
            {
                Script = Path.GetFullPath(args[script + 1]);
                ScriptOut = Path.GetFullPath(args[script + 2]);
            }
            if (Array.IndexOf(args, "--notch") >= 0) StartMode = NotchMode.AlwaysNotch;
            if (Array.IndexOf(args, "--bump") >= 0) StartMode = NotchMode.AlwaysBump;
            if (Array.IndexOf(args, "--auto") >= 0) StartMode = NotchMode.Auto;
            if (Array.IndexOf(args, "--charts") >= 0) StartMode = NotchMode.AlwaysDetail;

            bool created;
            using (var mutex = new Mutex(true, Script != null ? "WinNotch.Script" : "WinNotch.SingleInstance", out created))
            {
                if (!created) return 0;
                // Per-monitor DPI aware (v2), so every coordinate below is in physical pixels.
                try { Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
                if (Script == null) Autostart.Repair();
                Application.EnableVisualStyles();
                // Full garbage collections in the background, not in the middle of an animation.
                System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
                Application.Run(new NotchWindow());
            }
            return 0;
        }

        public static void Log(string line)
        {
            if (!Debug) return;
            try
            {
                File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WinNotch.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + "  " + line + Environment.NewLine);
            }
            catch { }
        }
    }

    /// AlwaysBump is the default (opens when pointed at); the names are what settings.ini stores.
    enum NotchMode { Auto, AlwaysNotch, AlwaysBump, AlwaysDetail, AlwaysMusic }

    /// What the open notch can show. Items are drawn in groups (see Group); the names are what
    /// settings.ini stores, so keep them stable.
    [Flags]
    enum Item
    {
        None = 0,
        Cpu = 1, Ram = 2, Network = 4, Clock = 8, Date = 16, Battery = 32,
        CpuTemp = 1 << 6, CpuClock = 1 << 7, CpuPower = 1 << 8,
        Gpu = 1 << 9, GpuTemp = 1 << 10, GpuClock = 1 << 11, GpuPower = 1 << 12, GpuFan = 1 << 13,
        Fps = 1 << 14, FpsLow = 1 << 15,
        Media = 1 << 16,
        Disk = 1 << 17,
        CodexWeek = 1 << 18, ClaudeWeek = 1 << 19, GeminiWeek = 1 << 20,  // the share of the week's limit used
    }

    /// Items drawn together under one label, in reading order left to right. The clock sits
    /// between them, at the split that balances the two sides.
    enum Group { Cpu, Ram, Gpu, Fps, Network, Date, Battery, Media, Disk, Timer, Agent, Privacy, Codex, Claude, Gemini }

    /// key=value lines in %APPDATA%\WinNotch\settings.ini. Only what the user picked is stored.
    static class Settings
    {
        static readonly string UserPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinNotch", "settings.ini");

        /// A script's run keeps its own (in its output folder): yours are never read or changed.
        static string FilePath { get { return Program.ScriptOut != null ? Path.Combine(Program.ScriptOut, "settings.ini") : UserPath; } }
        static System.Collections.Generic.Dictionary<string, string> values;

        static void Load()
        {
            if (values != null) return;
            values = new System.Collections.Generic.Dictionary<string, string>();
            try
            {
                if (!File.Exists(FilePath)) return;
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
            }
            catch { }
        }

        public static string Get(string key)
        {
            Load();
            string value;
            return values.TryGetValue(key, out value) ? value : null;
        }

        public static void Set(string key, string value)
        {
            Load();
            values[key] = value ?? "";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                var lines = new System.Collections.Generic.List<string>();
                foreach (var pair in values) lines.Add(pair.Key + "=" + pair.Value);
                File.WriteAllLines(FilePath, lines.ToArray());
            }
            catch { }
        }
    }

    sealed partial class NotchWindow : Form
    {
        // Shape sizes, in DIPs (scaled by the monitor's DPI).
        const float RowHeight = 32f, NotchTop = 8f, NotchBottom = 14f;
        const float BumpW = 64f, BumpH = 6f, BumpTop = 3f, BumpBottom = 3f;
        const float ShadowPad = 14f;
        const float MinNotchW = 180f;
        const Item DefaultItems = Item.Cpu | Item.Ram | Item.Clock | Item.Date | Item.Battery | Item.Media;

        // Timing, in seconds.
        const double HoverOpenDelay = 0.04;
        const double HoverCloseDelay = 0.15;
        const double CoverageThrottle = 0.012;

        static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

        // The notch's width: notchW is what's drawn, springing toward notchWTarget (what the
        // shown items need) whenever items are switched on or off.
        float notchW, notchWTarget, wv;
        float headerWTarget;     // what the header's groups need (notchWTarget unless an activity shows)
        float maxNotchW;         // nearly the screen's width
        Item shown = DefaultItems;
        IntPtr measureDc;
        float scale = 1f;
        Rectangle screen;
        Rectangle notchRect;     // where the full notch sits, in screen pixels
        Point origin;            // the canvas's top left, on the desktop
        int canvasW, canvasH;

        // Drawing surface: one top-down 32-bit premultiplied DIB, reused for every frame.
        IntPtr screenDc, memDc, dib, oldBitmap;
        Bitmap surface;
        Graphics gfx;

        // Spring-driven morph: 0 = bump, 1 = notch.
        double p, v, target;
        double lastTick;
        readonly Stopwatch clock = Stopwatch.StartNew();

        // Frame pacing: a helper thread waits for each compositor frame and asks the UI
        // thread for one step, never queuing more than one.
        volatile bool animating;
        int frameQueued;         // 1 from when a frame is asked for until it's been drawn
        long frameDone;          // when the last one was (Stopwatch ticks)
        readonly AutoResetEvent frameSignal = new AutoResetEvent(false);
        Action frameAction;
        int animFrames;
        double animStart, renderTime;

        readonly System.Windows.Forms.Timer pollTimer = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer metricsTimer = new System.Windows.Forms.Timer();

        NotchMode mode = NotchMode.Auto;
        bool covered, hovering;
        double hoverSince = -1, leaveSince = -1;
        double lastCoverageCheck = -1;
        bool coverageDirty;
        bool activityTestShown;
        int pollCount;
        string coveredBy = "";

        // WinEvent hooks; the delegate is kept in a field so the GC can't collect it.
        Native.WinEventProc winEventProc;
        readonly IntPtr[] hooks = new IntPtr[4];

        // Metrics, sampled once a second.
        double cpu, mem;
        int battery = -1;
        bool charging;
        long lastIdle, lastKernel, lastUser;

        // Network throughput in bytes/s, sampled only while it's shown.
        double netDown, netUp;
        long lastRx, lastTx;
        double lastNetTime;

        // CPU/GPU sensors (own thread) and the foreground app's frame rate (ETW).
        readonly HardwareSensors sensors = new HardwareSensors();
        readonly FrameCounter frames = new FrameCounter();
        float fps = float.NaN, fpsLow = float.NaN;
        const Item FrameItems = Item.Fps | Item.FpsLow;

        readonly ContextMenuStrip menu = new ContextMenuStrip();
        ToolStripMenuItem autoItem, notchItem, bumpItem, chartsItem;

        // Text: GDI ClearType needs an opaque background, so content is drawn onto an opaque
        // black buffer (text with GDI, bars with GDI+), then copied into the notch with full
        // alpha. The notch is solid black there anyway, so the result is identical, only sharp.
        IntPtr fontLabel, fontValue, fontTime, fontClock, fontStack, mediaIconFont, fontTitle, fontBody, fontSmall, pinFont, fontBadge, fontDial, fontDialSmall, fontLyric;
        float fontScale;
        IntPtr dibBits;
        IntPtr contentDc, contentDib, contentOld, contentBits;
        Bitmap contentBmp;
        Graphics cg;
        int[] row = new int[0];

        // Which display the notch lives on (its device name), remembered between runs.
        string displayName;
        ToolStripMenuItem displayMenu, showMenu;

        public NotchWindow()
        {
            Text = "WinNotch";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            TopMost = true;

            measureDc = Native.CreateCompatibleDC(IntPtr.Zero);
            Item savedItems;
            string savedShow = Settings.Get("show");
            if (savedShow != null && Enum.TryParse(savedShow, out savedItems)) shown = savedItems;
            order = ParseOrder(Settings.Get("order"));
            LoadShortcuts();
            LoadModeSettings();
            LoadCardOrder();
            LoadVisualizer();
            LoadChartRange();
            LoadLyrics();
            LoadShelf();
            LoadTimer();
            if (Program.Script == null) PhoneRelay.Start();
            TwoRows = Settings.Get("twoRows") == bool.TrueString;
            foreach (string name in (Settings.Get("lowerRow") ?? "").Split(','))
            {
                Group group;
                if (Enum.TryParse(name, out group) && Enum.IsDefined(typeof(Group), group) && !lowerRow.Contains(group))
                    lowerRow.Add(group);
            }
            LoadLiveSettings();
            MeterStyle savedStyle;
            if (Enum.TryParse(Settings.Get("meter"), out savedStyle)) meterStyle = savedStyle;
            SampleMetrics(); // battery presence affects the width
            displayName = Settings.Get("display");
            ComputeGeometry();

            UpdateSensorNeeds();
            sensors.Start();
            if ((shown & FrameItems) != 0) frames.Start();

            frameAction = Frame;
            pollTimer.Interval = 25;
            pollTimer.Tick += delegate { RunPoll(); };
            metricsTimer.Interval = 1000;
            metricsTimer.Tick += delegate { RunMetrics(); };

            BuildMenu();
            MouseUp += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Right && !dragging) menu.Show(Cursor.Position);
                OnRelease(InCanvas(e));
            };
            MouseDown += delegate(object s, MouseEventArgs e) { OnPress(InCanvas(e)); };
            MouseMove += delegate(object s, MouseEventArgs e) { OnPointerMove(InCanvas(e)); };
            MouseWheel += delegate(object s, MouseEventArgs e) { e = InCanvas(e); OnTimerWheel(e); OnMixerWheel(e); OnAgentsWheel(e); OnVolumeWheel(e); };

            SystemEvents.DisplaySettingsChanged += delegate { MoveToDisplay(displayName, false); };
            menu.Opening += delegate { RefreshDisplayMenu(); };
        }

        /// Once a second: readings, history, the charger, and a redraw while open.
        const Item UsageItems = Item.CodexWeek | Item.ClaudeWeek | Item.GeminiWeek;

        /// The readings are taken in the background: asking for the network adapters and every
        /// process takes 10 to 100 ms, and the frames waited for it, once a second.
        void MetricsTick()
        {
            if (Interlocked.Exchange(ref sampling, 1) == 1) return; // the last ones are still coming
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    SampleMetrics();
                    // Worked out every second, open or not, so the 5- and 15-minute charts record what
                    // really happened (reading it only while open left the last rate repeating).
                    if (frames.Running) frames.Read(AppProcesses(), out fps, out fpsLow);
                }
                catch (Exception e) { Program.Log("metrics: " + e.Message); }
                try { BeginInvoke((Action)TakeMetrics); }
                catch (InvalidOperationException) { } // closing
                finally { Interlocked.Exchange(ref sampling, 0); }
            });
        }

        int sampling;

        void TakeMetrics()
        {
            if ((shown & UsageItems) != 0) AgentUsage.Refresh(30); // files on disk: twice a minute is plenty
            if ((shown & Item.ClaudeWeek) != 0) AgentUsage.Ask(false); // every few minutes
            if (Program.Script != null && frames.Running)
            {
                // Playing a script: a game holding a steady 60.
                fps = 59 + (Environment.TickCount / 1000 % 3 == 0 ? 0 : 1);
                fpsLow = 52 + Environment.TickCount / 1000 % 4;
            }
            RecordHistory();
            CheckCharger();
            // Settled: nothing animating, or only an alert's pulse with the shape at rest.
            bool settledForSnapshot = !animating
                || ((activityMix >= 1 || islandMix >= 1) && Math.Abs(p - target) < 0.001 && Math.Abs(notchW - notchWTarget) < 0.1f);
            if (Program.SnapshotPath != null && settledForSnapshot
                && Now > (Program.ForceDetail ? 9 : Program.ForceMusic || Program.ForceTimer ? 5 : Program.ActivityTest != null ? 4.5 : 3.5))
            {
                SaveSnapshot(Program.SnapshotPath);
                Application.Exit();
            }
            if (p <= 0.5) return;
            MarkDirty();
            RedrawSoon();
        }

        double lastPollAt, lastMetricsAt;

        void RunPoll()
        {
            lastPollAt = Now;
            long t = Stopwatch.GetTimestamp();
            Poll();
            Spent(0, t);
        }

        void RunMetrics()
        {
            lastMetricsAt = Now;
            long tick = Stopwatch.GetTimestamp();
            try { MetricsTick(); }
            finally { Spent(1, tick); }
        }

        /// Timer messages only arrive when nothing else is waiting, and an endless animation (an
        /// alert pulsing, the visualizer) can keep frames waiting all the time: then the frames
        /// run the poll and the metrics themselves, so the pointer and Ctrl are still noticed.
        void CatchUpTimers()
        {
            double now = Now;
            if (now - lastPollAt > Math.Max(0.05, pollTimer.Interval / 1000.0 * 2)) RunPoll();
            if (now - lastMetricsAt > 1.5) RunMetrics();
        }

        // --debug: where the UI thread's time goes (poll, metrics tick, window events),
        // logged every 10 seconds.
        readonly long[] spentTicks = new long[3];
        readonly int[] spentCalls = new int[3];
        double spentSince = -1;

        void Spent(int what, long since)
        {
            if (!Program.Debug) return;
            double once = (Stopwatch.GetTimestamp() - since) * 1000.0 / Stopwatch.Frequency;
            if (once > 4) Program.Log(string.Format(English, "ui busy: {0} took {1:F1} ms", what == 0 ? "poll" : what == 1 ? "metrics" : "window event", once));
            spentTicks[what] += Stopwatch.GetTimestamp() - since;
            spentCalls[what]++;
            if (spentSince < 0) spentSince = Now;
            if (Now - spentSince < 10) return;
            double ms = 1000.0 / Stopwatch.Frequency;
            Program.Log(string.Format(English, "ui time per 10 s: poll {0:F1} ms ({1} calls), metrics {2:F1} ms ({3}), window events {4:F1} ms ({5})",
                spentTicks[0] * ms, spentCalls[0], spentTicks[1] * ms, spentCalls[1], spentTicks[2] * ms, spentCalls[2]));
            Array.Clear(spentTicks, 0, 3);
            Array.Clear(spentCalls, 0, 3);
            spentSince = Now;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                // Layered (per-pixel alpha) | tool window (no Alt-Tab) | topmost | never takes focus.
                cp.ExStyle |= 0x80000 | 0x80 | 0x8 | 0x08000000;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            CreateSurface();
            covered = IsCovered();
            lastCoverageCheck = Now;
            target = p = WantNotch() ? 1 : 0;
            Program.Log("start: mode=" + mode + " screen=" + screen +" scale=" + scale + " notch=" + notchRect + " covered=" + covered + " by " + coveredBy);
            RenderAll();
            if (Program.Debug)
            {
                var layout = new StringBuilder("layout: canvas " + canvasW + ", center " + canvasW / 2);
                foreach (var pair in groupX) layout.Append(", " + pair.Key + "@" + (int)pair.Value + "+" + groupW[pair.Key]);
                Program.Log(layout.ToString());
            }

            var frameThread = new Thread(FrameLoop);
            frameThread.IsBackground = true;
            frameThread.Name = "WinNotch frames";
            // Busy programs shouldn't hold the animations up (they take a small part of one core).
            frameThread.Priority = Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            Native.KeepFast();
            frameThread.Start();

            InstallHooks();
            if (Program.Script == null) RegisterShortcuts(); // the script presses its own keys
            StartLive();
            StartMedia();
            CreateTray();
            pollTimer.Start();
            metricsTimer.Start();
            if (Program.Demo) StartDemo();
            if (Program.Tour != null) StartTour(Program.Tour);
            if (Program.Script != null) StartScript();
            if (Program.OpenSettingsPage != null) OpenSettings(Program.OpenSettingsPage);
            GetReady();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            animating = false;
            pollTimer.Stop();
            metricsTimer.Stop();
            foreach (var hook in hooks)
                if (hook != IntPtr.Zero) Native.UnhookWinEvent(hook);
            frames.Stop(); // ETW sessions outlive their process unless stopped
            UnregisterShortcuts();
            CloseTerminal();
            ShutImmersive();
            PhoneRelay.Stop();
            StopLive();
            mediaTimer.Stop();
            spectrum.Stop();
            RemoveTray();
            DestroySurface();
            DeleteFonts();
            Native.DeleteDC(measureDc);
            base.OnFormClosed(e);
        }

        double Now { get { return clock.Elapsed.TotalSeconds; } }

        // MARK: Geometry

        /// The chosen display, or the primary one if it isn't connected.
        Screen TargetScreen()
        {
            foreach (var s in Screen.AllScreens)
                if (s.DeviceName == displayName) return s;
            return Screen.PrimaryScreen;
        }

        void MoveToDisplay(string name, bool remember)
        {
            displayName = name;
            if (remember) Settings.Set("display", name);
            ComputeGeometry();
            CreateSurface();
            hovering = false;
            dTarget = dp = dv = 0;
            CheckCoverage();
            target = p = WantNotch() ? 1 : 0;
            v = 0;
            RenderAll();
            Program.Log("display: " + screen + " scale=" + scale);
        }

        void ComputeGeometry()
        {
            screen = TargetScreen().Bounds;
            uint dpiX = 96, dpiY;
            try
            {
                var monitor = Native.MonitorFromPoint(new Native.POINT(screen.X + 1, screen.Y + 1), 1);
                if (Native.GetDpiForMonitor(monitor, 0, out dpiX, out dpiY) != 0) dpiX = 96;
            }
            catch { dpiX = 96; }
            displayScale = dpiX / 96f;
            // Room for the tallest page (a full agents list or mixer), its rounded bottom and its shadow.
            float tallest = Math.Max(Math.Max(ExpandedH, MusicH), Math.Max(AgentsMostH, 8 + (1 + MixerRowsMost) * MixerRowH + 10));
            canvasH = (int)Math.Ceiling((2 * RowHeight + tallest + IslandH + 8 + ShadowPad) * displayScale);
            canvasW = viewW = viewH = 0;
            groupX.Clear(); // pixel positions from another scale; they re-seed in place
            clockX = float.NaN;
            UpdateTargetWidth();
            notchW = notchWTarget;
            wv = 0;
            rowsOut = Rows;
        }

        internal bool TwoRows { get; private set; }
        /// How many rows the header has (the second only while something in it shows), and how
        /// many are out right now: a row comes and goes smoothly.
        int Rows { get { return TwoRows && lowerRow.Exists(Shows) ? 2 : 1; } }
        float rowsOut = 1;
        /// The header's height, in DIPs.
        float NotchH { get { return RowHeight * rowsOut; } }
        /// The open shape's height without the detail: an activity in the header's place is one
        /// row, however many the header has.
        float OpenH { get { return Lerp(NotchH, RowHeight, Smooth(activityMix)); } }
        int rowOffset;
        readonly System.Collections.Generic.List<Group> lowerRow = new System.Collections.Generic.List<Group>();

        internal void SetTwoRows(bool enabled)
        {
            TwoRows = enabled;
            Settings.Set("twoRows", enabled.ToString());
            MoveToDisplay(displayName, false);
        }

        float displayScale = 1f;

        void SetLayoutScale(float value)
        {
            scale = value;
            if (fontScale != scale)
            {
                fontScale = scale;
                DeleteFonts();
                fontLabel = MakeFont(11.5f, 400);
                fontValue = MakeFont(12.5f, 600);
                fontTime = MakeFont(15f, 600);
                fontClock = MakeFont(22f, 600, true);
                fontStack = MakeFont(10.6f, 700);
                iconFont = MakeIconFont(16f);
                mediaIconFont = MakeIconFont(19f);
                fontTitle = MakeFont(18f, 600, true);
                fontBody = MakeFont(13.5f, 400);
                fontSmall = MakeFont(10.5f, 400);
                pinFont = MakeIconFont(11.5f);
                fontBadge = MakeFont(7.5f, 700);
                fontDial = MakeFont(21f, 300, true);
                fontDialSmall = MakeFont(17f, 300, true);
                fontLyric = MakeFont(15f, 600);
            }

        }

        /// The notch hugs what it shows; the detail is at least as wide as its cards need.
        void UpdateTargetWidth()
        {
            float available = screen.Width - 40 * displayScale;
            SetLayoutScale(displayScale);
            float needed = ContentWidth();
            // Measure again after scaling because font metrics round to whole pixels.
            while (needed > available && scale > 0.15f)
            {
                SetLayoutScale(Math.Max(0.15f, scale * Math.Min(0.98f, available / needed)));
                needed = ContentWidth();
            }
            maxNotchW = available / scale;
            headerWTarget = Clamp(needed / scale, MinNotchW, maxNotchW);
            // An activity on screen sets the shape's width; the header keeps its own layout. (In
            // the always-open modes it shows in the island below instead: the notch stays.)
            notchWTarget = ActivityVisible && !IslandMode ? Clamp(activity.Width, MinNotchW, maxNotchW) : headerWTarget;
            detailWTarget = DetailWidth();
            int w = (int)(headerWTarget * scale);
            notchRect = new Rectangle(screen.X + (screen.Width - w) / 2, screen.Y, w, (int)(Rows * RowHeight * scale));
            SizeCanvas(false);
            if (IsHandleCreated && rowsOut != Rows) StartAnimation(); // the second row comes or goes
        }

        /// The drawing buffers are as wide as the widest page needs, plus spring overshoot and
        /// shadow, so opening one never has to make new ones (which takes a frame or two). The
        /// window shows the middle of them, as much as the widest shape it may draw next: it
        /// grows before a wider one animates in, and shrinks once things settle. All of it is
        /// pushed each frame, so smaller is cheaper.
        void SizeCanvas(bool allowShrink)
        {
            float extra = (detailWTarget - headerWTarget) * (float)Math.Max(dp, dTarget);
            float widest = Math.Max(notchWTarget, notchW) + Math.Max(0, extra);
            int needed = WidthFor(widest);
            float most = Math.Max(Math.Max(widest, headerWTarget), Math.Max(MusicVisW, Math.Max(detailWTarget, Math.Max(TimerW, Math.Max(MixerW, Math.Max(AgentsW, ShelfW))))));
            int room = Math.Max(needed, WidthFor(Math.Min(most, maxNotchW)));
            if (room > canvasW)
            {
                canvasW = room;
                origin = new Point(screen.X + (screen.Width - canvasW) / 2, screen.Y);
                viewW = 0;
                if (gfx != null) CreateSurface();
            }
            // The header alone, with room for the island under it, or a page.
            bool page = dTarget > 0.5 || dp > 0.001;
            int tall = page ? canvasH : Math.Min(canvasH, (int)Math.Ceiling((Math.Max(Rows, rowsOut) * RowHeight + IslandH + 8 + ShadowPad) * displayScale));
            if (tall > viewH || (allowShrink && tall < viewH)) viewH = tall;
            if (needed > viewW || (allowShrink && needed < viewW - 64)) viewW = needed;
            viewX = (canvasW - viewW) / 2;
            // Once the window exists, it's never moved or resized on its own: the next frame's
            // UpdateLayeredWindow sets position, size and pixels in one go. Moving it here first
            // showed the old, narrower frame at the new, further-left position for a frame or two.
            if (!IsHandleCreated) Bounds = new Rectangle(origin.X + viewX, origin.Y, viewW, viewH);
        }

        int WidthFor(float shape)
        {
            return Math.Min(screen.Width, (int)Math.Ceiling((shape * 1.08f + 2 * ShadowPad) * scale));
        }

        int viewX, viewW, viewH; // the part of the canvas the window shows, from its top

        /// The mouse's place in the window, in the canvas.
        MouseEventArgs InCanvas(MouseEventArgs e)
        {
            return new MouseEventArgs(e.Button, e.Clicks, e.X + viewX, e.Y, e.Delta);
        }

        internal void ToggleItem(Item item)
        {
            shown ^= item;
            Settings.Set("show", shown.ToString());
            if (item == Item.Network && Shows(item))
            {
                lastNetTime = 0; // fresh baseline, no stale rate
                SampleNetwork();
            }
            if (item == Item.ClaudeWeek && Program.Script == null)
            {
                // Claude Code tells its usage only to a status line: WinNotch becomes it while
                // the ring is on (if Claude Code has none of its own), and stops when it's off.
                if (Shows(item)) AgentHook.InstallStatusLine();
                else AgentHook.RemoveStatusLine();
            }
            if ((item & UsageItems) != 0 && Shows(item)) AgentUsage.Refresh(0);
            if (item == Item.ClaudeWeek && Shows(item)) AgentUsage.Ask(true);
            UpdateSensorNeeds();
            sensors.Poke();
            if ((shown & FrameItems) != 0) frames.Start();
            else frames.Stop();
            UpdateTargetWidth();
            StartAnimation();
        }

        int appPid, familyPid;
        double familyTime = -10;
        System.Collections.Generic.HashSet<int> family;

        /// The foreground app's process and its descendants: browsers and Electron apps draw in
        /// a child "GPU process", so that's where their frames are presented. Rebuilt when the
        /// foreground app changes, or every 3 seconds (children come and go).
        System.Collections.Generic.HashSet<int> AppProcesses()
        {
            uint pid;
            Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out pid);
            if (pid != myPid && pid != 0) appPid = (int)pid; // our own menu: keep the last app
            if (family != null && familyPid == appPid && Now - familyTime < 3) return family;
            familyPid = appPid;
            familyTime = Now;

            var found = new System.Collections.Generic.HashSet<int> { appPid }; // the field, once it's whole: this runs in the background
            var children = new System.Collections.Generic.Dictionary<int, System.Collections.Generic.List<int>>();
            IntPtr snapshot = Native.CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
            if (snapshot == new IntPtr(-1)) return family = found;
            try
            {
                var entry = new Native.PROCESSENTRY32();
                entry.dwSize = (uint)Marshal.SizeOf(typeof(Native.PROCESSENTRY32));
                for (bool ok = Native.Process32First(snapshot, ref entry); ok; ok = Native.Process32Next(snapshot, ref entry))
                {
                    int parent = (int)entry.th32ParentProcessID;
                    System.Collections.Generic.List<int> list;
                    if (!children.TryGetValue(parent, out list)) children[parent] = list = new System.Collections.Generic.List<int>();
                    list.Add((int)entry.th32ProcessID);
                }
            }
            finally { Native.CloseHandle(snapshot); }

            var queue = new System.Collections.Generic.Queue<int>();
            queue.Enqueue(appPid);
            while (queue.Count > 0 && found.Count < 256)
            {
                System.Collections.Generic.List<int> list;
                if (!children.TryGetValue(queue.Dequeue(), out list)) continue;
                foreach (int child in list)
                    if (found.Add(child)) queue.Enqueue(child);
            }
            return family = found;
        }


        /// A ClearType font at an exact pixel height: Segoe UI Variable on Windows 11 (its Text
        /// and Display cuts are tuned for small and large sizes), else Segoe UI.
        IntPtr MakeFont(float size, int weight, bool display = false)
        {
            int px = (int)Math.Round(size * scale);
            return Native.CreateFont(-px, 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5 /* CLEARTYPE_QUALITY */, 0, TextFace(display));
        }

        static string textFace, displayFace;
        static string TextFace(bool display)
        {
            if (textFace == null)
            {
                textFace = displayFace = "Segoe UI";
                using (var installed = new System.Drawing.Text.InstalledFontCollection())
                    foreach (var family in installed.Families)
                    {
                        if (family.Name == "Segoe UI Variable Text") textFace = family.Name;
                        if (family.Name == "Segoe UI Variable Display") displayFace = family.Name;
                    }
            }
            return display ? displayFace : textFace;
        }

        /// Windows' icon font: Segoe Fluent Icons (Windows 11), else Segoe MDL2 Assets (10).
        IntPtr MakeIconFont(float size)
        {
            int px = (int)Math.Round(size * scale);
            string face = IconFace();
            return Native.CreateFont(-px, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, face);
        }

        static string iconFace;
        static string IconFace()
        {
            if (iconFace == null)
            {
                iconFace = "Segoe MDL2 Assets";
                using (var installed = new System.Drawing.Text.InstalledFontCollection())
                    foreach (var family in installed.Families)
                        if (family.Name == "Segoe Fluent Icons") iconFace = family.Name;
            }
            return iconFace;
        }

        void DeleteFonts()
        {
            foreach (var font in new[] { fontLabel, fontValue, fontTime, fontClock, fontStack, iconFont, mediaIconFont, fontTitle, fontBody, fontSmall, pinFont, fontBadge, fontDial, fontDialSmall, fontLyric })
                if (font != IntPtr.Zero) Native.DeleteObject(font);
            measured.Clear(); // keyed by font handle, which may be reused
            fontLabel = fontValue = fontTime = fontClock = fontStack = iconFont = mediaIconFont = fontTitle = fontBody = fontSmall = pinFont = fontBadge = fontDial = fontDialSmall = fontLyric = IntPtr.Zero;
        }

        IntPtr CreateDib(out IntPtr bits)
        {
            var info = new Native.BITMAPINFOHEADER();
            info.biSize = (uint)Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
            info.biWidth = canvasW;
            info.biHeight = -canvasH; // top-down
            info.biPlanes = 1;
            info.biBitCount = 32;
            return Native.CreateDIBSection(screenDc, ref info, 0, out bits, IntPtr.Zero, 0);
        }

        void CreateSurface()
        {
            DestroySurface();
            surfaceVersion++;
            screenDc = Native.GetDC(IntPtr.Zero);
            memDc = Native.CreateCompatibleDC(screenDc);
            dib = CreateDib(out dibBits);
            oldBitmap = Native.SelectObject(memDc, dib);
            // GDI+ draws premultiplied BGRA straight into the DIB, which is what UpdateLayeredWindow wants.
            surface = new Bitmap(canvasW, canvasH, canvasW * 4, PixelFormat.Format32bppPArgb, dibBits);
            gfx = Graphics.FromImage(surface);
            gfx.SmoothingMode = SmoothingMode.AntiAlias;
            gfx.PixelOffsetMode = PixelOffsetMode.HighQuality;
            gfx.CompositingQuality = CompositingQuality.HighSpeed;

            // The opaque content buffer, same size, shared by GDI (text) and GDI+ (bars).
            contentDc = Native.CreateCompatibleDC(screenDc);
            contentDib = CreateDib(out contentBits);
            contentOld = Native.SelectObject(contentDc, contentDib);
            Native.SetBkMode(contentDc, 1); // TRANSPARENT
            contentBmp = new Bitmap(canvasW, canvasH, canvasW * 4, PixelFormat.Format32bppRgb, contentBits);
            cg = Graphics.FromImage(contentBmp);
            cg.SmoothingMode = SmoothingMode.AntiAlias;
            cg.PixelOffsetMode = PixelOffsetMode.HighQuality;
            if (row.Length < canvasW) row = new int[canvasW];
            CreateLayers();
        }

        void DestroySurface()
        {
            DestroyLayers();
            if (cg != null) { cg.Dispose(); cg = null; }
            if (contentBmp != null) { contentBmp.Dispose(); contentBmp = null; }
            if (contentDc != IntPtr.Zero)
            {
                Native.SelectObject(contentDc, contentOld);
                Native.DeleteDC(contentDc);
                contentDc = IntPtr.Zero;
            }
            if (contentDib != IntPtr.Zero) { Native.DeleteObject(contentDib); contentDib = IntPtr.Zero; }
            if (gfx != null) { gfx.Dispose(); gfx = null; }
            if (surface != null) { surface.Dispose(); surface = null; }
            if (memDc != IntPtr.Zero)
            {
                Native.SelectObject(memDc, oldBitmap);
                Native.DeleteDC(memDc);
                memDc = IntPtr.Zero;
            }
            if (dib != IntPtr.Zero) { Native.DeleteObject(dib); dib = IntPtr.Zero; }
            if (screenDc != IntPtr.Zero) { Native.ReleaseDC(IntPtr.Zero, screenDc); screenDc = IntPtr.Zero; }
        }

        // MARK: State

        bool WantNotch()
        {
            if (AlwaysOpen || musicPinned || shelfPinned || timerPinned || mixerPinned || agentsPinned || terminalOpen || fileDragOver || ActivityVisible) return true;
            if (mode == NotchMode.AlwaysBump) return hovering;
            return !covered || hovering;
        }

        /// Starts the morph if the wanted shape changed. Safe to call as often as you like.
        void Evaluate()
        {
            double t = WantNotch() ? 1 : 0;
            if (t == target) return;
            target = t;
            // Opening: GPU sensors are only read while open, so read them now.
            sensors.Open = t > 0.5;
            if (t > 0.5) sensors.Poke();
            StartAnimation();
        }

        void StartAnimation()
        {
            MarkDirty(); // whatever it's for has changed something
            if (animating) return;
            lastTick = Now;
            animStart = lastTick;
            animFrames = 0;
            renderTime = 0;
            animating = true;
            frameSignal.Set();
        }

        void Poll()
        {
            double now = Now;
            sensors.Open = target > 0.5;
            PollFileDrag();
            Native.POINT c;
            Native.GetCursorPos(out c);

            // Open: the whole notch (plus a little slack) keeps it open.
            // Bump: the pointer has to be pushed against the top edge, right at the bump.
            Rectangle hot;
            if (dTarget > 0.5)
            {
                hot = DetailRect();
                hot.Inflate((int)(8 * scale), 0);
                hot.Height += (int)(8 * scale);
            }
            else if (target > 0.5)
            {
                // The shape as drawn right now: while a narrow activity shows, pointing beside
                // it (where the wider header would be) mustn't count.
                int w = (int)(Lerp(BumpW, notchW, (float)Math.Min(1, p)) * scale);
                hot = new Rectangle(screen.X + (screen.Width - w) / 2, screen.Y, w, (int)(OpenH * scale));
                hot.Inflate((int)(8 * scale), 0);
                hot.Height += (int)(8 * scale);
            }
            else
            {
                int half = (int)((BumpW / 2 + 24) * scale);
                int cx = screen.X + screen.Width / 2;
                hot = new Rectangle(cx - half, screen.Y, half * 2, (int)((BumpH + 2) * scale));
            }

            EndLostPress(now);
            if (pressing && !dragging && now - pressTime >= LongPress) BeginDrag();
            CheckCardPress(now);
            if (testPointer.HasValue) { c.X = testPointer.Value.X; c.Y = testPointer.Value.Y; } // a tour pointing at things
            bool inside = hot.Contains(c.X, c.Y) || (Program.HoverDemo && now > 1.5);
            if (!TimerOpen) timerVisited = false;
            else if (inside && hovering) timerVisited = true;
            if (!MixerOpen) mixerVisited = false;
            else if (inside && hovering) mixerVisited = true;
            if (!AgentsOpen) agentsVisited = false;
            else if (inside && hovering) agentsVisited = true;
            if (!inside) { dwellBlocked = false; hoverBlocked = false; }

            WatchMenu();
            if (menu.Visible || pressing || dragging || seeking || volumeDragging || cardPressing || cardDragging || barDragging || dialDragging || shotPressing || mixerDragging >= 0)
            {
                // Stay open while the menu is up (changes in it show live) or a group is held.
                hovering = true;
                hoverSince = -1;
                leaveSince = -1;
            }
            else if (inside && !hoverBlocked)
            {
                leaveSince = -1;
                if (!hovering)
                {
                    if (hoverSince < 0) hoverSince = now;
                    if (now - hoverSince >= HoverOpenDelay) hovering = true;
                }
            }
            else
            {
                hoverSince = -1;
                if (hovering)
                {
                    if (leaveSince < 0) leaveSince = now;
                    if (now - leaveSince >= HoverCloseDelay) hovering = false;
                }
            }

            // Resting on the open notch for a while opens the detail; leaving closes it.
            SettlePages();
            if (target > 0.5 && inside && !menu.Visible && !pressing && !dragging && dTarget < 0.5 && !AlwaysOpen
                && detailPage == DetailPage.Charts && !pendingPage.HasValue && !dwellBlocked && !OnInteractiveActivity)
            {
                if (dwellSince < 0) dwellSince = now;
                if (now - dwellSince >= DetailDelay && CardGroups().Count > 0) SetDetail(true);
            }
            else if (!inside || pressing || dragging || menu.Visible)
            {
                dwellSince = -1;
            }
            if (Program.ForceDetail)
            {
                if (now > 4 && target > 0.5 && dTarget < 0.5) SetDetail(true);
            }
            // (The always-open modes don't open it while the music is full screen: the notch
            // stays folded over it.)
            else if (mode == NotchMode.AlwaysDetail && !ImmersiveUp && dTarget < 0.5 && dp < 0.02 && detailPage == DetailPage.Charts && !pendingPage.HasValue) SetDetail(true);
            else if (mode == NotchMode.AlwaysMusic && !ImmersiveUp && dTarget < 0.5 && dp < 0.02 && !pendingPage.HasValue && !fileDragOver) OpenMusic(true);
            else if (dTarget > 0.5 && !KeepDetail && (!hovering || target < 0.5)) SetDetail(false);
            if (Program.ForceTimer && now > 1.5 && !musicTestShown)
            {
                musicTestShown = true;
                OpenTimer(true);
                if (Program.ForceStopwatch)
                {
                    stopwatchMode = true;
                    StartStopwatch();
                    if (Program.TimerLaps)
                    {
                        // Nine laps of uneven length, for testing the list.
                        var lapper = new System.Windows.Forms.Timer { Interval = 1100 };
                        int count = 0;
                        lapper.Tick += delegate { Lap(); if (++count == 9) lapper.Stop(); lapper.Interval = 750 + count * 263 % 500; };
                        lapper.Start();
                    }
                }
                else if (Program.TimerTurn) TurnDialForDemo();
                else if (!Program.TimerOnlyOpen) StartTimer();
            }
            if (Program.ForceMusic && now > 1.5 && !musicTestShown)
            {
                musicTestShown = true;
                OpenMusic(true);
            }
            if (Program.ActivityTest != null && now > 3 && !activityTestShown)
            {
                // Several, comma-separated, play one after another, 2.6 s apart.
                activityTestShown = true;
                var names = Program.ActivityTest.Split(',');
                ShowTestActivity(names[0]);
                if (names.Length > 1)
                {
                    int next = 1;
                    var sequence = new System.Windows.Forms.Timer { Interval = 2600 };
                    sequence.Tick += delegate
                    {
                        DismissActivity(activity != null ? activity.Key : "");
                        ShowTestActivity(names[next]);
                        if (++next == names.Length) sequence.Stop();
                    };
                    sequence.Start();
                }
            }
            if (Program.Script == null) CheckCapsLock();
            UpdateMediaTimer();
            UpdateClickThrough();
            UpdatePinnedHover(inside, now);
            TickActivities(now);

            // Near the top edge, check the pointer every 15 ms; elsewhere every 60 ms is plenty.
            // (Open, the pointer has to be watched closely to know when it leaves.)
            bool near = hovering || target > 0.5 || c.Y - screen.Y < 120 * scale;
            int interval = near ? 15 : 60;
            if (pollTimer.Interval != interval) pollTimer.Interval = interval;

            pollCount++;
            // Events cover almost everything; this catches what they don't, twice a second.
            // Only Auto mode cares whether a window covers the notch.
            if (mode == NotchMode.Auto && (coverageDirty || now - lastCoverageCheck >= 0.5)) CheckCoverage();
            if (pollCount % 60 == 0 && !menu.Visible)
            {
                // Other topmost windows can end up above us; quietly take the top back. All but
                // the quick terminal: while it's up, the notch goes just under it.
                Native.SetWindowPos(Handle, TerminalUp ? terminal.Handle : new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            }
            Evaluate();
        }

        bool pressSeen;              // the button was seen down during this press
        double pressGoneSince = -1;

        /// A press or drag whose release never arrived (something else took the mouse) ends once
        /// the button is seen to be up: otherwise it held the notch open and drawing forever.
        void EndLostPress(double now)
        {
            bool holding = pressing || dragging || seeking || volumeDragging || barDragging || dialDragging
                || cardPressing || cardDragging || shotPressing || shelfPress >= 0 || mixerDragging >= 0;
            if (!holding || Program.Script != null || Program.Tour != null)
            {
                pressSeen = false;
                pressGoneSince = -1;
                return;
            }
            if (Held(SystemInformation.MouseButtonsSwapped ? 0x02 : 0x01))
            {
                pressSeen = true;
                pressGoneSince = -1;
                return;
            }
            if (!pressSeen) return;
            if (pressGoneSince < 0) { pressGoneSince = now; return; }
            if (now - pressGoneSince < 0.15) return; // the release is likely on its way
            Program.Log("drag: the release never came, ending it");
            pressSeen = false;
            pressGoneSince = -1;
            OnRelease(new MouseEventArgs(MouseButtons.Left, 1, lastPointer.X, lastPointer.Y, 0));
        }

        int eventCount, windowEventCount, coverageChecks;

        void CheckCoverage()
        {
            coverageChecks++;
            coverageDirty = false;
            lastCoverageCheck = Now;
            bool was = covered;
            covered = IsCovered();
            if (was != covered)
            {
                Program.Log("covered=" + covered + (covered ? " by " + coveredBy : ""));
                Evaluate();
            }
        }

        // MARK: WinEvents

        void InstallHooks()
        {
            winEventProc = OnWinEvent;
            const uint outOfContext = 0x0000 | 0x0002; // WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS
            hooks[0] = Native.SetWinEventHook(0x0003, 0x0003, IntPtr.Zero, winEventProc, 0, 0, outOfContext); // foreground
            hooks[1] = Native.SetWinEventHook(0x000A, 0x000B, IntPtr.Zero, winEventProc, 0, 0, outOfContext); // move/size start, end
            hooks[2] = Native.SetWinEventHook(0x0016, 0x0017, IntPtr.Zero, winEventProc, 0, 0, outOfContext); // minimize start, end
            hooks[3] = Native.SetWinEventHook(0x8001, 0x800B, IntPtr.Zero, winEventProc, 0, 0, outOfContext); // destroy, show, hide, reorder, location
        }

        void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            long t = Stopwatch.GetTimestamp();
            try { WinEvent(eventType, hwnd, idObject, idChild); }
            finally { Spent(2, t); }
        }

        void WinEvent(uint eventType, IntPtr hwnd, int idObject, int idChild)
        {
            eventCount++;
            if (mode != NotchMode.Auto) return; // nothing else depends on coverage
            // Only whole top-level windows, not carets, cursors or controls inside them.
            if (idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero) return;
            if (Native.GetAncestor(hwnd, 2) != hwnd) return;

            if (eventType == 0x800B)
            {
                // Location changes stream in (some apps fire them every frame; an animated
                // Rainmeter skin, 60 a second), so they're filtered cheaply first. Windows the
                // coverage check ignores anyway (tool windows, click-through overlays) can't
                // change the answer.
                int ex = Native.GetWindowLong(hwnd, -20);
                if ((ex & 0x80) != 0 && (ex & 0x40000) == 0) return;
                if ((ex & 0x20) != 0 && (ex & 0x80000) != 0) return;
                // Then only one that can change the answer: the covering window leaving the
                // area, or a window entering it while nothing covers it. The plain window rect
                // (cheap) contains the DWM frame, so if it misses the area the frame does too.
                Native.RECT rough;
                bool inside = Native.GetWindowRect(hwnd, out rough)
                    && Rectangle.FromLTRB(rough.Left, rough.Top, rough.Right, rough.Bottom).IntersectsWith(notchRect)
                    && Intersects(hwnd);
                if (hwnd == coveringHwnd ? inside : (!inside || covered)) return;
            }

            windowEventCount++;
            if (Program.Debug && windowEventCount % 50 == 0)
                Program.Log("events: " + eventCount + " total, " + windowEventCount + " relevant, " + coverageChecks + " checks; last " + eventType.ToString("X4"));
            if (Now - lastCoverageCheck >= CoverageThrottle) CheckCoverage();
            else coverageDirty = true; // the next poll picks it up
        }

        // MARK: Frames

        void FrameLoop()
        {
            Native.KeepFast();
            while (true)
            {
                frameSignal.WaitOne();
                while (animating || redraw || liveFrames || stepping)
                {
                    // Blocks until the compositor's next frame: vsync pacing at the display's rate.
                    if (Native.DwmFlush() != 0) Thread.Sleep(4);
                    // Windows hands out posted messages (these frames) before mouse and keyboard
                    // input. A frame that takes longer than the display's had the next one waiting
                    // the moment it ended, so input never got a turn: a drag's button release
                    // stayed in the queue, and the drag, and the animation with it, never ended.
                    // So the next is asked for only once the last has been drawn for a moment (and
                    // then at once: waiting for the display again would halve the rate).
                    while (Interlocked.CompareExchange(ref frameQueued, 0, 0) == 1) if (!frameEnded.WaitOne(500)) break;
                    while (Stopwatch.GetTimestamp() - Interlocked.Read(ref frameDone) < Stopwatch.Frequency * 7 / 10000) Thread.SpinWait(50);
                    if (Interlocked.Exchange(ref frameQueued, 1) == 0)
                    {
                        try { BeginInvoke(frameAction); }
                        catch { return; }
                    }
                }
            }
        }

        void Frame()
        {
            try { DrawFrame(); }
            finally
            {
                Interlocked.Exchange(ref frameDone, Stopwatch.GetTimestamp());
                Interlocked.Exchange(ref frameQueued, 0);
                frameEnded.Set();
            }
        }

        readonly AutoResetEvent frameEnded = new AutoResetEvent(false);

        void DrawFrame()
        {
            long began = Stopwatch.GetTimestamp();
            CatchUpTimers();
            Took("(timers)", began);
            long step = Stopwatch.GetTimestamp();
            if (liveFrames) StepMedia();
            if (stepping) StepOthers();
            Took("(media)", step);
            if (!animating)
            {
                if (!redraw && !liveFrames) return;
                redraw = false;
                RenderNow();
                if (Program.Debug) FrameTiming(began, !liveFrames);
                return;
            }
            redraw = false;

            double now = Now;
            double dt = Math.Min(now - lastTick, 1 / 30.0);
            lastTick = now;

            // Opening springs with a small bounce; closing settles without one.
            double response = target > 0.5 ? 0.26 : 0.22;
            double damping = target > 0.5 ? 0.78 : 1.0;
            double k = Math.Pow(2 * Math.PI / response, 2);
            double c = 4 * Math.PI * damping / response;
            const int steps = 8;
            double h = dt / steps;
            // Width follows the shown items with a critically damped spring.
            const double widthResponse = 0.3;
            double kw = Math.Pow(2 * Math.PI / widthResponse, 2);
            double cw = 4 * Math.PI / widthResponse;
            // The detail drops open with a slight give and folds back without one.
            const double detailResponse = 0.34;
            double kd = Math.Pow(2 * Math.PI / detailResponse, 2);
            double cd = 4 * Math.PI * (dTarget > 0.5 ? 0.84 : 1.0) / detailResponse;
            // Width only animates while the notch is open. Nearly closed, nothing shows it, so it
            // jumps straight to its target (otherwise opening into an activity first swings out
            // toward the old width, then back); closing, it holds, so the shape shrinks as it was.
            // (Closing, wait until it's all but gone: snapping at 2% open still twitches a pixel.)
            bool nearlyClosed = target > 0.5 ? p < 0.02 : p < 0.0005;
            if (nearlyClosed)
            {
                notchW = notchWTarget;
                wv = 0;
            }
            bool animateWidth = target > 0.5 && !nearlyClosed;
            for (int i = 0; i < steps; i++)
            {
                double a = -k * (p - target) - c * v;
                v += a * h;
                p += v * h;
                if (animateWidth)
                {
                    double aw = -kw * (notchW - notchWTarget) - cw * wv;
                    wv += (float)(aw * h);
                    notchW += (float)(wv * h);
                }
                double ad = -kd * (dp - dTarget) - cd * dv;
                dv += ad * h;
                dp += dv * h;
            }
            bool detailSettled = Math.Abs(dp - dTarget) < 0.0005 && Math.Abs(dv) < 0.005;
            if (detailSettled)
            {
                dp = dTarget;
                dv = 0;
            }
            bool widthSettled = Math.Abs(notchW - notchWTarget) < 0.05f && Math.Abs(wv) < 0.5f;
            if (widthSettled)
            {
                notchW = notchWTarget;
                wv = 0;
            }
            UpdateLayout();
            bool layoutSettled = StepLayout(dt) & StepRows(dt, nearlyClosed);
            bool activitySettled = StepActivity(dt);
            bool expandSettled = StepExpand(dt);
            bool peekSettled = StepPeek(dt);
            bool growSettled = StepTimerGrow(dt) & StepMixer(dt) & StepAgents(dt);
            if (!growSettled && pageLayer != null) pageLayer.Dirty = true;
            bool settled = widthSettled && layoutSettled && detailSettled && activitySettled && expandSettled && peekSettled && growSettled && !dragging
                && Math.Abs(p - target) < 0.0004 && Math.Abs(v) < 0.004;
            if (settled)
            {
                p = target;
                v = 0;
                SizeCanvas(true); // shrink back once nothing wide is on screen
            }

            if (Program.Debug && Program.ActivityTest != null)
                Program.Log(string.Format(English, "frame p={0:F3} width={1:F1} target={2:F1} mix={3:F2} shape={4:F1}",
                    p, notchW, notchWTarget, activityMix, Lerp(BumpW, notchW, (float)p)));

            long before = Stopwatch.GetTimestamp();
            RenderNow();
            renderTime += (Stopwatch.GetTimestamp() - before) / (double)Stopwatch.Frequency;
            animFrames++;
            if (Program.Debug) FrameTiming(began, settled);

            if (settled)
            {
                animating = false;
                double span = Now - animStart;
                Program.Log(string.Format(English, "anim to {0}: {1} frames in {2:F3}s = {3:F0} fps, render {4:F2} ms/frame",
                    target > 0.5 ? "notch" : "bump", animFrames, span, animFrames / Math.Max(span, 1e-6), renderTime * 1000 / Math.Max(animFrames, 1)));
            }
        }

        long lastFrameAt;
        double timingSince = -1, slowestFrame, longestGap, frameTime;
        int timedFrames, lateFrames;

        /// --debug: how evenly the frames come, a line for each second or animation: how long the
        /// slowest took, the longest wait between two, and how many the display went without.
        void FrameTiming(long began, bool last)
        {
            double ms = 1000.0 / Stopwatch.Frequency;
            long now = Stopwatch.GetTimestamp();
            double took = (now - began) * ms, gap = lastFrameAt == 0 ? 0 : (now - lastFrameAt) * ms;
            lastFrameAt = last ? 0 : now;
            if (timingSince < 0) timingSince = Now;
            timedFrames++;
            frameTime += took;
            slowestFrame = Math.Max(slowestFrame, took);
            longestGap = Math.Max(longestGap, gap);
            if (gap > 25) Program.Log(string.Format(English, "gap: {0:F1} ms", gap));
            if (gap > 1500.0 / 165) lateFrames++;
            if (took > 6) Program.Log(string.Format(English, "slow frame: {0:F1} ms{1}", took, frameParts));
            frameParts.Clear();
            if (!last && Now - timingSince < 1) return;
            Program.Log(string.Format(English, "smooth: {0} {1} frames, {2:F2} ms each, slowest {3:F1}, longest gap {4:F1}, late {5}, gc {6}",
                dTarget > 0.5 ? detailPage.ToString() : "header", timedFrames, frameTime / timedFrames, slowestFrame, longestGap, lateFrames, GC.CollectionCount(0) + "/" + GC.CollectionCount(1) + "/" + GC.CollectionCount(2)) + TookText(timedFrames));
            timingSince = -1;
            slowestFrame = longestGap = frameTime = 0;
            timedFrames = lateFrames = 0;
        }

        readonly System.Collections.Generic.SortedDictionary<string, long> took = new System.Collections.Generic.SortedDictionary<string, long>();

        /// --debug: time spent on a part of the frames, for the lines above.
        void Took(string part, long since)
        {
            if (!Program.Debug) return;
            double ms = (Stopwatch.GetTimestamp() - since) * 1000.0 / Stopwatch.Frequency;
            if (ms > 1) frameParts.Append(string.Format(English, ", {0} {1:F1}", part, ms));
            long before;
            took.TryGetValue(part, out before);
            took[part] = before + Stopwatch.GetTimestamp() - since;
        }

        readonly StringBuilder frameParts = new StringBuilder(); // this frame's, over 1 ms

        string TookText(int count)
        {
            var text = new StringBuilder();
            foreach (var pair in took) text.Append(string.Format(English, ", {0} {1:F2}", pair.Key, pair.Value * 1000.0 / Stopwatch.Frequency / count));
            took.Clear();
            return text.ToString();
        }

        void StartDemo()
        {
            var demo = new System.Windows.Forms.Timer();
            var startMode = mode;
            int flips = 0;
            demo.Interval = 1300;
            demo.Tick += delegate
            {
                flips++;
                if (flips > 6)
                {
                    demo.Stop();
                    SetMode(startMode, false);
                    Evaluate();
                    return;
                }
                SetMode(target > 0.5 ? NotchMode.AlwaysBump : NotchMode.AlwaysNotch, false);
                Evaluate();
            };
            demo.Start();
        }

        // MARK: Is anything under the notch?

        static readonly string[] ShellClasses =
        {
            "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
            "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland",
            "Windows.UI.Core.CoreWindow",
        };

        readonly StringBuilder className = new StringBuilder(256);
        readonly uint myPid = (uint)Process.GetCurrentProcess().Id;
        IntPtr coveringHwnd;

        static Rectangle FrameBounds(IntPtr hwnd)
        {
            Native.RECT r;
            if (Native.DwmGetWindowAttribute(hwnd, 9, out r, Marshal.SizeOf(typeof(Native.RECT))) != 0)
                Native.GetWindowRect(hwnd, out r);
            return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        }

        bool Intersects(IntPtr hwnd)
        {
            return Native.IsWindowVisible(hwnd) && !Native.IsIconic(hwnd) && FrameBounds(hwnd).IntersectsWith(notchRect);
        }

        bool IsCovered()
        {
            if (Program.Script != null) return false; // a made-up desktop: nothing covers it
            Rectangle area = notchRect;
            bool found = false;
            IntPtr self = Handle;
            coveringHwnd = IntPtr.Zero;

            Native.EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
            {
                if (hwnd == self || !Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd)) return true;

                int ex = Native.GetWindowLong(hwnd, -20);
                if ((ex & 0x80) != 0 && (ex & 0x40000) == 0) return true;   // tool window, not an app window
                if ((ex & 0x20) != 0 && (ex & 0x80000) != 0) return true;   // click-through overlay

                var rect = FrameBounds(hwnd);
                if (rect.Width < 8 || rect.Height < 8 || !rect.IntersectsWith(area)) return true;

                int cloaked;
                if (Native.DwmGetWindowAttribute(hwnd, 14, out cloaked, 4) == 0 && cloaked != 0) return true;

                uint pid;
                Native.GetWindowThreadProcessId(hwnd, out pid);
                if (pid == myPid) return true;

                className.Length = 0;
                Native.GetClassName(hwnd, className, className.Capacity);
                if (Array.IndexOf(ShellClasses, className.ToString()) >= 0) return true;

                found = true;
                coveringHwnd = hwnd;
                if (Program.Debug)
                {
                    var title = new StringBuilder(256);
                    Native.GetWindowText(hwnd, title, title.Capacity);
                    coveredBy = "\"" + title + "\" [" + className + "] " + rect;
                }
                return false;
            }, IntPtr.Zero);
            return found;
        }

        // MARK: Metrics

        void SampleMetrics()
        {
            long idle, kernel, user;
            if (Native.GetSystemTimes(out idle, out kernel, out user))
            {
                if (lastKernel != 0)
                {
                    long total = (kernel - lastKernel) + (user - lastUser);
                    long busy = total - (idle - lastIdle);
                    if (total > 0) cpu = Clamp01(busy / (double)total);
                    // Playing a script: this computer's is mostly the recording.
                    if (Program.Script != null) cpu = 0.24 + 0.09 * Math.Sin(Environment.TickCount / 3100.0) + 0.05 * Math.Sin(Environment.TickCount / 1300.0);
                }
                lastIdle = idle;
                lastKernel = kernel;
                lastUser = user;
            }

            var status = new Native.MEMORYSTATUSEX();
            status.dwLength = (uint)Marshal.SizeOf(typeof(Native.MEMORYSTATUSEX));
            if (Native.GlobalMemoryStatusEx(ref status))
            {
                mem = status.dwMemoryLoad / 100.0;
                memTotal = status.ullTotalPhys;
                memUsed = status.ullTotalPhys - status.ullAvailPhys;
                if (Program.Script != null)
                {
                    // Playing a script: a made-up 32 GB that's a little over a third in use.
                    memTotal = 32UL << 30;
                    mem = 0.38 + 0.015 * Math.Sin(Environment.TickCount / 9000.0);
                    memUsed = (ulong)(mem * memTotal);
                }
            }

            Native.SYSTEM_POWER_STATUS power;
            if (Native.GetSystemPowerStatus(out power) && (power.BatteryFlag & 128) == 0 && power.BatteryLifePercent <= 100)
            {
                battery = power.BatteryLifePercent;
                charging = power.ACLineStatus == 1;
            }
            else
            {
                battery = -1;
            }

            if (Shows(Item.Network)) SampleNetwork();
        }

        /// Bytes in and out across the physical adapters (Wi-Fi, Ethernet), so virtual
        /// switches, VPN tunnels and loopback don't double-count traffic.
        void SampleNetwork()
        {
            long rx = 0, tx = 0;
            try
            {
                foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (adapter.OperationalStatus != OperationalStatus.Up) continue;
                    var type = adapter.NetworkInterfaceType;
                    if (type != NetworkInterfaceType.Ethernet && type != NetworkInterfaceType.Wireless80211
                        && type != NetworkInterfaceType.GigabitEthernet) continue;
                    string name = (adapter.Description + " " + adapter.Name).ToLowerInvariant();
                    if (name.Contains("virtual") || name.Contains("hyper-v") || name.Contains("vethernet")
                        || name.Contains("vmware") || name.Contains("vpn") || name.Contains("tap-")
                        || name.Contains("bluetooth") || name.Contains("loopback")) continue;
                    var stats = adapter.GetIPv4Statistics();
                    rx += stats.BytesReceived;
                    tx += stats.BytesSent;
                }
            }
            catch { return; }

            double now = Now;
            if (lastNetTime > 0 && now > lastNetTime)
            {
                netDown = Math.Max(0, (rx - lastRx) / (now - lastNetTime));
                netUp = Math.Max(0, (tx - lastTx) / (now - lastNetTime));
            }
            else
            {
                netDown = netUp = 0;
            }
            lastRx = rx;
            lastTx = tx;
            lastNetTime = now;
        }

        // MARK: Drawing

        void RenderNow()
        {
            if (!IsHandleCreated || gfx == null) return;
            redrewOne = partsLeft = false;
            var g = gfx;
            float s = scale;
            float q = (float)p, dq = (float)dp;
            // Bump → notch by q; the detail adds width, height and rounder corners by dq.
            float w = (Lerp(BumpW, notchW, q) + (detailWTarget - headerWTarget) * dq) * s;
            float h = (Math.Max(2f, Lerp(BumpH, OpenH, q)) + DetailHeight * dq) * s;
            float rt = Math.Max(0.5f, Lerp(BumpTop, NotchTop, q)) * s;
            rt = Math.Min(rt, h / 2f);
            float rb = Math.Max(0f, Math.Min((Lerp(BumpBottom, NotchBottom, q) + (DetailBottom - NotchBottom) * dq) * s, h - rt));
            float x0 = (canvasW - w) / 2f;
            shapeNow = new RectangleF(x0 + rt, 0, w - 2 * rt, h);
            shapeRbNow = rb;

            long t0 = Stopwatch.GetTimestamp();
            long t1, t2;
            float irt, irb;
            island = IslandRect(x0, w, h, rt, rb, out irt, out irb);
            islandRt = irt;
            islandRb = irb;
            using (var path = NotchPath(x0, w, h, rt, rb))
            using (var islandPath = island.IsEmpty ? null : NotchPath(island.X, island.Width, island.Height, irt, irb))
            {
                if (islandPath != null)
                {
                    using (var move = new Matrix()) { move.Translate(0, island.Y); islandPath.Transform(move); }
                    path.AddPath(islandPath, false);
                    path.FillMode = FillMode.Winding; // the overlap where they join is filled too
                }
                float shadow = Clamp01((q - 0.4f) / 0.6f) * (covered ? 0.6f : 1f);
                var background = NotchBackground();
                var islandBackground = IslandBackground();
                // The shape and its shadow are only redrawn when they change: while just the
                // content moves (a scrolling title, level bars), the last frame's are still there,
                // since content is only ever copied inside the shape.
                string shapeKey = string.Format(English, "{0} {1} {2} {3} {4} {5} {6} {7} {8} {9}", w, h, rt, rb, shadow, background.ToArgb(), surfaceVersion, island, islandBackground.ToArgb(),
                    q < 0.3f ? BumpDotsKey() : "");
                if (shapeKey != lastShapeKey)
                {
                    lastShapeKey = shapeKey;
                    g.Flush(FlushIntention.Sync);
                    ClearSurface();
                    if (shadow > 0)
                    {
                        DrawShadow(x0, w, 0, h, rt, rb, shadow);
                        if (!island.IsEmpty) DrawShadow(island.X, island.Width, island.Y, island.Height, irt, irb, shadow);
                    }
                    using (var fill = new SolidBrush(background)) g.FillPath(fill, path);
                    if (islandPath != null && islandBackground != background)
                        using (var fill = new SolidBrush(islandBackground)) g.FillPath(fill, islandPath);
                    DrawBumpDots(g, x0, w, h, q);
                    g.Flush(FlushIntention.Sync);
                }
                t1 = Stopwatch.GetTimestamp();

                // The content is laid out at the open size and revealed by the growing shape,
                // so it can fade in early: an empty black shape halfway open looked unfinished.
                float content = Smooth(Clamp01((q - 0.3f) / 0.5f));
                if (content > 0) DrawContent(x0, w, h, rt, rb, content, dq);
                t2 = Stopwatch.GetTimestamp();
            }
            Took("shape", Stopwatch.GetTimestamp() - (t1 - t0));
            long pushing = Stopwatch.GetTimestamp();
            Push();
            Took("push", pushing);
            if (partsLeft) RedrawSoon();
            long t3 = Stopwatch.GetTimestamp();
            if (Program.Debug)
            {
                RenderTiming(t1 - t0, t2 - t1, t3 - t2);
                if (Program.Script == null) DumpLayout();
            }
        }

        RectangleF shapeNow; // this frame's shape between its top corners, in canvas pixels
        float shapeRbNow;    // and its bottom corners' radius
        RectangleF island; // this frame's island (see Activities.cs), empty when there's none
        float islandRt, islandRb;

        /// The activity in the island below the notch, drawn at its full size (the copy clips it
        /// to the island's shape while that grows), fading in once it's mostly out.
        void DrawIsland(float alpha)
        {
            if (island.IsEmpty) return;
            float s = scale;
            var background = IslandBackground();
            if (background.ToArgb() != Color.Black.ToArgb())
                using (var fill = new SolidBrush(background)) cg.FillRectangle(fill, island);
            float a = alpha * Clamp01((islandMix - 0.55f) / 0.45f);
            var shown = activity ?? fadingActivity;
            if (a <= 0.01f || shown == null) return;
            float cx = island.X + island.Width / 2, full = shown.Width * s;
            int left = (int)Math.Ceiling(cx - full / 2 + (NotchTop + NotchBottom) * s);
            int right = (int)Math.Floor(cx + full / 2 - (NotchTop + NotchBottom) * s);
            int top = (int)Math.Round(island.Y);
            rowOffset = top;
            cg.TranslateTransform(0, top);
            DrawActivity(left, right, (int)Math.Round(IslandH * s), a);
            cg.TranslateTransform(0, -top);
            rowOffset = 0;
        }

        long[] renderTicks = new long[3];
        int renderCount;
        string lastShapeKey;
        int surfaceVersion; // bumped when the drawing surface is recreated

        /// --debug: where render time goes, averaged over 100 renders.
        void RenderTiming(long shape, long content, long push)
        {
            renderTicks[0] += shape; renderTicks[1] += content; renderTicks[2] += push;
            if (++renderCount < 100) return;
            double ms = 1000.0 / Stopwatch.Frequency / renderCount;
            Program.Log(string.Format(English, "render: shape {0:F2} ms, content {1:F2} ms, push {2:F2} ms (canvas {3}x{4})",
                renderTicks[0] * ms, renderTicks[1] * ms, renderTicks[2] * ms, canvasW, canvasH));
            renderTicks = new long[3];
            renderCount = 0;
        }

        /// The notch outline: concave fillets flare into the screen's top edge, then the sides
        /// drop straight down into rounded bottom corners. Starts above y = 0 so the top edge
        /// is solid rather than anti-aliased.
        static GraphicsPath NotchPath(float x, float w, float h, float rt, float rb)
        {
            float l = x, r = x + w;
            var path = new GraphicsPath();
            path.AddLine(l, -2, l, 0);
            AddQuad(path, l, 0, l + rt, 0, l + rt, rt);
            path.AddLine(l + rt, rt, l + rt, h - rb);
            AddQuad(path, l + rt, h - rb, l + rt, h, l + rt + rb, h);
            path.AddLine(l + rt + rb, h, r - rt - rb, h);
            AddQuad(path, r - rt - rb, h, r - rt, h, r - rt, h - rb);
            path.AddLine(r - rt, h - rb, r - rt, rt);
            AddQuad(path, r - rt, rt, r - rt, 0, r, 0);
            path.AddLine(r, 0, r, -2);
            path.CloseFigure();
            return path;
        }

        static void AddQuad(GraphicsPath path, float x0, float y0, float cx, float cy, float x1, float y1)
        {
            path.AddBezier(x0, y0,
                x0 + 2f / 3f * (cx - x0), y0 + 2f / 3f * (cy - y0),
                x1 + 2f / 3f * (cx - x1), y1 + 2f / 3f * (cy - y1),
                x1, y1);
        }

        // Meters in the open notch, in DIPs.
        const float MeterW = 44f, MeterH = 3f;

        // Layout, in DIPs: padding at each end, gap between groups, room around the clock,
        // gap between values inside a group.
        const float WingPad = 16f, ItemGap = 21f, ClockGap = 21f, ValueGap = 9f;
        /// Room at each end for the pin (right) and the shelf's tray (left).
        float PinSlot { get { return 18f; } }

        static readonly Group[] GroupOrder =
            { Group.Timer, Group.Agent, Group.Cpu, Group.Ram, Group.Gpu, Group.Disk, Group.Codex, Group.Claude, Group.Gemini, Group.Fps, Group.Media, Group.Network, Group.Date, Group.Battery, Group.Privacy };

        static Item ItemsOf(Group group)
        {
            switch (group)
            {
                case Group.Cpu: return Item.Cpu | Item.CpuTemp | Item.CpuClock | Item.CpuPower;
                case Group.Ram: return Item.Ram;
                case Group.Gpu: return Item.Gpu | Item.GpuTemp | Item.GpuClock | Item.GpuPower | Item.GpuFan;
                case Group.Fps: return Item.Fps | Item.FpsLow;
                case Group.Network: return Item.Network;
                case Group.Disk: return Item.Disk;
                case Group.Codex: return Item.CodexWeek;
                case Group.Claude: return Item.ClaudeWeek;
                case Group.Gemini: return Item.GeminiWeek;
                case Group.Timer: return Item.None; // not a choice: shown while a timer runs
                case Group.Agent: return Item.None; // while Claude Code or Codex works
                case Group.Privacy: return Item.None; // while the camera, microphone or location is in use
                case Group.Date: return Item.Date;
                case Group.Media: return Item.Media;
                default: return Item.Battery;
            }
        }

        internal bool Shows(Item item) { return (shown & item) != 0; }

        bool Shows(Group group)
        {
            if (group == Group.Timer) return TimerBusy;
            if (group == Group.Agent) return AgentsBusy;
            if (group == Group.Privacy) return SensorsInUse().Count > 0;
            if (group == Group.Date && Shows(Item.Clock)) return false; // part of the clock (see ClockText)
            return Shows(ItemsOf(group)) && (group != Group.Battery || battery >= 0);
        }

        // The clock and the date, both shown, are one mark at the notch's center, as on a watch
        // face: the time large, and beside it the weekday over the date in small capitals, the
        // two lines together as tall as the digits. Only without the clock is the date a group.

        const float DateLine = 5.3f; // from the middle to the middle of either small line
        static readonly Color WeekdayColor = Color.FromArgb(255, 105, 97); // a calendar's red

        int DateStackWidth() { return Math.Max(Measure("WED", fontStack), Measure("NOV 30", fontStack)); }

        int ClockWidth()
        {
            int time = Measure("00:00", fontClock);
            if (!Shows(Item.Date)) return time;
            return time + (int)Math.Round(7 * scale) + DateStackWidth();
        }

        void DrawClock(int center, int bottom, float alpha)
        {
            var now = Program.Now;
            string time = now.ToString("HH:mm", English);
            if (!Shows(Item.Date)) { PutText(time, fontClock, 255, alpha, center, bottom, 0, true); return; }
            string day = now.ToString("ddd", English).ToUpperInvariant(), date = now.ToString("MMM d", English).ToUpperInvariant();
            float s = scale, middle = bottom / 2f + 0.5f * s; // where the digits' middle is
            int width = ClockWidth(), left = center - width / 2, edge = left + DateStackWidth();
            SmallLine(day, fontStack, WeekdayColor, alpha, edge, middle - DateLine * s, 1);
            SmallLine(date, fontStack, Color.FromArgb(190, 190, 190), alpha, edge, middle + DateLine * s, 1);
            PutText(time, fontClock, 255, alpha, left + width - Measure("00:00", fontClock), bottom, -1, true);
        }

        /// One line of text around a height of its own.
        void SmallLine(string text, IntPtr font, Color color, float alpha, int x, float middle, int align)
        {
            int half = (int)Math.Round(12 * scale), y = (int)Math.Round(middle);
            PutText(text, font, color, alpha, x, y + half, align, true, y - half);
        }

        // MARK: Arrangement
        //
        // Groups sit in one row with the clock fixed at the center. Until the user drags one,
        // the split around the clock is automatic (balanced). After that, `order` lists every
        // group plus the clock's place (ClockSlot), hidden groups included, so a group that's
        // switched off and on again comes back where it was.

        const int ClockSlot = -1;
        System.Collections.Generic.List<int> order;      // null: automatic
        System.Collections.Generic.List<int> dragOrder;  // while dragging: order with the dragged group at its drop spot

        // Each group's left edge relative to the notch's center, in pixels: where it's drawn
        // (groupX) and where it's heading (groupTarget).
        readonly System.Collections.Generic.Dictionary<Group, float> groupX = new System.Collections.Generic.Dictionary<Group, float>();
        readonly System.Collections.Generic.Dictionary<Group, float> groupTarget = new System.Collections.Generic.Dictionary<Group, float>();
        readonly System.Collections.Generic.Dictionary<Group, int> groupW = new System.Collections.Generic.Dictionary<Group, int>();

        // Long-press drag.
        const double LongPress = 0.35;   // seconds held before a group lifts
        const float PillPadX = 8f, PillPadY = 5f; // the lifted group's grey pill, in DIPs
        const int PressSlop = 6;         // pixels the pointer may wander before that
        bool pressing, dragging;
        Point pressPoint, lastPointer;
        double pressTime;
        Group pressGroup, dragGroup;
        float grabOffset, dragX, lift;

        /// Groups left and right of the clock (without the clock, all in `left`).
        void Arrange(out System.Collections.Generic.List<Group> left, out System.Collections.Generic.List<Group> right)
        {
            left = new System.Collections.Generic.List<Group>();
            right = new System.Collections.Generic.List<Group>();
            var source = dragging ? dragOrder : order;
            if (source == null)
            {
                AutoSplit(left, right);
                return;
            }
            bool afterClock = false;
            foreach (int slot in source)
            {
                if (slot == ClockSlot) { afterClock = true; continue; }
                var g = (Group)slot;
                if (!Shows(g)) continue;
                (afterClock && Shows(Item.Clock) ? right : left).Add(g);
            }
        }

        /// The automatic arrangement: GroupOrder, split around the clock where the wider side is
        /// as narrow as possible.
        void AutoSplit(System.Collections.Generic.List<Group> left, System.Collections.Generic.List<Group> right)
        {
            var groups = new System.Collections.Generic.List<Group>();
            foreach (var g in GroupOrder) if (Shows(g)) groups.Add(g);
            int n = groups.Count, best = n;
            if (Shows(Item.Clock))
            {
                int bestWidth = int.MaxValue;
                for (int k = 0; k <= n; k++)
                {
                    int widest = Math.Max(RowWidth(groups.GetRange(0, k)), RowWidth(groups.GetRange(k, n - k)));
                    if (widest < bestWidth) { bestWidth = widest; best = k; }
                }
            }
            left.AddRange(groups.GetRange(0, best));
            right.AddRange(groups.GetRange(best, n - best));
        }

        int GroupWidth(Group g) { return DrawGroup(g, 0, 40, 1, false); }

        /// Widths come from measure-only passes over fixed-width slots, so they don't change as
        /// values do.
        int RowWidth(System.Collections.Generic.List<Group> row)
        {
            int gap = (int)Math.Round(ItemGap * scale), total = 0;
            for (int i = 0; i < row.Count; i++) total += GroupWidth(row[i]) + (i > 0 ? gap : 0);
            return total;
        }

        System.Collections.Generic.List<Group> TakeLowerRow(System.Collections.Generic.List<Group> left, System.Collections.Generic.List<Group> right)
        {
            var bottom = new System.Collections.Generic.List<Group>();
            if (TwoRows)
                foreach (var wing in new[] { left, right })
                {
                    bottom.AddRange(wing.FindAll(lowerRow.Contains));
                    wing.RemoveAll(lowerRow.Contains);
                }
            return bottom;
        }
        /// Pixels the open notch needs for what's shown. With the clock, it sits dead center with
        /// room for the wider side on both sides; without it, one centered row.
        float ContentWidth()
        {
            float s = scale;
            System.Collections.Generic.List<Group> left, right;
            Arrange(out left, out right);
            var bottom = TakeLowerRow(left, right);
            int leftW = RowWidth(left), rightW = RowWidth(right);
            float content = Shows(Item.Clock)
                ? leftW + rightW + Math.Min(Math.Abs(rightW - leftW), MostSlack * s) + ClockWidth() + 2 * ClockGap * s
                : leftW;
            // PinSlot: room for the pin at the right edge (and as much on the left, to stay centered).
            return 2 * (NotchTop + WingPad + PinSlot) * s + Math.Max(content, RowWidth(bottom));
        }

        /// The clock is at the notch's center, unless one side is wider than the other by more
        /// than this: then it gives way toward the narrow side, rather than leave a stretch of
        /// empty black there.
        const float MostSlack = 48f;
        float clockTarget, clockX = float.NaN; // from the notch's center, in pixels; NaN: goes there at once

        /// Where each shown group belongs for the target width: the left side from the left
        /// edge, the right side up to the right edge (or one row centered without the clock).
        void UpdateLayout()
        {
            float s = scale;
            int gap = (int)Math.Round(ItemGap * s);
            System.Collections.Generic.List<Group> left, right;
            Arrange(out left, out right);
            groupTarget.Clear();
            groupW.Clear();

            float clockSpace = ClockWidth() / 2f + ClockGap * s;
            var bottom = TakeLowerRow(left, right);
            int over = Shows(Item.Clock) ? RowWidth(right) - RowWidth(left) : 0;
            clockTarget = -Math.Sign(over) * Math.Max(0, Math.Abs(over) - MostSlack * s) / 2;
            if (float.IsNaN(clockX)) clockX = clockTarget;
            foreach (var wing in new[] { left, right, bottom })
            {
                int width = RowWidth(wing);
                float x = wing == bottom || !Shows(Item.Clock) ? -width / 2f : clockTarget + (wing == left ? -clockSpace - width : clockSpace);
                foreach (var g in wing)
                {
                    groupTarget[g] = x;
                    groupW[g] = GroupWidth(g);
                    x += groupW[g] + gap;
                }
            }
            // New groups appear in place; gone ones are forgotten.
            foreach (var pair in groupTarget)
                if (!groupX.ContainsKey(pair.Key)) groupX[pair.Key] = pair.Value;
            var gone = new System.Collections.Generic.List<Group>();
            foreach (var g in groupX.Keys) if (!groupTarget.ContainsKey(g)) gone.Add(g);
            foreach (var g in gone) groupX.Remove(g);
        }

        /// Eases every group toward its slot, and the lifted look in or out. Returns true when
        /// nothing is moving.
        bool StepLayout(double dt)
        {
            float k = (float)(1 - Math.Exp(-dt / 0.07));
            bool settled = true;
            foreach (var g in new System.Collections.Generic.List<Group>(groupTarget.Keys))
            {
                float x = groupX[g], t = groupTarget[g];
                x += (t - x) * k;
                if (Math.Abs(t - x) < 0.4f) x = t; else settled = false;
                groupX[g] = x;
            }
            clockX += (clockTarget - clockX) * k;
            if (Math.Abs(clockTarget - clockX) < 0.4f) clockX = clockTarget; else settled = false;
            float liftTarget = dragging ? 1 : 0;
            lift += (liftTarget - lift) * (float)(1 - Math.Exp(-dt / 0.05));
            if (Math.Abs(liftTarget - lift) < 0.01f) lift = liftTarget; else settled = false;
            return settled;
        }

        /// Eases the second row in or out. True when it's there.
        bool StepRows(double dt, bool nearlyClosed)
        {
            int rows = Rows;
            rowsOut += (rows - rowsOut) * (float)(1 - Math.Exp(-dt / 0.07));
            if (nearlyClosed || Math.Abs(rows - rowsOut) < 0.004f) rowsOut = rows;
            return rowsOut == rows;
        }

        int DrawRow(System.Collections.Generic.List<Group> groups, int x, int bottom, float alpha)
        {
            int gap = (int)Math.Round(ItemGap * scale);
            foreach (var g in groups) x = DrawGroup(g, x, bottom, alpha, true) + gap;
            return x;
        }

        /// Draws the notch's contents into the opaque buffer (the header row, and the detail's
        /// cards below it while open), then copies what lies inside the solid notch into the
        /// window surface.
        void DrawContent(float x0, float w, float h, float rt, float rb, float alpha, float dq)
        {
            float s = scale;
            int left = (int)Math.Ceiling(x0 + rt + rb);
            int right = (int)Math.Floor(x0 + w - rt - rb);
            int bottom = (int)Math.Floor(Math.Min(h, RowHeight * s)); // the header row
            if (right - left < 4 || bottom < 4) return;

            cg.Clear(NotchBackground());
            headerHits.Clear(); // the Media item records its buttons as it draws
            UpdateLayout();
            int center = (int)Math.Round(canvasW / 2f);

            // The cards (or the music view) fade in as the detail opens, and out as it closes,
            // revealed and covered by the shape.
            visualizerDrawn = false;
            long part = Stopwatch.GetTimestamp();
            DrawPage(alpha * Smooth(Clamp01((dq - 0.12f) / 0.6f)));
            if (!island.IsEmpty)
            {
                // The page ends where the shape does; what hangs below it is the island's.
                using (var under = new SolidBrush(IslandBackground())) cg.FillRectangle(under, island.X, h, island.Width, island.Bottom - h);
            }
            Took("page", part);
            part = Stopwatch.GetTimestamp();

            // The usual header and a live activity take turns: the outgoing one fades out over the
            // first half of the switch, the incoming one fades in over the second half, and only
            // once the shape is near its new width. Fading both at once while the width moved
            // drew one over the other (a volume bar across the header's text).
            // (Only while an activity comes or goes: otherwise the header is laid out at its
            // target and the reshaping notch just reveals more or less of it.)
            bool switching = activityMix > 0.001f || fadingActivity != null;
            float settled = switching ? Clamp01(1 - Math.Abs(notchW - notchWTarget) / 24f) : 1f;
            bool towardActivity = ActivityVisible;
            float header = alpha * Clamp01(1 - 2 * activityMix) * (towardActivity ? 1 : settled);
            float activityAlpha = alpha * Clamp01(2 * activityMix - 1) * (towardActivity ? settled : 1);
            if (header > 0.01f)
            {
                DrawHeader(center, bottom, header);
                // At the open shape's ends (like the groups, laid out open and revealed by the
                // shape), not the moving edge: shrinking, they slid over the outer groups.
                float openW = (notchW + (detailWTarget - headerWTarget) * (float)dp) * s, openX = (canvasW - openW) / 2f;
                DrawPin(openX + openW, bottom, header);
                DrawShelfButton(openX, bottom, header);
            }
            else pinRect = shelfButton = Rectangle.Empty;
            // The activity keeps its own width's layout while the shape morphs around it (laid out
            // against the shape, a fading volume bar stretched across the widening notch).
            var drawnActivity = activity ?? fadingActivity;
            if (drawnActivity != null && activityAlpha > 0)
            {
                float inner = drawnActivity.Width * s / 2 - (NotchTop + NotchBottom) * s;
                DrawActivity(Math.Max(left, (int)Math.Ceiling(center - inner)), Math.Min(right, (int)Math.Floor(center + inner)), bottom, activityAlpha);
            }
            DrawIsland(alpha);

            if (lift > 0 && groupW.ContainsKey(dragGroup))
            {
                SetRowOffset(dragGroup);
                // The lifted group: on a grey pill, following the pointer.
                int gx = center + (int)Math.Round(dragging ? dragX : groupX[dragGroup]);
                // The notch can shrink as the drop changes rows, while the item is still lifted.
                int minX = left + 1;
                int maxX = Math.Max(minX, right - groupW[dragGroup] - 1);
                gx = Math.Max(minX, Math.Min(gx, maxX));
                inkRight = int.MinValue;
                DrawGroup(dragGroup, gx, bottom, alpha, false); // where its last character ends
                float pillLeft = Math.Max(gx - PillPadX * s, left + 1);
                float pillRight = Math.Min(inkRight + PillPadX * s, right - 1);
                var pill = new RectangleF(pillLeft, PillPadY * s, pillRight - pillLeft, bottom - 2 * PillPadY * s);
                // (Music and running tasks have a capsule of their own, which lights up instead.)
                if (pill.Width > 0 && pill.Height > 0 && dragGroup != Group.Media && dragGroup != Group.Agent)
                    using (var brush = new SolidBrush(Gray((int)(46 * lift), alpha)))
                    using (var path = RoundRect(pill, pill.Height / 2))
                        cg.FillPath(brush, path);
                DrawGroup(dragGroup, gx, bottom, alpha, true);
                ClearRowOffset();
            }

            // Copy into the window surface with full alpha (it's solid black notch underneath),
            // row by row between the straight sides, narrowing through the bottom corners.
            Took("header", part);
            part = Stopwatch.GetTimestamp();
            cg.Flush(FlushIntention.Sync);
            Native.GdiFlush();
            CopyContent(x0, w, 0, h, rt, rb);
            if (!island.IsEmpty) CopyContent(island.X, island.Width, island.Y, island.Height, islandRt, islandRb);
            Took("copy", part);
        }

        void SetRowOffset(Group group)
        {
            if (!TwoRows || !lowerRow.Contains(group)) return;
            rowOffset = (int)Math.Round(RowHeight * scale);
            cg.TranslateTransform(0, rowOffset);
        }

        void ClearRowOffset()
        {
            if (rowOffset == 0) return;
            cg.TranslateTransform(0, -rowOffset);
            rowOffset = 0;
        }

        // MARK: Dragging

        /// The group under a point in window coordinates (with half a gap of slack either side).
        bool HitGroup(Point point, out Group hit)
        {
            hit = Group.Cpu;
            if (point.Y < 0 || point.Y > NotchH * scale) return false;
            float rel = point.X - canvasW / 2f, slack = ItemGap * scale / 2;
            foreach (var pair in groupX)
            {
                if ((TwoRows && lowerRow.Contains(pair.Key)) != (point.Y >= RowHeight * scale)) continue;
                int w;
                if (!groupW.TryGetValue(pair.Key, out w)) continue;
                if (rel >= pair.Value - slack && rel <= pair.Value + w + slack) { hit = pair.Key; return true; }
            }
            return false;
        }

        void OnPress(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (OnBarPress(e.Location)) return;
            if (OnDialPress(e.Location)) return;
            // The expanded view keeps its draggable header above the interactive cards.
            bool detailOpen = dTarget > 0.5 && dp > 0.9;
            if (detailOpen && e.Y > NotchH * scale)
            {
                if (!OnDetailPress(e.Location) && detailPage == DetailPage.Charts && !musicExpanded) OnCardPress(e.Location);
                return;
            }
            if (OnActivityPress(e.Location)) return; // a screenshot to drag out, the volume
            if (target < 0.5 || p < 0.9 || activityMix > 0.05) return;
            if (OnHeaderPress(e.Location)) return; // the Media item's buttons, the pin (also while the detail moves)
            if (!detailOpen && (dTarget > 0.5 || dp > 0.05)) return;
            Group g;
            if (!HitGroup(e.Location, out g)) return;
            pressing = true;
            pressPoint = lastPointer = e.Location;
            pressTime = Now;
            pressGroup = g;
            grabOffset = e.X - canvasW / 2f - groupX[g];
            Program.Log("drag: pressed " + g + " at " + e.Location);
        }

        void OnPointerMove(MouseEventArgs e)
        {
            lastPointer = e.Location;
            if (pressing && !dragging
                && (Math.Abs(e.X - pressPoint.X) > PressSlop || Math.Abs(e.Y - pressPoint.Y) > PressSlop))
            {
                pressing = false; // moved before the long press: not a drag
                Program.Log("drag: press cancelled, pointer moved to " + e.Location);
            }
            if (dragging) MoveDrag(e.X);
            if (seeking) MoveSeek(e.X);
            if (volumeDragging) MoveVolume(e.X);
            if (barDragging) MoveBar(e.X);
            if (dialDragging) MoveDial(e.Location);
            OnCardPointerMove(e.Location);
            OnShelfPointerMove(e.Location);
            OnShotPointerMove(e.Location);
            if (mixerDragging >= 0) MoveMixer(e.X);
        }

        void OnRelease(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (seeking) EndSeek();
            if (volumeDragging) EndVolume();
            if (barDragging) EndBar();
            if (dialDragging) EndDial();
            OnCardRelease();
            OnShelfRelease();
            OnShotRelease();
            if (mixerDragging >= 0) EndMixer();
            // A short click (no long press, no drag) on the Media item opens the music view.
            bool click = pressing && !dragging;
            pressing = false;
            if (dragging) EndDrag();
            else if (click && pressGroup == Group.Media)
            {
                if (MusicFull) CloseMusic();
                else OpenMusic(false);
            }
            else if (click && pressGroup == Group.Agent)
            {
                // The page with each session (the group itself can be long-pressed and moved).
                if (AgentsOpen) CloseAgents();
                else OpenAgents(true);
                StartAnimation();
            }
            else if (click && pressGroup == Group.Timer)
            {
                if (TimerOpen) CloseTimer();
                else OpenTimer(true);
                StartAnimation();
            }
        }

        void BeginDrag()
        {
            pressing = false;
            dragging = true;
            dragGroup = pressGroup;
            if (order == null) order = CurrentOrder();
            dragOrder = new System.Collections.Generic.List<int>(order);
            dragX = groupX[dragGroup];
            Capture = true;
            MoveDrag(lastPointer.X);
            Program.Log("drag: lifted " + dragGroup);
        }

        /// Follows the pointer and works out where the group would drop: before the first other
        /// shown item (the clock counts too) whose middle is right of the group's.
        void MoveDrag(int pointerX)
        {
            float s = scale;
            float half = notchW * s / 2;
            int w = groupW.ContainsKey(dragGroup) ? groupW[dragGroup] : GroupWidth(dragGroup);
            // The group may go as far as its pill still fits inside the drawable area (which
            // ends where the notch's bottom corners start to round).
            float reach = (NotchTop + NotchBottom + PillPadX) * s + 1;
            float leftLimit = -half + reach;
            float rightLimit = Math.Max(leftLimit, half - reach - w);
            float requestedX = pointerX - canvasW / 2f - grabOffset;
            dragX = Clamp(requestedX, leftLimit, rightLimit);
            float middle = requestedX + w / 2f;
            // A wide item can reach the edge before its center crosses a narrow neighbor.
            if (rightLimit > leftLimit)
            {
                if (requestedX <= leftLimit) middle = float.NegativeInfinity;
                if (requestedX >= rightLimit) middle = float.PositiveInfinity;
            }

            bool toLower = TwoRows && lastPointer.Y >= RowHeight * scale;
            bool rowChanged = TwoRows && toLower != lowerRow.Contains(dragGroup);
            if (rowChanged)
            {
                if (toLower) lowerRow.Add(dragGroup);
                else lowerRow.Remove(dragGroup);
            }
            var seq = new System.Collections.Generic.List<int>(order);
            seq.Remove((int)dragGroup);
            int insertAt = seq.Count;
            for (int i = 0; i < seq.Count; i++)
            {
                float c;
                if (seq[i] == ClockSlot)
                {
                    if (!Shows(Item.Clock) || toLower) continue;
                    c = clockTarget;
                }
                else
                {
                    var g = (Group)seq[i];
                    float gx;
                    if (!Shows(g) || !groupX.TryGetValue(g, out gx)) continue;
                    if (TwoRows && lowerRow.Contains(g) != (lastPointer.Y >= RowHeight * scale)) continue;
                    c = gx + groupW[g] / 2f;
                }
                if (c > middle) { insertAt = i; break; }
            }
            seq.Insert(insertAt, (int)dragGroup);

            if (rowChanged || !SameOrder(seq, dragOrder))
            {
                dragOrder = seq;
                UpdateTargetWidth(); // the sides may rebalance
            }
            StartAnimation();
        }

        void EndDrag()
        {
            dragging = false;
            Capture = false;
            order = dragOrder;
            dragOrder = null;
            groupX[dragGroup] = dragX; // glide from where it was dropped into its slot
            Settings.Set("lowerRow", string.Join(",", lowerRow));
            Settings.Set("order", SerializeOrder(order));
            Program.Log("drag: dropped " + dragGroup + ", order " + SerializeOrder(order));
            UpdateTargetWidth();
            StartAnimation();
        }

        /// The arrangement on screen as an explicit order: left side, clock, right side, then
        /// any hidden groups (in their default order).
        System.Collections.Generic.List<int> CurrentOrder()
        {
            System.Collections.Generic.List<Group> left, right;
            Arrange(out left, out right);
            var result = new System.Collections.Generic.List<int>();
            foreach (var g in left) result.Add((int)g);
            result.Add(ClockSlot);
            foreach (var g in right) result.Add((int)g);
            foreach (var g in GroupOrder) if (!result.Contains((int)g)) result.Add((int)g);
            return result;
        }

        internal void SetMeterStyle(MeterStyle style)
        {
            meterStyle = style;
            Settings.Set("meter", style.ToString());
            UpdateTargetWidth(); // rings are narrower than bars
            StartAnimation();
        }

        internal void ResetArrangement()
        {
            order = null;
            Settings.Set("order", "");
            UpdateTargetWidth();
            StartAnimation();
        }

        static bool SameOrder(System.Collections.Generic.List<int> a, System.Collections.Generic.List<int> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (a[i] != b[i]) return false;
            return true;
        }

        static string SerializeOrder(System.Collections.Generic.List<int> slots)
        {
            var names = new System.Collections.Generic.List<string>();
            foreach (int slot in slots) names.Add(slot == ClockSlot ? "Clock" : ((Group)slot).ToString());
            return string.Join(",", names.ToArray());
        }

        /// "Cpu,Ram,Clock,Gpu,..." from settings.ini; groups it doesn't mention go at the end.
        static System.Collections.Generic.List<int> ParseOrder(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var result = new System.Collections.Generic.List<int>();
            foreach (var part in text.Split(','))
            {
                string name = part.Trim();
                Group g;
                if (name == "Clock") { if (!result.Contains(ClockSlot)) result.Add(ClockSlot); }
                else if (Enum.TryParse(name, out g) && !result.Contains((int)g)) result.Add((int)g);
            }
            if (!result.Contains(ClockSlot)) result.Insert(result.Count / 2, ClockSlot);
            if (!result.Contains((int)Group.Timer)) result.Insert(0, (int)Group.Timer);
            if (!result.Contains((int)Group.Agent)) result.Insert(result.IndexOf((int)Group.Timer) + 1, (int)Group.Agent);
            // A group it doesn't mention (one added since) goes right after the one it follows
            // by default, so it turns up beside its neighbours rather than at the far end.
            for (int i = 0; i < GroupOrder.Length; i++)
            {
                if (result.Contains((int)GroupOrder[i])) continue;
                int at = result.Count;
                for (int j = i - 1; j >= 0; j--)
                {
                    int before = result.IndexOf((int)GroupOrder[j]);
                    if (before >= 0) { at = before + 1; break; }
                }
                result.Insert(at, (int)GroupOrder[i]);
            }
            return result;
        }

        /// One group, left to right from x: a grey label, then each shown value in a fixed-width
        /// slot (usage gets a thin meter first). Returns where it ends. With draw false it only
        /// measures, and the result is the same.
        int DrawGroup(Group group, int x, int bottom, float alpha, bool draw)
        {
            float s = scale;
            bool first = true;
            switch (group)
            {
                case Group.Cpu:
                    x = Head("CPU", x, bottom, alpha, draw);
                    if (Shows(Item.Cpu)) { x = Next(x, ref first); x = Meter(x, bottom, cpu, alpha, draw); x = Slot(Percent(cpu), "88%", x, bottom, alpha, draw); }
                    if (Shows(Item.CpuTemp)) { x = Next(x, ref first); x = Slot(Celsius(sensors.CpuTemp), "88\u00B0C", x, bottom, alpha, draw); }
                    if (Shows(Item.CpuClock)) { x = Next(x, ref first); x = Slot(Gigahertz(sensors.CpuClockMHz), "8.88 GHz", x, bottom, alpha, draw); }
                    if (Shows(Item.CpuPower)) { x = Next(x, ref first); x = Slot(Watts(sensors.CpuPowerW), "88 W", x, bottom, alpha, draw); }
                    return x;

                case Group.Ram:
                    x = Head("RAM", x, bottom, alpha, draw);
                    x = Meter(x, bottom, mem, alpha, draw);
                    return Slot(Percent(mem), "88%", x, bottom, alpha, draw);

                case Group.Timer:
                    return DrawTimerGroup(x, bottom, alpha, draw);

                case Group.Agent:
                    return DrawAgentGroup(x, bottom, alpha, draw);

                case Group.Privacy:
                    return DrawPrivacyGroup(x, bottom, alpha, draw);

                case Group.Disk:
                    x = Head("DISK", x, bottom, alpha, draw);
                    x = Meter(x, bottom, Nan0(sensors.DiskActive), alpha, draw);
                    return Slot(Percent(sensors.DiskActive), "88%", x, bottom, alpha, draw);

                case Group.Codex:
                case Group.Claude:
                case Group.Gemini:
                {
                    // This week's share of the limit, as a meter (a ring, by default) and a percent.
                    float week = group == Group.Codex ? AgentUsage.CodexWeek : group == Group.Claude ? AgentUsage.ClaudeWeek : AgentUsage.GeminiWeek;
                    // Each in its own color (the ones its running tasks have), to tell the three
                    // apart from each other and from the computer's readings.
                    Color own = group == Group.Codex ? CodexColor : group == Group.Claude ? ClaudeColor : GeminiColor;
                    x = PutText(group == Group.Codex ? "CODEX" : group == Group.Claude ? "CLAUDE" : "GEMINI", fontLabel, Dim(own, 0.88f), alpha, x, bottom, -1, draw) + (int)Math.Round(8 * s);
                    x = Meter(x, bottom, Nan0(week), alpha, draw, own, group == Group.Gemini ? GeminiEnd : own);
                    return Slot(Percent(week), "88%", x, bottom, alpha, draw);
                }

                case Group.Gpu:
                    x = Head("GPU", x, bottom, alpha, draw);
                    if (Shows(Item.Gpu)) { x = Next(x, ref first); x = Meter(x, bottom, Nan0(sensors.GpuUsage), alpha, draw); x = Slot(Percent(sensors.GpuUsage), "88%", x, bottom, alpha, draw); }
                    if (Shows(Item.GpuTemp)) { x = Next(x, ref first); x = Slot(Celsius(sensors.GpuTemp), "88\u00B0C", x, bottom, alpha, draw); }
                    if (Shows(Item.GpuClock)) { x = Next(x, ref first); x = Slot(Megahertz(sensors.GpuClockMHz), "8888 MHz", x, bottom, alpha, draw); }
                    if (Shows(Item.GpuPower)) { x = Next(x, ref first); x = Slot(Watts(sensors.GpuPowerW), "88 W", x, bottom, alpha, draw); }
                    if (Shows(Item.GpuFan))
                    {
                        x = Next(x, ref first);
                        x = PutText("fan", fontLabel, 158, alpha, x, bottom, -1, draw) + (int)Math.Round(4 * s);
                        x = Slot(Percent(sensors.GpuFan), "88%", x, bottom, alpha, draw);
                    }
                    return x;

                case Group.Fps:
                    x = Head("FPS", x, bottom, alpha, draw);
                    if (Shows(Item.Fps)) { x = Next(x, ref first); x = Slot(Whole(fps), "888", x, bottom, alpha, draw); }
                    if (Shows(Item.FpsLow))
                    {
                        x = Next(x, ref first);
                        x = PutText("1% low", fontLabel, 158, alpha, x, bottom, -1, draw) + (int)Math.Round(4 * s);
                        x = Slot(Whole(fpsLow), "888", x, bottom, alpha, draw);
                    }
                    return x;

                case Group.Network:
                {
                    int between = (int)Math.Round(10 * s);
                    x = Slot(Rate(netDown), "888 KB/s", x, bottom, alpha, draw, prefix: "↓") + between;
                    return Slot(Rate(netUp), "888 KB/s", x, bottom, alpha, draw, prefix: "↑");
                }

                case Group.Date:
                    // Set just like the clock it stands in for. Measured with a long sample so the
                    // width doesn't change from day to day.
                    return Slot(Program.Now.ToString("ddd MMM d", English), "Wed Nov 30", x, bottom, alpha, draw, fontTime);

                case Group.Media:
                    return DrawMediaGroup(x, bottom, alpha, draw);

                default:
                    return Battery(x, bottom, alpha, draw);
            }
        }

        // MARK: Capsules
        // What's playing and who's at work aren't readings: each sits on a capsule, black tinted
        // with its own color (the cover's, the agent's), so it stands apart from the row of
        // numbers and still belongs to the notch.

        const float CapsulePad = 9f, CapsuleInset = 3.5f;

        /// A capsule's fill: near black, with this much of the color in it; lifted, brighter.
        Color CapsuleColor(Group group, Color tint, float amount)
        {
            float up = group == dragGroup ? lift : 0, k = amount + 0.10f * up;
            int ground = (int)(26 + 14 * up);
            return Color.FromArgb(255, (int)(ground + (tint.R - ground) * k), (int)(ground + (tint.G - ground) * k), (int)(ground + (tint.B - ground) * k));
        }

        void DrawCapsule(int left, int right, int bottom, Color fill, float alpha)
        {
            float inset = CapsuleInset * scale;
            var rect = new RectangleF(left, inset, right - left, bottom - 2 * inset);
            if (rect.Width < 2 || rect.Height < 2) return;
            using (var brush = new SolidBrush(Dim(fill, alpha)))
            using (var path = RoundRect(rect, rect.Height / 2)) cg.FillPath(brush, path);
        }

        int Head(string label, int x, int bottom, float alpha, bool draw)
        {
            return PutText(label, fontLabel, 158, alpha, x, bottom, -1, draw) + (int)Math.Round(8 * scale);
        }

        int Next(int x, ref bool first)
        {
            if (!first) x += (int)Math.Round(ValueGap * scale);
            first = false;
            return x;
        }

        /// Text right after x (after prefix, a grey mark such as a network arrow), in a slot as
        /// wide as sample, a typical value ("88%"), so the layout doesn't shift as digits
        /// change; a rare wider value runs a little into the gap after it. Returns the slot's end.
        int Slot(string text, string sample, int x, int bottom, float alpha, bool draw,
            IntPtr font = default(IntPtr), int brightness = 255, string prefix = null)
        {
            if (font == IntPtr.Zero) font = fontValue;
            if (prefix != null) x = PutText(prefix, fontLabel, 158, alpha, x, bottom, -1, draw) + (int)Math.Round(3 * scale);
            PutText(text, font, brightness, alpha, x, bottom, -1, draw);
            return x + Measure(sample, font);
        }

        /// How meters look: thin bars, or rings (the first version's look).
        internal enum MeterStyle { Bar, Ring }
        MeterStyle meterStyle = MeterStyle.Bar;

        /// A usage meter, then a little room for the value after it.
        /// With a color of its own (from one to the other, across it), a meter keeps that until
        /// it's nearly full, then turns red like the rest.
        int Meter(int x, int bottom, double value, float alpha, bool draw, Color own = default(Color), Color ownEnd = default(Color))
        {
            float s = scale;
            bool colored = !own.IsEmpty;
            Color from = colored && value < 0.9 ? own : LevelColor(value), to = colored && value < 0.9 ? ownEnd : from;
            if (meterStyle == MeterStyle.Ring)
            {
                int d = (int)Math.Round(15 * s);
                if (draw)
                {
                    float stroke = 2.2f * s;
                    var ring = new RectangleF(x + stroke / 2, (bottom - d) / 2f + stroke / 2, d - stroke, d - stroke);
                    using (var track = new Pen(colored ? Dim(own, 0.3f * alpha) : Gray(44, alpha), stroke))
                        cg.DrawEllipse(track, ring);
                    if (value > 0.005)
                    {
                        using (var brush = new LinearGradientBrush(new RectangleF(x - 1, (bottom - d) / 2f - 1, d + 2, d + 2), Dim(to, alpha), Dim(from, alpha), LinearGradientMode.Vertical))
                        using (var pen = new Pen(brush, stroke))
                        {
                            pen.StartCap = LineCap.Round;
                            pen.EndCap = LineCap.Round;
                            cg.DrawArc(pen, ring, -90, (float)(360 * Math.Min(value, 1)));
                        }
                    }
                }
                Ink(x + d);
                return x + d + (int)Math.Round(7 * s);
            }

            int mw = (int)Math.Round(MeterW * s);
            Ink(x + mw);
            if (draw)
            {
                int mh = Math.Max(2, (int)Math.Round(MeterH * s));
                int my = (bottom - mh) / 2;
                float radius = mh / 2f;
                using (var track = new SolidBrush(colored ? Dim(own, 0.3f * alpha) : Gray(52, alpha)))
                using (var path = RoundRect(new RectangleF(x, my, mw, mh), radius))
                    cg.FillPath(track, path);
                float fill = (float)(mw * Math.Max(0, Math.Min(1, value)));
                if (fill >= 1)
                {
                    using (var brush = new LinearGradientBrush(new RectangleF(x - 1, my, mw + 2, mh), Dim(from, alpha), Dim(to, alpha), LinearGradientMode.Horizontal))
                    using (var path = RoundRect(new RectangleF(x, my, Math.Max(fill, mh), mh), radius))
                        cg.FillPath(brush, path);
                }
            }
            return x + mw + (int)Math.Round(8 * s);
        }

        /// Battery: a 1-pixel outline with a nub, filled to the charge, then the percentage.
        int Battery(int x, int bottom, float alpha, bool draw)
        {
            float s = scale;
            int bw = (int)Math.Round(22 * s), bh = (int)Math.Round(11 * s);
            int nubW = Math.Max(2, (int)Math.Round(1.6 * s)), nubH = (int)Math.Round(bh * 0.4);
            int bx = x, by = (bottom - bh) / 2;
            if (draw)
            {
                using (var pen = new Pen(Gray(150, alpha), 1f))
                using (var body = RoundRect(new RectangleF(bx + 0.5f, by + 0.5f, bw - 1, bh - 1), 2.5f * s))
                    cg.DrawPath(pen, body);
                using (var nub = new SolidBrush(Gray(150, alpha)))
                    cg.FillRectangle(nub, bx + bw + 1, by + (bh - nubH) / 2, nubW, nubH);

                Color level = charging ? Color.FromArgb(48, 209, 88) : battery <= 20 ? Color.FromArgb(255, 69, 58) : Color.FromArgb(235, 235, 235);
                int inset = 2;
                int fw = Math.Max(1, (int)Math.Round((bw - 2 * inset) * battery / 100.0));
                using (var brush = new SolidBrush(Dim(level, alpha)))
                using (var bar = RoundRect(new RectangleF(bx + inset, by + inset, fw, bh - 2 * inset), 1.2f * s))
                    cg.FillPath(brush, bar);
            }
            x = bx + bw + 1 + nubW + (int)Math.Round(7 * s);
            return Slot(battery.ToString(English) + "%", "100%", x, bottom, alpha, draw);
        }

        // Value formatting; NaN (not available) shows as a dash.
        const string Dash = "—";
        static double Nan0(float value) { return float.IsNaN(value) ? 0 : value; }
        static string Percent(double fraction) { return double.IsNaN(fraction) ? Dash : Math.Round(fraction * 100).ToString(English) + "%"; }
        static string Celsius(float value) { return float.IsNaN(value) ? Dash : Math.Round(value).ToString(English) + "°C"; }
        static string Gigahertz(float mhz) { return float.IsNaN(mhz) ? Dash : (mhz / 1000).ToString("0.00", English) + " GHz"; }
        static string Megahertz(float mhz) { return float.IsNaN(mhz) ? Dash : Math.Round(mhz).ToString(English) + " MHz"; }
        static string Watts(float value) { return float.IsNaN(value) ? Dash : (value < 10 ? value.ToString("0.0", English) : Math.Round(value).ToString(English)) + " W"; }
        static string Whole(float value) { return float.IsNaN(value) ? Dash : Math.Round(value).ToString(English); }

        static string Rate(double bytesPerSecond)
        {
            double kb = bytesPerSecond / 1024;
            if (kb < 1) return "0 KB/s";
            if (kb < 1000) return kb.ToString("0", English) + " KB/s";
            double mb = kb / 1024;
            if (mb < 10) return mb.ToString("0.0", English) + " MB/s";
            if (mb < 1000) return mb.ToString("0", English) + " MB/s";
            return (mb / 1024).ToString("0.0", English) + " GB/s";
        }

        /// Draws text with GDI ClearType, vertically centered in [0, bottom); with draw false it
        /// only measures. align: -1 starts at x, 0 centers on x, 1 ends at x. Returns the end
        /// (or the start, if right-aligned).
        int PutText(string text, IntPtr font, int brightness, float alpha, int x, int bottom, int align, bool draw, int top = 0)
        {
            return PutText(text, font, Color.FromArgb(brightness, brightness, brightness), alpha, x, bottom, align, draw, top);
        }

        int PutText(string text, IntPtr font, Color color, float alpha, int x, int bottom, int align, bool draw, int top = 0)
        {
            int width = Measure(text, font);
            int start = align < 0 ? x : align > 0 ? x - width : x - width / 2;
            Ink(start + width);
            if (draw)
            {
                cg.Flush(FlushIntention.Sync);
                IntPtr old = Native.SelectObject(contentDc, font);
                Color c = Dim(color, alpha);
                Native.SetTextColor(contentDc, c.R | c.G << 8 | c.B << 16);
                var rect = new Native.RECT { Left = start, Top = top + rowOffset, Right = start + width + 2, Bottom = bottom + rowOffset };
                Native.DrawText(contentDc, text, -1, ref rect, 0x20 | 0x4 | 0x800 | 0x100); // SINGLELINE | VCENTER | NOPREFIX | NOCLIP
                Native.SelectObject(contentDc, old);
                Native.GdiFlush();
            }
            return align > 0 ? start : start + width;
        }

        /// The right edge of what was actually drawn (or would be), as opposed to the end of
        /// the slots: the lifted group's pill fits this, so its padding is even on both sides.
        int inkRight = int.MinValue;
        void Ink(int right) { if (right > inkRight) inkRight = right; }

        /// Text widths, cached: layout measures the same strings (slot samples, labels) every
        /// frame. Cleared when the fonts change, or if it grows large (changing values).
        readonly System.Collections.Generic.Dictionary<string, int> measured = new System.Collections.Generic.Dictionary<string, int>();

        int Measure(string text, IntPtr font)
        {
            string key = font.ToInt64().ToString() + "\u0001" + text;
            int width;
            if (measured.TryGetValue(key, out width)) return width;
            IntPtr old = Native.SelectObject(measureDc, font);
            Native.SIZE size;
            Native.GetTextExtentPoint32(measureDc, text, text.Length, out size);
            Native.SelectObject(measureDc, old);
            if (measured.Count > 4000) measured.Clear();
            measured[key] = size.CX;
            return size.CX;
        }

        static Color Gray(int value, float alpha)
        {
            int c = (int)(value * alpha);
            return Color.FromArgb(255, c, c, c);
        }

        /// Fading on a black background is just darkening.
        static Color Dim(Color color, float alpha)
        {
            return Color.FromArgb(255, (int)(color.R * alpha), (int)(color.G * alpha), (int)(color.B * alpha));
        }

        static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        /// Rings and bars alike: white, amber from 75%, red from 90%. Color only says something
        /// when it's rare (a row of always-yellow meters at an everyday 65% was just noise).
        static Color LevelColor(double value)
        {
            if (value >= 0.9) return Color.FromArgb(255, 69, 58);
            if (value >= 0.75) return Color.FromArgb(255, 176, 46);
            return Color.FromArgb(232, 232, 232);
        }

        void Push()
        {
            var size = new Native.SIZE(viewW, viewH);
            var src = new Native.POINT(viewX, 0);
            var dst = new Native.POINT(origin.X + viewX, origin.Y);
            var blend = new Native.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = WindowAlpha, AlphaFormat = 1 };
            Native.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
            if (Program.RecordDir != null) CaptureFrame();
            if (Program.ScriptOut != null && scriptFilm) ScriptFrame();
        }

        // MARK: Menu

        bool menuButtonDown;

        /// From Poll. The notch never takes focus (WS_EX_NOACTIVATE), so Windows doesn't tell
        /// its menu about clicks elsewhere, and with the notch held open they pass through it
        /// once Ctrl is let go: the menu would stay up. So a click anywhere outside the menu
        /// (and its submenus), or Esc, closes it here.
        void WatchMenu()
        {
            // A button going down (a click lasts longer than a poll); the one that opened the
            // menu is already up by then, so it doesn't count.
            bool down = false;
            foreach (int button in new[] { 0x01, 0x02, 0x04 }) // VK_LBUTTON, VK_RBUTTON, VK_MBUTTON
                if ((Native.GetAsyncKeyState(button) & 0x8000) != 0) down = true;
            bool fresh = down && !menuButtonDown;
            menuButtonDown = down;
            if (!menu.Visible) return;
            if ((Native.GetAsyncKeyState(0x1B) & 0x8000) != 0) { menu.Close(ToolStripDropDownCloseReason.Keyboard); return; }
            if (fresh && !InMenu(menu, Cursor.Position)) menu.Close(ToolStripDropDownCloseReason.AppClicked);
        }

        static bool InMenu(ToolStripDropDown dropDown, Point point)
        {
            if (!dropDown.Visible) return false;
            if (dropDown.Bounds.Contains(point)) return true;
            foreach (ToolStripItem item in dropDown.Items)
            {
                var sub = item as ToolStripDropDownItem;
                if (sub != null && sub.HasDropDownItems && InMenu(sub.DropDown, point)) return true;
            }
            return false;
        }

        void BuildMenu()
        {
            bumpItem = new ToolStripMenuItem("Default: opens when you point at it", null, delegate { SetMode(NotchMode.AlwaysBump, true); Evaluate(); });
            notchItem = new ToolStripMenuItem("Always open", null, delegate { SetMode(NotchMode.AlwaysNotch, true); Evaluate(); });
            chartsItem = new ToolStripMenuItem("Always open with charts", null, delegate { SetMode(NotchMode.AlwaysDetail, true); Evaluate(); });
            musicModeItem = new ToolStripMenuItem("Always open with music", null, delegate { SetMode(NotchMode.AlwaysMusic, true); Evaluate(); });
            autoItem = new ToolStripMenuItem("Auto: notch on the desktop, bump over windows", null, delegate { SetMode(NotchMode.Auto, true); Evaluate(); });
            menu.Items.Add(bumpItem);
            menu.Items.Add(notchItem);
            menu.Items.Add(chartsItem);
            menu.Items.Add(musicModeItem);
            menu.Items.Add(autoItem);
            menu.Items.Add(new ToolStripSeparator());
            showMenu = SubMenu("Show");

            var cpuMenu = SubMenu("CPU");
            AddShowItem(cpuMenu, Item.Cpu, "Usage");
            AddShowItem(cpuMenu, Item.CpuTemp, "Temperature");
            AddShowItem(cpuMenu, Item.CpuClock, "Clock speed");
            AddShowItem(cpuMenu, Item.CpuPower, "Power");
            showMenu.DropDownItems.Add(cpuMenu);

            var gpuMenu = SubMenu("GPU");
            AddShowItem(gpuMenu, Item.Gpu, "Usage");
            AddShowItem(gpuMenu, Item.GpuTemp, "Temperature");
            AddShowItem(gpuMenu, Item.GpuClock, "Clock speed");
            AddShowItem(gpuMenu, Item.GpuPower, "Power");
            AddShowItem(gpuMenu, Item.GpuFan, "Fan speed");
            showMenu.DropDownItems.Add(gpuMenu);

            var fpsMenu = SubMenu("FPS");
            AddShowItem(fpsMenu, Item.Fps, "Frame rate");
            AddShowItem(fpsMenu, Item.FpsLow, "1% low");
            showMenu.DropDownItems.Add(fpsMenu);

            showMenu.DropDownItems.Add(new ToolStripSeparator());
            AddShowItem(showMenu, Item.Media, "Now playing");
            AddShowItem(showMenu, Item.Ram, "RAM");
            AddShowItem(showMenu, Item.Network, "Network speed");
            AddShowItem(showMenu, Item.Disk, "Disk activity");
            var weekMenu = SubMenu("Weekly usage");
            AddShowItem(weekMenu, Item.CodexWeek, "Codex");
            AddShowItem(weekMenu, Item.ClaudeWeek, "Claude Code");
            AddShowItem(weekMenu, Item.GeminiWeek, "Gemini (Antigravity)");
            showMenu.DropDownItems.Add(weekMenu);
            AddShowItem(showMenu, Item.Clock, "Clock");
            AddShowItem(showMenu, Item.Date, "Date");
            AddShowItem(showMenu, Item.Battery, "Battery");
            // Claude Code and Codex at work, and their popups when they finish or need you:
            // where either is installed, ticked here like the GPU's items (off at first).
            if (AgentsInstalled)
            {
                var agentsItem = new ToolStripMenuItem("Claude Code and Codex");
                agentsItem.Click += delegate { SetLive(LiveKind.Agents, !LiveOn(LiveKind.Agents)); agentsItem.Checked = LiveOn(LiveKind.Agents); };
                showMenu.DropDownOpening += delegate { agentsItem.Checked = LiveOn(LiveKind.Agents); };
                showMenu.DropDownItems.Add(agentsItem);
            }
            showMenu.DropDownItems.Add(new ToolStripSeparator());
            var meters = SubMenu("Meters");
            var barItem = new ToolStripMenuItem("Bar");
            var ringItem = new ToolStripMenuItem("Ring");
            // The list stays open after a click (SubMenu), so the tick moves right away.
            Action tickMeters = () =>
            {
                barItem.Checked = meterStyle == MeterStyle.Bar;
                ringItem.Checked = meterStyle == MeterStyle.Ring;
            };
            barItem.Click += delegate { SetMeterStyle(MeterStyle.Bar); tickMeters(); };
            ringItem.Click += delegate { SetMeterStyle(MeterStyle.Ring); tickMeters(); };
            meters.DropDownOpening += delegate { tickMeters(); };
            meters.DropDownItems.Add(barItem);
            meters.DropDownItems.Add(ringItem);
            showMenu.DropDownItems.Add(meters);
            var visMenu = SubMenu("Visualizer");
            Action tickVisualizer = () =>
            {
                foreach (ToolStripMenuItem item in visMenu.DropDownItems) item.Checked = item.Text == VisualizerName(visualizer);
            };
            foreach (VisualizerStyle style in Enum.GetValues(typeof(VisualizerStyle)))
            {
                var chosen = style;
                var item = new ToolStripMenuItem(VisualizerName(style));
                item.Click += delegate { SetVisualizer(chosen); tickVisualizer(); };
                visMenu.DropDownItems.Add(item);
            }
            visMenu.DropDownOpening += delegate { tickVisualizer(); };
            showMenu.DropDownItems.Add(visMenu);
            var reset = new ToolStripMenuItem("Reset arrangement", null, delegate { ResetArrangement(); });
            showMenu.DropDownOpening += delegate { reset.Enabled = order != null; };
            showMenu.DropDownItems.Add(reset);
            showMenu.DropDownItems.Add(new ToolStripMenuItem("Tip: long-press a group to move it") { Enabled = false });
            menu.Items.Add(showMenu);
            displayMenu = new ToolStripMenuItem("Display");
            menu.Items.Add(displayMenu);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Timer\u2026", null, delegate { BeginInvoke((Action)(() => OpenTimer(true))); }));
            menu.Items.Add(new ToolStripMenuItem("Volume mixer\u2026", null, delegate { BeginInvoke((Action)(() => OpenMixer(true))); }));
            var autostartItem = new ToolStripMenuItem("Launch at login", null, delegate { SetAutostart(!Autostart.IsOn); });
            menu.Opening += delegate { autostartItem.Checked = Autostart.IsOn; };
            menu.Items.Add(autostartItem);
            menu.Items.Add(new ToolStripMenuItem("Settings\u2026", null, delegate
            {
                // Let the context menu finish closing before activating the settings window.
                BeginInvoke((Action)(() => OpenSettings(null)));
            }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Quit WinNotch", null, delegate { Application.Exit(); }));
            RefreshDisplayMenu();
            SetMode(Program.StartMode ?? SavedMode(), false);
        }

        /// A submenu that stays open while items in it are ticked, so several can be changed in
        /// one go.
        static ToolStripMenuItem SubMenu(string label)
        {
            var item = new ToolStripMenuItem(label);
            item.DropDown.Closing += delegate(object s, ToolStripDropDownClosingEventArgs e)
            {
                if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) e.Cancel = true;
            };
            return item;
        }

        /// A tickable item, refreshed each time its list opens (the settings window can change
        /// things too). Items this PC can't show are greyed out with the reason, except that a
        /// ticked one can still be unticked.
        void AddShowItem(ToolStripMenuItem parent, Item item, string label)
        {
            var entry = new ToolStripMenuItem(label);
            entry.Click += delegate
            {
                ToggleItem(item);
                entry.Checked = Shows(item);
            };
            parent.DropDownOpening += delegate
            {
                string reason = Unavailable(item);
                entry.Checked = Shows(item);
                entry.Enabled = reason == null || Shows(item);
                entry.ToolTipText = reason;
                entry.Text = reason == null ? label : label + "  (" + reason + ")";
            };
            parent.DropDownItems.Add(entry);
        }

        /// Why this PC can't show an item, or null if it can (as far as is known yet).
        internal string Unavailable(Item item)
        {
            string noGpu = sensors.GpuMissing ? "No NVIDIA GPU found" : null;
            switch (item)
            {
                case Item.CpuTemp: return sensors.CpuTempMissing ? "No temperature sensor found" : null;
                case Item.CpuClock: return sensors.CpuClockMissing ? "Not available on this PC" : null;
                case Item.CpuPower: return sensors.CpuPowerMissing ? "No CPU power meter found" : null;
                case Item.Gpu:
                case Item.GpuTemp:
                case Item.GpuClock:
                case Item.GpuPower: return noGpu;
                case Item.GpuFan: return noGpu ?? (sensors.GpuFanMissing ? "This GPU doesn't report a fan speed" : null);
                case Item.Fps:
                case Item.FpsLow: return frames.Error;
                case Item.Battery: return battery < 0 ? "No battery found" : null;
                case Item.Disk: return sensors.DiskMissing ? "Disk counters not available" : null;
                case Item.CodexWeek: return AgentUsage.CodexInstalled || Program.Script != null ? null : "Codex not found";
                case Item.GeminiWeek: return AgentUsage.AntigravityInstalled || Program.Script != null ? null : "Antigravity not found";
                case Item.ClaudeWeek:
                    if (Program.Script != null) return null;
                    if (!AgentHook.ClaudeInstalled) return "Claude Code not found";
                    // Asked in the background through claude.exe; without it, only a status line hears.
                    if (AgentUsage.ClaudeExe != null) return null;
                    return AgentHook.StatusLineOwner() == AgentHook.StatusLine.Other ? "Claude Code already has a status line" : null;
                default: return null;
            }
        }
        /// The mode the user last picked; the bump until they pick something.
        static NotchMode SavedMode()
        {
            NotchMode saved;
            return Enum.TryParse(Settings.Get("mode"), out saved) ? saved : NotchMode.AlwaysBump;
        }

        /// One entry per connected display, numbered like Windows Settings ("\\.\DISPLAY2" → 2).
        void RefreshDisplayMenu()
        {
            displayMenu.DropDownItems.Clear();
            var screens = Screen.AllScreens;
            Array.Sort(screens, (a, b) => DisplayNumber(a).CompareTo(DisplayNumber(b)));
            string current = TargetScreen().DeviceName;
            foreach (var sc in screens)
            {
                string name = sc.DeviceName;
                string text = "Display " + DisplayNumber(sc) + "   " + sc.Bounds.Width + " × " + sc.Bounds.Height + (sc.Primary ? "   (primary)" : "");
                var item = new ToolStripMenuItem(text, null, delegate { MoveToDisplay(name, true); });
                item.Checked = name == current;
                displayMenu.DropDownItems.Add(item);
            }
            displayMenu.Enabled = screens.Length > 1;
        }

        internal static int DisplayNumber(Screen screen)
        {
            string digits = "";
            foreach (char ch in screen.DeviceName)
                if (char.IsDigit(ch)) digits += ch;
            int number;
            return int.TryParse(digits, out number) ? number : 0;
        }

        /// Saves the notch as drawn (shadow included, nothing behind it) and exits.
        void SaveSnapshot(string path)
        {
            RenderAll();
            float s = scale;
            int w = (int)Math.Ceiling((notchW + (detailWTarget - headerWTarget) * (float)dp) * s);
            int h = (int)Math.Ceiling((OpenH + DetailHeight * (float)dp) * s + (island.IsEmpty ? 0 : island.Height));
            int pad = (int)(ShadowPad * s);
            var area = Rectangle.Intersect(new Rectangle((canvasW - w) / 2 - pad, 0, w + 2 * pad, h + pad),
                new Rectangle(0, 0, canvasW, canvasH));
            using (var image = surface.Clone(area, PixelFormat.Format32bppArgb))
                image.Save(path, ImageFormat.Png);
            Program.Log("snapshot: " + path + " " + area.Size);
        }

        // MARK: For the settings window

        SettingsWindow settingsWindow;

        internal void OpenSettings(string page)
        {
            if (settingsWindow == null || settingsWindow.IsDisposed) settingsWindow = new SettingsWindow(this);
            if (page != null) settingsWindow.ShowPage(page);
            if (!settingsWindow.Visible) settingsWindow.CenterOn(Screen.FromPoint(Control.MousePosition));
            settingsWindow.Show();
            if (settingsWindow.WindowState == FormWindowState.Minimized) settingsWindow.WindowState = FormWindowState.Normal;
            settingsWindow.Activate();
            if (Native.GetForegroundWindow() != settingsWindow.Handle)
            {
                // Raise the window even if Windows leaves keyboard focus with another app.
                settingsWindow.TopMost = true;
                settingsWindow.Activate();
                settingsWindow.TopMost = false;
            }
        }

        internal NotchMode Mode { get { return mode; } }
        internal void ChooseMode(NotchMode value) { SetMode(value, true); Evaluate(); }
        internal string CurrentDisplay { get { return TargetScreen().DeviceName; } }
        internal void ChooseDisplay(string deviceName) { MoveToDisplay(deviceName, true); }
        internal MeterStyle Meters { get { return meterStyle; } }
        internal bool Arranged { get { return order != null; } }

        ToolStripMenuItem musicModeItem;

        void SetMode(NotchMode value, bool remember)
        {
            bool wasMusic = mode == NotchMode.AlwaysMusic;
            mode = value;
            if (remember) Settings.Set("mode", value.ToString());
            autoItem.Checked = value == NotchMode.Auto;
            notchItem.Checked = value == NotchMode.AlwaysNotch;
            bumpItem.Checked = value == NotchMode.AlwaysBump;
            chartsItem.Checked = value == NotchMode.AlwaysDetail;
            musicModeItem.Checked = value == NotchMode.AlwaysMusic;
            if (remember && (value == NotchMode.AlwaysBump || value == NotchMode.Auto))
            {
                defaultMode = value;
                Settings.Set("defaultMode", value.ToString());
            }
            // The charts open (or close) with the mode; click-through follows on the next poll.
            if (value == NotchMode.AlwaysMusic) OpenMusic(true);
            else if (wasMusic) CloseMusic(); // and the charts too, unless the mode keeps them
            if (value == NotchMode.AlwaysDetail) SetDetail(true);
            else if (value != NotchMode.AlwaysMusic && dTarget > 0.5 && !musicPinned) SetDetail(false);
            hovering = false;
            coverageDirty = true; // Auto needs a fresh look at once (other modes ignore it)
        }

        // MARK: Helpers

        static float Lerp(float a, float b, float t) { return a + (b - a) * t; }
        static float Clamp(float v, float lo, float hi) { return Math.Max(lo, Math.Min(hi, v)); }
        static float Clamp01(float v) { return Math.Max(0f, Math.Min(1f, v)); }
        /// Smoothstep: eases a 0..1 fade in and out, so it starts and lands softly.
        static float Smooth(float t) { return t * t * (3 - 2 * t); }
        static double Clamp01(double v) { return Math.Max(0.0, Math.Min(1.0, v)); }
    }

    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }

        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE { public int CX, CY; public SIZE(int cx, int cy) { CX = cx; CY = cy; } }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth, biHeight;
            public ushort biPlanes, biBitCount;
            public uint biCompression, biSizeImage;
            public int biXPelsPerMeter, biYPelsPerMeter;
            public uint biClrUsed, biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
            public int BatteryLifeTime, BatteryFullLifeTime;
        }

        public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
        public delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

        [StructLayout(LayoutKind.Sequential)]
        struct THREAD_POWER_THROTTLING_STATE { public uint Version, ControlMask, StateMask; }
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")] static extern bool SetThreadInformation(IntPtr thread, int kind, ref THREAD_POWER_THROTTLING_STATE info, int size);

        /// The notch never has the focus, so Windows 11 takes it for a program in the background
        /// and runs it slower, to save power. Not this thread, please (it only runs for frames).
        public static void KeepFast()
        {
            var state = new THREAD_POWER_THROTTLING_STATE { Version = 1, ControlMask = 1 }; // THREAD_POWER_THROTTLING_EXECUTION_SPEED: off
            try { SetThreadInformation(GetCurrentThread(), 3, ref state, 12); } // ThreadPowerThrottling
            catch (EntryPointNotFoundException) { } // before Windows 10 1709
        }

        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT dst, ref SIZE size, IntPtr hdcSrc, ref POINT src, int key, ref BLENDFUNCTION blend, int flags);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr hdc, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("dwmapi.dll")] public static extern int DwmFlush();
        [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFontW")]
        public static extern IntPtr CreateFont(int height, int width, int escapement, int orientation, int weight,
            uint italic, uint underline, uint strikeOut, uint charSet, uint outPrecision, uint clipPrecision,
            uint quality, uint pitchAndFamily, string face);
        [DllImport("gdi32.dll")] public static extern int SetTextColor(IntPtr hdc, int color);
        [DllImport("gdi32.dll")] public static extern int SetBkMode(IntPtr hdc, int mode);
        [DllImport("gdi32.dll")] public static extern bool GdiFlush();
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetTextExtentPoint32W")]
        public static extern bool GetTextExtentPoint32(IntPtr hdc, string text, int length, out SIZE size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "DrawTextW")]
        public static extern int DrawText(IntPtr hdc, string text, int length, ref RECT rect, uint format);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT point);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")]
        public static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc callback, uint pid, uint thread, uint flags);
        [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hwnd, int id);
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] public static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);
        [DllImport("user32.dll")] public static extern short GetKeyState(int key);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr hwnd, int index, int value);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int command);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("gdi32.dll")] public static extern int IntersectClipRect(IntPtr hdc, int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int w, int h);
        [DllImport("gdi32.dll")] public static extern bool PatBlt(IntPtr hdc, int x, int y, int w, int h, int rop);
        [DllImport("msimg32.dll")] public static extern bool AlphaBlend(IntPtr hdc, int x, int y, int w, int h, IntPtr from, int fromX, int fromY, int fromW, int fromH, BLENDFUNCTION blend);
        [DllImport("gdi32.dll")] public static extern int SelectClipRgn(IntPtr hdc, IntPtr region);
        [DllImport("gdi32.dll")] public static extern int SaveDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern bool RestoreDC(IntPtr hdc, int saved);

/// PROCESSENTRY32W (568 bytes on x64) without its 260-character name, which isn't needed:
        /// leaving it out keeps the struct blittable, so a snapshot of every process copies
        /// raw memory instead of building hundreds of strings.
        [StructLayout(LayoutKind.Sequential, Size = 568)]
        public struct PROCESSENTRY32
        {
            public uint dwSize, cntUsage, th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID, cntThreads, th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
        }

        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", EntryPoint = "Process32FirstW")] public static extern bool Process32First(IntPtr snapshot, ref PROCESSENTRY32 entry);
        [DllImport("kernel32.dll", EntryPoint = "Process32NextW")] public static extern bool Process32Next(IntPtr snapshot, ref PROCESSENTRY32 entry);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);
        [DllImport("kernel32.dll")] public static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);
    }
}
