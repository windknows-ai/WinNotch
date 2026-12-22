// --script FILE OUT: plays a timeline for the promo video with a made-up pointer and made-up
// keys, and saves what WinNotch draws to OUT, for promo\work\compose.exe to put on a made-up
// desktop. Nothing of the computer it runs on shows or changes: the real mouse and keyboard
// are ignored; the volume, the mixer's apps and Caps Lock are made up; the watchers (agents,
// privacy, screenshots, Bluetooth, brightness) don't start.
//   frames.bin    every frame the notch draws: when, where on the screen, its pixels (cropped
//                 to what isn't see-through, deflated)
//   pointer.txt   where the pointer is, every few milliseconds: "ms x y buttons"
//   events.txt    what happened when: "ms what ...": the script's @ lines (for the compositor),
//                 drags out of the notch, the full screen view and the terminal coming and going
//   stage.mkv, terminal.mkv   those two windows, filmed on their own with ffmpeg's gfxcapture
//                 (times in them count from the script's start too)
//
// Script lines (# starts a comment). Times add up from `wait` and the steps that take time.
// Places are pixels from the top left of the notch's screen, or a part of WinNotch by name, as
// --debug's layout file has them (hit:tile, card:Media, header:DrawMedia), with an optional
// offset (hit:tile+0,-20).
//   wait MS
//   at PLACE                    the pointer there at once
//   move PLACE MS               glides there (eased), taking MS
//   drag PLACE MS               press, glide there, release, taking MS
//   down | up | click | wheel N
//   hold ctrl | release ctrl
//   key K...                    volup, voldown, caps, esc, enter, l (the next look), and the
//                               shortcuts: ctrl alt n (modes), ctrl alt t (terminal), ctrl alt m (music)
//   type TEXT                   into the terminal, a key every 45 ms (doesn't take time)
//   volume LEVEL                the made-up volume, set quietly (0..1)
//   screenshot FILE             a screenshot is taken: FILE (relative to the script) is it
//   dragin                      files are dragged over the notch (the made-up drag)
//   drop FILE...                ...and dropped on it
//   shelf FILE...               on the shelf already, quietly
//   test NAME                   a live activity, as --activity-test NAME shows it
//   agents | agents page        made-up coding sessions; their page
//   dial                        the timer's dial turned to 45 minutes, then started
//   expand | visualizer | immersive | look
//   warm stage | warm terminal  made ready (and filmed) before they're opened, so their first
//                               frames are in the films
//   still FILE.png              just the notch as it is now, on a transparent background
//   settings PAGE               the settings window
//   nofilm                      frames aren't saved from here on (for timing them, with --debug)
//   end                         stops, saves, quits
//   @...                        for the compositor: written to events.txt when its time comes

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace WinNotch
{
    sealed partial class NotchWindow
    {
        sealed class ScriptStep
        {
            public double At;     // seconds from the start
            public string Command;
            public string[] Args;
            public string Rest;   // everything after the command
        }

        sealed class ScriptFrameData
        {
            public double Ms;
            public int X, Y, W, H, Alpha;
            public byte[] Pixels;
        }

        static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

        List<ScriptStep> scriptSteps;
        int scriptNext;
        double scriptStart = -1;
        long scriptEpochUs;               // the same moment, as wall-clock microseconds (for ffmpeg)
        bool scriptRunning, scriptEnding;
        string scriptFolder;
        Thread scriptTicker;
        int scriptTickPending;

        PointF scriptPointer = new PointF(960, 900);
        PointF glideFrom, glideTo;
        double glideStart, glideLength = -1;
        Point scriptSent = new Point(int.MinValue, 0);
        bool scriptButton, scriptPressedInside, scriptInside;
        internal bool ScriptCtrl;
        bool scriptCaps;
        string scriptCarry;               // a drag out of the notch, till the button's let go
        int scriptDrags;
        bool scriptFilm = true;
        bool scriptCarryCopy;
        string scriptBackdrop;

        BlockingCollection<ScriptFrameData> scriptFrames;
        Thread scriptWriter;
        int[] scriptCanvas;
        StreamWriter scriptPointerLog, scriptEventLog;
        readonly object scriptLock = new object();
        readonly Dictionary<string, Process> scriptCaptures = new Dictionary<string, Process>();

        [DllImport("winmm.dll")] static extern int timeBeginPeriod(int period);

        // MARK: Starting

        void StartScript()
        {
            scriptFolder = Path.GetDirectoryName(Path.GetFullPath(Program.Script));
            scriptSteps = ParseScript(File.ReadAllLines(Program.Script));
            foreach (var step in scriptSteps)
                if (step.Command == "@bg" && step.Args.Length > 0) { scriptBackdrop = ScriptPath(step.Args[0]); break; }
            Directory.CreateDirectory(Program.ScriptOut);
            scriptPointerLog = new StreamWriter(Path.Combine(Program.ScriptOut, "pointer.txt"));
            scriptEventLog = new StreamWriter(Path.Combine(Program.ScriptOut, "events.txt"));
            scriptFrames = new BlockingCollection<ScriptFrameData>();
            scriptWriter = new Thread(WriteScriptFrames) { IsBackground = false, Name = "script frames" };
            scriptWriter.Start();
            shelf.Clear(); // the script's files only
            timeBeginPeriod(1);

            scriptStart = Now;
            scriptEpochUs = (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).Ticks / 10;
            scriptRunning = true;
            ScriptEvent("start " + screen.Width + " " + screen.Height + " " + scriptEpochUs);
            RenderAll();
            testPointer = ScreenPoint(scriptPointer);

            scriptTicker = new Thread(delegate()
            {
                while (scriptRunning)
                {
                    Thread.Sleep(3);
                    if (Interlocked.CompareExchange(ref scriptTickPending, 1, 0) != 0) continue;
                    try { BeginInvoke((Action)ScriptTick); } catch { return; }
                }
            }) { IsBackground = true, Name = "script ticks" };
            scriptTicker.Start();
        }

        static List<ScriptStep> ParseScript(string[] lines)
        {
            var steps = new List<ScriptStep>();
            double t = 0;
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int space = line.IndexOf(' ');
                string command = space < 0 ? line : line.Substring(0, space);
                string rest = space < 0 ? "" : line.Substring(space + 1).Trim();
                string[] args = rest.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                Func<double, string, string[], string, ScriptStep> make = (at, c, a, r) => new ScriptStep { At = at, Command = c, Args = a, Rest = r };
                if (command == "wait") { t += double.Parse(args[0], Invariant) / 1000; continue; }
                if (command == "move")
                {
                    steps.Add(make(t, command, args, rest));
                    t += double.Parse(args[args.Length - 1], Invariant) / 1000;
                    continue;
                }
                if (command == "drag")
                {
                    double length = double.Parse(args[args.Length - 1], Invariant) / 1000;
                    steps.Add(make(t, "down", new string[0], ""));
                    steps.Add(make(t, "move", args, rest));
                    t += length;
                    steps.Add(make(t, "up", new string[0], ""));
                    continue;
                }
                if (command == "click")
                {
                    steps.Add(make(t, "down", new string[0], ""));
                    steps.Add(make(t + 0.07, "up", new string[0], ""));
                    continue;
                }
                if (command == "type")
                {
                    string text = rest.Length >= 2 && rest[0] == '"' && rest[rest.Length - 1] == '"' ? rest.Substring(1, rest.Length - 2) : rest;
                    for (int i = 0; i < text.Length; i++)
                        steps.Add(make(t + i * 0.045, "char", new string[0], text[i].ToString()));
                    continue;
                }
                steps.Add(make(t, command, args, rest));
            }
            // Stable: steps at the same time keep their order.
            var sorted = new List<ScriptStep>(steps.Count);
            foreach (var step in System.Linq.Enumerable.OrderBy(steps, s => s.At)) sorted.Add(step);
            return sorted;
        }

        string ScriptPath(string name)
        {
            return Path.IsPathRooted(name) ? name : Path.GetFullPath(Path.Combine(scriptFolder, name));
        }

        // MARK: Playing

        void ScriptTick()
        {
            Interlocked.Exchange(ref scriptTickPending, 0);
            if (!scriptRunning) return;
            double t = Now - scriptStart;
            while (scriptRunning && scriptNext < scriptSteps.Count && scriptSteps[scriptNext].At <= t)
            {
                var step = scriptSteps[scriptNext++];
                long began = Stopwatch.GetTimestamp();
                try { RunStep(step); }
                catch (Exception e) { Program.Log("script: " + step.Command + " " + step.Rest + ": " + e.Message); ScriptEvent("error " + step.Command + " " + e.Message); }
                Program.Log(string.Format(Invariant, "step: {0} {1} took {2:F1} ms", step.Command, step.Rest, (Stopwatch.GetTimestamp() - began) * 1000.0 / Stopwatch.Frequency));
            }
            if (!scriptRunning) return;
            if (glideLength >= 0)
            {
                double u = glideLength <= 0 ? 1 : Math.Min(1, (t - glideStart) / glideLength);
                double e = u < 0.5 ? 4 * u * u * u : 1 - Math.Pow(-2 * u + 2, 3) / 2;
                scriptPointer = new PointF((float)(glideFrom.X + (glideTo.X - glideFrom.X) * e), (float)(glideFrom.Y + (glideTo.Y - glideFrom.Y) * e));
                if (u >= 1) glideLength = -1;
            }
            FollowWithRealPointer();
            lock (scriptLock)
                scriptPointerLog.WriteLine(Ms(t) + " " + scriptPointer.X.ToString("0.0", Invariant) + " " + scriptPointer.Y.ToString("0.0", Invariant) + " " + (scriptButton ? 1 : 0));
            // Last: a move can start a drag out, which waits (here) until it's let go.
            SendPointer();
        }

        void RunStep(ScriptStep step)
        {
            string[] a = step.Args;
            switch (step.Command)
            {
                case "at":
                    glideLength = -1;
                    scriptPointer = ScriptPlace(a[0], a.Length > 1 ? a[1] : null);
                    break;
                case "move":
                {
                    double ms = double.Parse(a[a.Length - 1], Invariant);
                    glideFrom = scriptPointer;
                    glideTo = ScriptPlace(a[0], a.Length > 2 ? a[1] : null);
                    glideStart = Now - scriptStart;
                    glideLength = ms / 1000;
                    break;
                }
                case "down": ScriptDown(); break;
                case "up": ScriptUp(); break;
                case "wheel": ScriptWheel(int.Parse(a[0], Invariant)); break;
                case "hold": if (a[0] == "ctrl") ScriptCtrl = true; break;
                case "release": if (a[0] == "ctrl") ScriptCtrl = false; break;
                case "key": ScriptKey(string.Join(" ", a)); break;
                case "char": if (terminal != null) terminal.ScriptType(step.Rest); break;
                case "volume": audio.FakeSet(float.Parse(a[0], Invariant), false, false); break;
                case "screenshot":
                {
                    string path = ScriptPath(step.Rest);
                    var thumb = Thumbnail(path, (int)Math.Round(26 * scale) * 2);
                    if (thumb != null) ShowScreenshot(path, thumb);
                    break;
                }
                case "dragin": demoDrag = true; SetFileDragOver(true); break;
                case "drop":
                {
                    var files = new List<string>();
                    foreach (string name in SplitFiles(step.Rest)) files.Add(ScriptPath(name));
                    DemoDrop(files.ToArray(), 0, files.Count);
                    break;
                }
                case "shelf":
                    foreach (string name in SplitFiles(step.Rest)) shelf.Add(ScriptPath(name));
                    break;
                case "test": ShowTestActivity(a[0]); break;
                case "agents":
                    if (a.Length > 0 && a[0] == "page") OpenAgents(true);
                    else { agents.AddDemo(a.Length > 0 && a[0] == "working"); UpdateTargetWidth(); agentSpin.Start(); StartAnimation(); }
                    break;
                case "agent": // agent N working|waiting|done [what it waits for]
                    agents.DemoSet("demo:" + a[0], a[1] == "done" ? AgentState.Done : a[1] == "waiting" ? AgentState.Waiting : AgentState.Working,
                        a.Length > 2 ? string.Join(" ", a, 2, a.Length - 2) : null);
                    break;
                case "dial": TurnDialForDemo(); break;
                case "expand": ExpandMusic(); break;
                case "visualizer": CycleVisualizer(); visNameUntil = Now + 1.4; break;
                case "immersive": OpenImmersive(); break;
                case "look": CycleImmersiveLook(); break;
                case "warm":
                    if (a[0] == "stage") { if (WebViewParts.Prepare()) WarmImmersiveView(); }
                    else if (a[0] == "terminal") WarmTerminal();
                    break;
                case "still": SaveSnapshot(ScriptPath(step.Rest)); break; // just the notch, for the README
                case "settings": OpenSettings(a[0]); break;
                case "nofilm": scriptFilm = false; break;
                case "end": EndScript(); break;
                default:
                    if (step.Command.StartsWith("@")) ScriptEvent(step.Command + (step.Rest.Length > 0 ? " " + step.Rest : ""));
                    else ScriptEvent("unknown " + step.Command);
                    break;
            }
            Render();
        }

        /// Names in a list: separated by spaces, or quoted when they have spaces.
        static IEnumerable<string> SplitFiles(string rest)
        {
            int i = 0;
            while (i < rest.Length)
            {
                if (rest[i] == ' ') { i++; continue; }
                if (rest[i] == '"')
                {
                    int close = rest.IndexOf('"', i + 1);
                    if (close < 0) close = rest.Length;
                    yield return rest.Substring(i + 1, close - i - 1);
                    i = close + 1;
                }
                else
                {
                    int end = rest.IndexOf(' ', i);
                    if (end < 0) end = rest.Length;
                    yield return rest.Substring(i, end - i);
                    i = end;
                }
            }
        }

        void ScriptKey(string chord)
        {
            switch (chord)
            {
                case "volup": audio.FakeSet(audio.Volume + 0.02f, audio.OutputMuted, true); break;
                case "voldown": audio.FakeSet(audio.Volume - 0.02f, audio.OutputMuted, true); break;
                case "caps":
                    scriptCaps = !scriptCaps;
                    if (LiveOn(LiveKind.CapsLock)) ShowCaps(scriptCaps);
                    break;
                case "ctrl alt n": CycleMode(); break;
                case "ctrl alt t": ToggleTerminal(); break;
                case "ctrl alt m": ToggleMusic(); break;
                case "l": CycleImmersiveLook(); break;
                case "enter": if (TerminalUp) terminal.ScriptEnter(); break;
                case "esc":
                    if (immersiveUp) CloseImmersive();
                    else if (TerminalUp) terminal.HideTerminal();
                    break;
                default: ScriptEvent("unknown key " + chord); break;
            }
        }

        /// A place: "X Y" in the screen's pixels, or a part of WinNotch by name (+dx,dy).
        PointF ScriptPlace(string first, string second)
        {
            if (first.IndexOf(':') < 0)
                return new PointF(float.Parse(first, Invariant), float.Parse(second, Invariant));
            string name = first;
            float dx = 0, dy = 0;
            int plus = name.IndexOf('+');
            if (plus > 0)
            {
                string[] d = name.Substring(plus + 1).Split(',');
                dx = float.Parse(d[0], Invariant);
                dy = float.Parse(d[1], Invariant);
                name = name.Substring(0, plus);
            }
            string kind = name.Substring(0, name.IndexOf(':')), part = name.Substring(name.IndexOf(':') + 1);
            foreach (string line in LayoutText().Split('\n'))
            {
                string[] f = line.Split(' ');
                if (f.Length == 4 && f[0] == kind && f[1] == part)
                    return new PointF(int.Parse(f[2], Invariant) - screen.X + dx, int.Parse(f[3], Invariant) - screen.Y + dy);
            }
            throw new InvalidOperationException("no " + name + " on screen");
        }

        Point ScreenPoint(PointF p)
        {
            return new Point(screen.X + (int)Math.Round(p.X), screen.Y + (int)Math.Round(p.Y));
        }

        // MARK: The made-up pointer

        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
        Point? realPointerAway; // where the real pointer was before it followed

        /// The full screen view is a web page, which only sees the real pointer: while it's up,
        /// the real one goes where the script's is (it isn't filmed); back where it was after.
        void FollowWithRealPointer()
        {
            if (immersiveUp)
            {
                if (!realPointerAway.HasValue) realPointerAway = Cursor.Position;
                var at = ScreenPoint(scriptPointer);
                if (Cursor.Position != at) SetCursorPos(at.X, at.Y);
            }
            else if (realPointerAway.HasValue)
            {
                SetCursorPos(realPointerAway.Value.X, realPointerAway.Value.Y);
                realPointerAway = null;
            }
        }

        /// The pointer, for the code that reads the real one.
        internal Point PointerNow { get { return Program.Script != null && testPointer.HasValue ? testPointer.Value : Cursor.Position; } }

        /// A key or button held, for the code that reads the real ones (only Ctrl and the left
        /// button are made up).
        internal bool Held(int key)
        {
            if (Program.Script == null) return (Native.GetAsyncKeyState(key) & 0x8000) != 0;
            if (key == 0x11) return ScriptCtrl;
            if (key == 0x01) return scriptButton;
            return false;
        }

        /// Whether the window takes the pointer there (as Windows decides for a layered window:
        /// where it isn't see-through, unless it's set to let clicks through).
        bool ScriptHits(Point client)
        {
            if (clickThrough || dibBits == IntPtr.Zero) return false;
            if (client.X < 0 || client.Y < 0 || client.X >= canvasW || client.Y >= canvasH) return false;
            int pixel = Marshal.ReadInt32(dibBits, (client.Y * canvasW + client.X) * 4);
            return (pixel >> 24 & 0xFF) != 0;
        }

        Point ScriptClient()
        {
            var at = ScreenPoint(scriptPointer);
            return new Point(at.X - origin.X, at.Y - origin.Y);
        }

        void SendPointer()
        {
            var at = ScreenPoint(scriptPointer);
            testPointer = at;
            if (at == scriptSent) return;
            scriptSent = at;
            var client = ScriptClient();
            bool inside = ScriptHits(client);
            bool captured = scriptButton && scriptPressedInside;
            if (!inside && scriptInside && !captured) OnMouseLeave(EventArgs.Empty);
            scriptInside = inside;
            if (scriptCarry != null) return; // the drag has it
            if (inside || captured)
                OnMouseMove(new MouseEventArgs(scriptButton ? MouseButtons.Left : MouseButtons.None, 0, client.X - viewX, client.Y, 0));
        }

        void ScriptDown()
        {
            scriptButton = true;
            var client = ScriptClient();
            scriptPressedInside = ScriptHits(client);
            ScriptEvent("down");
            if (scriptPressedInside) OnMouseDown(new MouseEventArgs(MouseButtons.Left, 1, client.X - viewX, client.Y, 0));
        }

        void ScriptUp()
        {
            scriptButton = false;
            ScriptEvent("up");
            // The drag ends (DragOut sees): a copy if Ctrl is held as it's let go.
            if (scriptCarry != null) { scriptCarryCopy = ScriptCtrl; scriptCarry = null; return; }
            if (!scriptPressedInside) return;
            scriptPressedInside = false;
            var client = ScriptClient();
            OnMouseUp(new MouseEventArgs(MouseButtons.Left, 1, client.X - viewX, client.Y, 0));
        }

        void ScriptWheel(int notches)
        {
            var client = ScriptClient();
            if (ScriptHits(client)) OnMouseWheel(new MouseEventArgs(MouseButtons.None, 0, client.X - viewX, client.Y, notches * 120));
        }

        /// For DragOut: the file goes with the pointer (the compositor draws it) until the button
        /// is let go; the script plays on meanwhile, as it would in the shell's drag loop.
        DragDropEffects ScriptDragOut(string path, Bitmap image)
        {
            scriptCarry = path;
            // The picture that goes with the pointer, as made for the shell's drag.
            string name = "drag" + (++scriptDrags) + ".png";
            if (image != null) using (image) image.Save(Path.Combine(Program.ScriptOut, name), System.Drawing.Imaging.ImageFormat.Png);
            ScriptEvent("dragout " + name + " \"" + path + "\"");
            while (scriptCarry != null && scriptRunning)
            {
                Application.DoEvents();
                Thread.Sleep(1);
            }
            ScriptEvent("dragend");
            return scriptCarryCopy ? DragDropEffects.Copy : DragDropEffects.Move;
        }

        /// The full screen view's backdrop: the made-up desktop's picture (@bg), at the screen's size.
        internal Bitmap ScriptBackdrop()
        {
            var bitmap = new Bitmap(screen.Width, screen.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.Clear(Color.Black);
                if (scriptBackdrop != null && File.Exists(scriptBackdrop))
                    using (var image = Image.FromFile(scriptBackdrop))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(image, 0, 0, screen.Width, screen.Height);
                    }
            }
            return bitmap;
        }

        // MARK: The terminal and the full screen view, filmed

        void WarmTerminal()
        {
            if (terminal == null || terminal.IsDisposed) NewTerminal();
            float s = displayScale;
            int w = (int)Math.Round(Math.Min(780 * s, screen.Width - 40 * s)), h = (int)Math.Round(340 * s);
            var bounds = new Rectangle(screen.X + (screen.Width - w) / 2, screen.Y + (int)Math.Round((NotchH + 10) * s), w, h);
            terminal.Warm(bounds, s);
            ScriptCapture("terminal", terminal.Handle);
        }

        /// Called by the full screen view once its page is ready: the window's shown under
        /// everything (with the backdrop) and filmed from now on.
        internal void ScriptStageReady(Form stage)
        {
            ScriptCapture("stage", stage.Handle);
        }

        internal void ScriptWindow(string name, bool shown, Rectangle bounds)
        {
            if (!scriptRunning) return;
            ScriptEvent(name + (shown ? " show " + (bounds.X - screen.X) + " " + (bounds.Y - screen.Y) + " " + bounds.Width + " " + bounds.Height : " hide"));
        }

        void ScriptCapture(string name, IntPtr hwnd)
        {
            if (scriptCaptures.ContainsKey(name)) return;
            string file = Path.Combine(Program.ScriptOut, name + ".mkv");
            string graph = "gfxcapture=hwnd=" + hwnd.ToInt64() + ":capture_cursor=0:max_framerate=60,hwdownload,format=bgra,"
                + "setpts=(RTCTIME-" + scriptEpochUs + ")/(TB*1000000)";
            var info = new ProcessStartInfo("ffmpeg",
                "-hide_banner -loglevel warning -y -filter_complex \"" + graph + "\" -c:v h264_nvenc -preset p5 -rc constqp -qp 12 "
                + "-profile:v high444p -pix_fmt yuv444p -fps_mode passthrough \"" + file + "\"")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true, CreateNoWindow = true,
            };
            try
            {
                var p = Process.Start(info);
                string log = Path.Combine(Program.ScriptOut, name + ".log");
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (scriptCaptures) File.AppendAllText(log, e.Data + "\r\n"); };
                p.BeginErrorReadLine();
                scriptCaptures[name] = p;
                ScriptEvent("capture " + name + " " + file);
            }
            catch (Exception e) { ScriptEvent("error capture " + name + ": " + e.Message); }
        }

        /// A file's icon, drawn (not the shell's, which shows this computer's apps): a page with
        /// a folded corner, lines for text, a colored band with the type for others; a folder.
        static Bitmap DrawnIcon(string path, int size)
        {
            var b = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                float s = size;
                if (Directory.Exists(path))
                {
                    var back = new RectangleF(s * 0.08f, s * 0.2f, s * 0.84f, s * 0.64f);
                    using (var tab = new SolidBrush(Color.FromArgb(232, 170, 40)))
                    using (var front = new SolidBrush(Color.FromArgb(255, 205, 80)))
                    {
                        g.FillRectangle(tab, back.X, back.Y, s * 0.36f, s * 0.12f);
                        g.FillRectangle(tab, back);
                        g.FillRectangle(front, back.X, back.Y + s * 0.12f, back.Width, back.Height - s * 0.12f);
                    }
                    return b;
                }
                float w = s * 0.7f, h = s * 0.88f, x = (s - w) / 2, y = (s - h) / 2, fold = s * 0.2f;
                using (var page = new System.Drawing.Drawing2D.GraphicsPath())
                {
                    page.AddLines(new[] { new PointF(x, y), new PointF(x + w - fold, y), new PointF(x + w, y + fold), new PointF(x + w, y + h), new PointF(x, y + h) });
                    page.CloseFigure();
                    using (var fill = new SolidBrush(Color.FromArgb(246, 246, 246))) g.FillPath(fill, page);
                    using (var edge = new Pen(Color.FromArgb(190, 190, 190), Math.Max(1, s / 64))) g.DrawPath(edge, page);
                }
                using (var corner = new SolidBrush(Color.FromArgb(214, 214, 214)))
                    g.FillPolygon(corner, new[] { new PointF(x + w - fold, y), new PointF(x + w - fold, y + fold), new PointF(x + w, y + fold) });
                string ext = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
                if (ext == "TXT" || ext == "MD")
                {
                    using (var line = new Pen(Color.FromArgb(170, 170, 170), Math.Max(1, s / 48)))
                        for (int i = 0; i < 6; i++)
                        {
                            float ly = y + h * 0.3f + i * h * 0.1f;
                            g.DrawLine(line, x + w * 0.16f, ly, x + w * (i == 5 ? 0.55f : 0.84f), ly);
                        }
                }
                else
                {
                    var color = ext == "PDF" ? Color.FromArgb(214, 48, 49) : ext == "DOCX" ? Color.FromArgb(43, 87, 154) : Color.FromArgb(90, 110, 140);
                    var band = new RectangleF(x - s * 0.06f, y + h * 0.52f, w * 0.78f, h * 0.24f);
                    using (var brush = new SolidBrush(color)) g.FillRectangle(brush, band);
                    using (var font = new Font("Segoe UI", Math.Max(6, s * 0.13f), FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString(ext, font, Brushes.White, band, format);
                }
            }
            return b;
        }

        // MARK: Saving

        static string Ms(double seconds) { return (seconds * 1000).ToString("0.0", Invariant); }

        internal void ScriptEvent(string text)
        {
            if (scriptEventLog == null || scriptStart < 0) return;
            lock (scriptLock) scriptEventLog.WriteLine(Ms(Now - scriptStart) + " " + text);
        }

        /// From Push: the frame just shown, cropped to what isn't see-through.
        void ScriptFrame()
        {
            if (!scriptRunning || dibBits == IntPtr.Zero) return;
            int w = canvasW, h = canvasH, n = w * h;
            if (scriptCanvas == null || scriptCanvas.Length < n) scriptCanvas = new int[n];
            Marshal.Copy(dibBits, scriptCanvas, 0, n);
            int top = -1, bottom = -1, left = w, right = -1;
            for (int y = 0; y < h; y++)
            {
                int row = y * w, first = -1;
                for (int x = 0; x < w; x++) if ((scriptCanvas[row + x] & unchecked((int)0xFF000000)) != 0) { first = x; break; }
                if (first < 0) continue;
                int last = first;
                for (int x = w - 1; x > first; x--) if ((scriptCanvas[row + x] & unchecked((int)0xFF000000)) != 0) { last = x; break; }
                if (top < 0) top = y;
                bottom = y;
                left = Math.Min(left, first);
                right = Math.Max(right, last);
            }
            var frame = new ScriptFrameData { Ms = (Now - scriptStart) * 1000, Alpha = WindowAlpha };
            if (top >= 0)
            {
                frame.X = origin.X - screen.X + left;
                frame.Y = origin.Y - screen.Y + top;
                frame.W = right - left + 1;
                frame.H = bottom - top + 1;
                frame.Pixels = new byte[frame.W * frame.H * 4];
                for (int y = 0; y < frame.H; y++)
                    Buffer.BlockCopy(scriptCanvas, ((top + y) * w + left) * 4, frame.Pixels, y * frame.W * 4, frame.W * 4);
            }
            scriptFrames.Add(frame);
        }

        void WriteScriptFrames()
        {
            using (var file = new BinaryWriter(new FileStream(Path.Combine(Program.ScriptOut, "frames.bin"), FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20)))
                foreach (var frame in scriptFrames.GetConsumingEnumerable())
                {
                    byte[] packed = new byte[0];
                    if (frame.Pixels != null)
                        using (var memory = new MemoryStream())
                        {
                            using (var deflate = new DeflateStream(memory, CompressionLevel.Fastest, true))
                                deflate.Write(frame.Pixels, 0, frame.Pixels.Length);
                            packed = memory.ToArray();
                        }
                    file.Write(frame.Ms);
                    file.Write(frame.X);
                    file.Write(frame.Y);
                    file.Write(frame.W);
                    file.Write(frame.H);
                    file.Write(frame.Alpha);
                    file.Write(packed.Length);
                    file.Write(packed);
                }
        }

        void EndScript()
        {
            if (scriptEnding) return;
            scriptEnding = true;
            ScriptEvent("end");
            scriptRunning = false;
            scriptCarry = null;
            if (realPointerAway.HasValue) SetCursorPos(realPointerAway.Value.X, realPointerAway.Value.Y);
            foreach (var pair in scriptCaptures)
            {
                // A byte straight to the pipe (the writer would put a byte-order mark first).
                try { pair.Value.StandardInput.BaseStream.WriteByte((byte)'q'); pair.Value.StandardInput.BaseStream.Flush(); } catch { }
            }
            // A window that doesn't change sends no frames, and the capture waits for one before it
            // stops: closed, the windows end their captures. (The full screen view's window won't
            // close otherwise either: it shrinks back instead.)
            ShutImmersive();
            CloseTerminal();
            foreach (var pair in scriptCaptures)
            {
                try { if (!pair.Value.WaitForExit(10000)) pair.Value.Kill(); } catch { }
            }
            scriptFrames.CompleteAdding();
            scriptWriter.Join();
            lock (scriptLock)
            {
                scriptPointerLog.Dispose();
                scriptEventLog.Dispose();
            }
            Application.Exit();
        }
    }
}
