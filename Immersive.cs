// Immersive: the music view grown out of the notch to fill the screen, a stage for the song.
//
// The stage is a web page (immersive/index.html and app.js, built into the exe) shown in
// WebView2, the Edge engine that comes with Windows 11: blurs, masks, blending and a WebGL
// background are what a browser does well, and what made the GDI+ and WPF versions either slow
// or plain. The page is created the first time the view opens (that one open takes a moment
// longer) and kept, hidden, for a few minutes after it closes, so opening again is instant.
// The parts of the WebView2 SDK it needs are built into the exe too, and unpacked to
// %LOCALAPPDATA%\WinNotch\WebView2 when first used.
//
// This side owns the window and the song: it tells the page what's playing (title, cover,
// lyrics, position, the spectrum) and does what the page asks (play, pause, seek, close).
// The page draws everything: the cover's colors flowing behind, the cover and controls, and
// the lyrics in one of six looks (L goes to the next; the button at the top right lists them):
//   Column   the lyrics in a column beside the cover, gliding up line by line with the lines
//            below following a moment later, each word lighting up as it's sung, the lines
//            further away smaller and out of focus; click a line to play from there
//   Flow     one line at a time, large in the middle, each word springing into place as it's
//            sung; the line before blows away out of focus
//   Vinyl    the column, beside a record turning under a tone arm, the cover as its label
//   Karaoke  two lines taking turns, left and right, filled in the cover's color as they're sung
//   Cinema   the cover as a widescreen film frame (slow camera drift, soft focus, a film grade,
//            grain) between black bars, the lyrics as subtitles, a title card as a song starts
//   Poster   the line set huge and flush left on a two-tone background, words appearing as
//            they're sung, the line's number large and outlined behind
// Lyrics only time whole lines, so the words are timed by spreading the line over about how
// long it takes to sing it.
//
// Opening: the screen is photographed and shown as the window's own background, the page on
// top of it is see-through, and the page grows the stage out of the notch over it. Closing is
// the same, backwards, and the window hides once the stage is back in the notch.
//
// Esc, a double click or the button in the top right corner close it. Space plays or pauses,
// the arrow keys skip 5 seconds, V changes the visualizer. It's an ordinary window once you
// switch away from it (not always on top). The controls and the pointer fade after a few
// seconds without movement.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace WinNotch
{
    /// How the lyrics are set in the full screen view.
    enum LyricLook { Column, Flow, Vinyl, Karaoke, Cinema, Poster }

    sealed partial class NotchWindow
    {
        // Only a reference and a flag here: the view's own type pulls in WebView2.
        ImmersiveView immersive;
        bool immersiveUp;

        internal bool ImmersiveUp { get { return immersiveUp; } }

        internal void OpenImmersive()
        {
            if (!WebViewParts.Prepare()) return;
            OpenImmersiveView();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void OpenImmersiveView()
        {
            if (immersive == null) immersive = new ImmersiveView(this);
            // Out of the shape as it is on screen (the music view the button was pressed in),
            // so it seems to become the stage while it folds away on top; from the bare notch
            // only when it's smaller (a shortcut, the tray).
            var notch = NotchInScreen();
            float radius = NotchBottom * displayScale;
            if (shapeNow.Height > notch.Height + 2 * scale && shapeNow.Width > 0)
            {
                notch = Rectangle.Round(new RectangleF(origin.X - screen.X + shapeNow.X, origin.Y - screen.Y, shapeNow.Width, shapeNow.Height));
                radius = shapeRbNow;
            }
            immersive.Open(notch, radius);
            // The music view folds away: the screen has it now. The notch stays on top of the
            // view (the view puts it back there when it shows).
            KeepNotchOnTop();
            musicPinned = false;
            if (musicExpanded) CollapseMusic();
            if (dTarget > 0.5) SetDetail(false);
            Evaluate();
            Program.Log("immersive: open, out of " + notch + " (radius " + radius.ToString("0.#", CultureInfo.InvariantCulture) + ")");
        }

        void KeepNotchOnTop()
        {
            Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
        }

        internal void CloseImmersive()
        {
            if (!immersiveUp || !immersive.Goal) return;
            immersive.Close(NotchInScreen());
            Program.Log("immersive: closed");
        }

        /// The next way of setting the lyrics (for tours; the view has its own button and key).
        internal void CycleImmersiveLook()
        {
            if (immersiveUp) immersive.NextLook();
        }

        /// The page as it is now, saved as a PNG (for checking the looks: only the page, never
        /// the screen behind it).
        internal void SaveImmersivePage(string path)
        {
            if (immersiveUp) immersive.SavePage(path);
        }

        double immersiveWarmed = -1000, immersivePreloaded;


        /// From the media timer (every 16 ms while the view is up): the song's news for the page.
        /// While the music view shows, the page is got ready in the background, so the button
        /// opens it at once.
        void PumpImmersive()
        {
            if (immersiveUp) immersive.Pump();
            else if (MusicShowing)
            {
                if (animating || dp < 0.99) return; // not while it opens
                if (Now - immersiveWarmed > 30)
                {
                    immersiveWarmed = Now;
                    System.Threading.ThreadPool.QueueUserWorkItem(delegate
                    {
                        if (!WebViewParts.Prepare()) return;
                        try { BeginInvoke((Action)(() => { if (MusicShowing) WarmImmersiveView(); })); }
                        catch (InvalidOperationException) { } // closing
                    });
                }
                if (Now - immersivePreloaded < 0.25) return;
                immersivePreloaded = Now;
                // The song, its cover and lyrics already in the page: none of that work falls
                // in the first frames of growing.
                if (immersive != null) immersive.Preload();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void WarmImmersiveView()
        {
            long began = System.Diagnostics.Stopwatch.GetTimestamp();
            MakeImmersive();
            immersive.Warm();
            if (Program.Debug) Program.Log("immersive: warming took " + (System.Diagnostics.Stopwatch.GetTimestamp() - began) * 1000 / System.Diagnostics.Stopwatch.Frequency + " ms");
        }

        void PreloadPage()
        {
            if (immersive != null) immersive.Preload();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void MakeImmersive()
        {
            if (immersive == null) immersive = new ImmersiveView(this);
            immersive.MakeForm();
        }

        /// On quitting: gone at once.
        void ShutImmersive()
        {
            if (immersive != null) immersive.Shut();
        }

        /// The notch, in pixels from the top left of its screen.
        Rectangle NotchInScreen()
        {
            return new Rectangle(notchRect.X - screen.X, notchRect.Y - screen.Y, notchRect.Width, notchRect.Height);
        }

        /// The full-screen and back-from-full-screen marks: four corners, pointing out or in
        /// (the music view's button, in GDI+).
        static void DrawCorners(Graphics g, Pen pen, float cx, float cy, float r, bool inward)
        {
            float a = r * 0.5f;
            for (int i = 0; i < 4; i++)
            {
                float sx = i % 2 == 0 ? -1 : 1, sy = i < 2 ? -1 : 1;
                float x = cx + sx * r, y = cy + sy * r;
                if (inward)
                {
                    float px = cx + sx * (r - a) * 0.55f, py = cy + sy * (r - a) * 0.55f;
                    g.DrawLines(pen, new[] { new PointF(px + sx * a, py), new PointF(px, py), new PointF(px, py + sy * a) });
                }
                else g.DrawLines(pen, new[] { new PointF(x - sx * a, y), new PointF(x, y), new PointF(x, y - sy * a) });
            }
        }

        /// The WebView2 SDK's two files, built into the exe: unpacked once into the user's local
        /// app data and loaded from there when the view first opens.
        static class WebViewParts
        {
            static bool ready;

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            static extern IntPtr LoadLibrary(string path);

            static string Root
            {
                get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinNotch", "WebView2"); }
            }

            /// The folder the browser keeps its data in (cache, settings).
            public static string DataFolder { get { return Path.Combine(Root, "Data"); } }

            static readonly object preparing = new object();

            public static bool Prepare()
            {
                lock (preparing) return PrepareOnce();
            }

            static bool PrepareOnce()
            {
                if (ready) return true;
                try
                {
                    var exe = Assembly.GetExecutingAssembly();
                    byte[] core = Resource(exe, "WebView2.Core.dll"), loader = Resource(exe, "WebView2Loader.dll");
                    // Named by size, so a newer SDK in a newer WinNotch never collides with the
                    // files an older copy (maybe still running) has loaded.
                    string folder = Path.Combine(Root, "sdk-" + core.Length + "-" + loader.Length);
                    Directory.CreateDirectory(folder);
                    string corePath = Path.Combine(folder, "Microsoft.Web.WebView2.Core.dll");
                    string loaderPath = Path.Combine(folder, "WebView2Loader.dll");
                    Unpack(core, corePath);
                    Unpack(loader, loaderPath);
                    // Core finds the loader by name: loaded first, it's the one found.
                    if (LoadLibrary(loaderPath) == IntPtr.Zero) throw new IOException("WebView2Loader.dll didn't load (" + Marshal.GetLastWin32Error() + ")");
                    AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
                        new AssemblyName(e.Name).Name == "Microsoft.Web.WebView2.Core" ? Assembly.LoadFrom(corePath) : null;
                    ready = true;
                }
                catch (Exception ex)
                {
                    Program.Log("immersive: WebView2 parts: " + ex.Message);
                }
                return ready;
            }

            internal static byte[] Resource(Assembly exe, string name)
            {
                using (var stream = exe.GetManifestResourceStream(name))
                {
                    if (stream == null) throw new FileNotFoundException("resource " + name);
                    var bytes = new byte[stream.Length];
                    int read = 0;
                    while (read < bytes.Length)
                    {
                        int n = stream.Read(bytes, read, bytes.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    return bytes;
                }
            }

            static void Unpack(byte[] bytes, string path)
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length == bytes.Length) return;
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temp, bytes);
                if (File.Exists(path)) File.Delete(path);
                File.Move(temp, path);
            }
        }

        /// The window: the screen's picture as its background, the page over it.
        sealed class Stage : Form
        {
            public Bitmap Shot;

            public Stage()
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                ShowInTaskbar = true;
                BackColor = Color.Black;
                Text = "WinNotch — Now Playing";
                AutoScaleMode = AutoScaleMode.None;
            }

            /// Not clipping the page's window out of its own painting: the page is see-through
            /// where it draws nothing, and the picture has to be under it there.
            protected override CreateParams CreateParams
            {
                get { var cp = base.CreateParams; cp.Style &= ~0x02000000; return cp; } // WS_CLIPCHILDREN
            }

            protected override void OnPaintBackground(PaintEventArgs e)
            {
                if (Shot != null) e.Graphics.DrawImageUnscaled(Shot, 0, 0);
                else e.Graphics.Clear(Color.Black);
            }
        }

        sealed class ImmersiveView
        {
            const string Origin = "https://winnotch.local/";
            /// How long the page stays loaded (hidden) after the view closes.
            const int KeepMinutes = 4;

            readonly NotchWindow o;
            Stage form;
            CoreWebView2Environment env;
            CoreWebView2Controller controller;
            CoreWebView2 web;
            bool starting, pageReady, quitting, shown, failed;
            public bool Goal;
            Rectangle fromPx;
            float fromRadius;
            Bitmap shot;
            LyricLook look = LyricLook.Column;
            readonly Timer idle = new Timer { Interval = KeepMinutes * 60 * 1000 };
            readonly Timer hideLate = new Timer { Interval = 1500 };
            readonly System.Diagnostics.Stopwatch openWatch = new System.Diagnostics.Stopwatch(); // for the log
            readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };

            // What the page was told last.
            string trackSent;
            LyricLine[] lyricsSent;
            bool lyricsSentOnce;
            VisualizerStyle visSent = (VisualizerStyle)(-1);
            byte[] coverPng;
            int coverSerial;
            Bitmap coverOf;

            public ImmersiveView(NotchWindow owner)
            {
                o = owner;
                LyricLook saved;
                if (Enum.TryParse(Settings.Get("immersiveLook") ?? "", out saved) && Enum.IsDefined(typeof(LyricLook), saved)) look = saved;
                idle.Tick += delegate { if (o.SongWantsPage) return; idle.Stop(); Release(); };
                // If the page doesn't answer while closing (stuck or gone), hide anyway.
                hideLate.Tick += delegate { hideLate.Stop(); if (!Goal) Hide(); };
            }

            // MARK: Window and page

            /// Its window, hidden (without the browser in it, which takes a lot of memory).
            public void MakeForm()
            {
                if (form == null) BuildForm();
            }

            void BuildForm()
            {
                form = new Stage();
                try { form.Icon = AppIcon(); } catch { }
                form.Bounds = o.screen;
                form.Resize += delegate { if (controller != null) controller.Bounds = form.ClientRectangle; };
                form.Move += delegate { if (controller != null) controller.NotifyParentWindowPositionChanged(); };
                // It opens on top of everything; once you switch to another app, it's an
                // ordinary window.
                form.Deactivate += delegate { if (form.TopMost) form.TopMost = false; };
                // Alt+F4 and the taskbar's Close shrink it back into the notch like Esc; only
                // WinNotch quitting really closes it.
                form.FormClosing += (s, e) =>
                {
                    if (quitting) return;
                    e.Cancel = true;
                    o.CloseImmersive();
                };
                var handle = form.Handle; // created now, hidden
            }

            async void Start()
            {
                if (starting || controller != null) return; // already loading: shown when it says it's ready
                starting = true;
                try
                {
                    if (form == null) BuildForm();
                    var options = new CoreWebView2EnvironmentOptions();
                    var part = System.Diagnostics.Stopwatch.StartNew();
                    env = await CoreWebView2Environment.CreateAsync(null, WebViewParts.DataFolder, options);
                    Program.Log("immersive: environment after " + part.ElapsedMilliseconds + " ms");
                    part.Restart();
                    var making = env.CreateCoreWebView2ControllerAsync(form.Handle);
                    Program.Log("immersive: controller asked for in " + part.ElapsedMilliseconds + " ms");
                    var made = await making;
                    Program.Log("immersive: controller there after " + part.ElapsedMilliseconds + " ms");
                    part.Restart();
                    if (form == null || quitting) { made.Close(); return; }
                    controller = made;
                    // See-through until the page draws: the window's own background (the
                    // screen's picture) shows where the page draws nothing.
                    controller.DefaultBackgroundColor = Color.Transparent;
                    controller.Bounds = form.ClientRectangle;
                    controller.IsVisible = false;
                    web = controller.CoreWebView2;
                    var settings = web.Settings;
                    settings.AreDefaultContextMenusEnabled = false;
                    settings.AreDevToolsEnabled = false;
                    settings.AreBrowserAcceleratorKeysEnabled = false;
                    settings.IsZoomControlEnabled = false;
                    settings.IsPinchZoomEnabled = false;
                    settings.IsStatusBarEnabled = false;
                    settings.IsSwipeNavigationEnabled = false;
                    settings.IsGeneralAutofillEnabled = false;
                    settings.IsPasswordAutosaveEnabled = false;
                    settings.AreDefaultScriptDialogsEnabled = false;
                    settings.AreHostObjectsAllowed = false;
                    web.AddWebResourceRequestedFilter(Origin + "*", CoreWebView2WebResourceContext.All);
                    web.WebResourceRequested += OnRequest;
                    web.WebMessageReceived += OnMessage;
                    // Nothing leaves the page: links and new windows go nowhere.
                    web.NewWindowRequested += (s, e) => { e.Handled = true; };
                    web.NavigationStarting += (s, e) => { if (!e.Uri.StartsWith(Origin, StringComparison.OrdinalIgnoreCase)) e.Cancel = true; };
                    web.ProcessFailed += (s, e) =>
                    {
                        Program.Log("immersive: page process failed (" + e.ProcessFailedKind + ")");
                        if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited
                            || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited
                            || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                        {
                            Goal = false;
                            Hide();
                            Release();
                        }
                    };
                    web.Navigate(Origin + "index.html");
                    Program.Log("immersive: set up in " + part.ElapsedMilliseconds + " ms");
                }
                catch (WebView2RuntimeNotFoundException)
                {
                    bool asked = Goal;
                    runtimeMissing = true;
                    GiveUp("the WebView2 runtime isn't installed");
                    if (!asked) return; // only warming up: say so when it's opened
                    var answer = MessageBox.Show("Full screen music needs the Microsoft Edge WebView2 Runtime, which isn't installed. Open the download page?",
                        "WinNotch", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                    if (answer == DialogResult.Yes)
                        try { System.Diagnostics.Process.Start("https://go.microsoft.com/fwlink/p/?LinkId=2124703"); } catch { }
                }
                catch (Exception ex)
                {
                    GiveUp(ex.Message);
                }
                finally { starting = false; }
            }

            void GiveUp(string why)
            {
                Program.Log("immersive: can't start: " + why);
                failed = true;
                Goal = false;
                o.immersiveUp = false;
                if (shot != null) { shot.Dispose(); shot = null; }
            }

            static bool runtimeMissing;

            /// The music view is showing: have the page loaded (hidden) in case it's opened.
            public void Warm()
            {
                if (shown || o.immersiveUp) return;
                if (!pageReady && !runtimeMissing) Start();
                idle.Stop();
                idle.Start();
            }

            /// After a while closed, and no song playing: the browser and its memory go; the next open starts it again.
            void Release()
            {
                if (shown) return;
                pageReady = false;
                if (controller != null) { try { controller.Close(); } catch { } }
                controller = null;
                web = null;
                env = null;
                if (form != null) { quitting = true; form.Dispose(); quitting = false; }
                form = null;
                coverPng = null;
                coverOf = null;
                coverPacking = null;
                ForgetSent();
                Program.Log("immersive: page released");
            }

            void ForgetSent()
            {
                trackSent = null;
                lyricsSent = null;
                lyricsSentOnce = false;
                visSent = (VisualizerStyle)(-1);
            }

            public void Open(Rectangle from, float radius)
            {
                if (o.immersiveUp && Goal) { if (shown) Activate(); return; }
                fromPx = from;
                fromRadius = radius;
                idle.Stop();
                hideLate.Stop();
                openWatch.Restart();
                if (!o.immersiveUp)
                {
                    // What's on the screen now, under it as it grows (and shrinks back), without
                    // the notch: the notch stays on top all along and changes meanwhile (the music
                    // view folds away), so a picture of it would show beside it, and go with a
                    // jump when the window hides.
                    if (shot != null) shot.Dispose();
                    bool unseen = Native.SetWindowDisplayAffinity(o.Handle, 0x11); // WDA_EXCLUDEFROMCAPTURE
                    if (unseen) Native.DwmFlush();
                    shot = Program.Script != null ? o.ScriptBackdrop() : Capture(o.screen);
                    if (unseen) Native.SetWindowDisplayAffinity(o.Handle, 0);
                    if (Program.Debug && shot != null)
                        Program.Log("immersive: screen taken in " + openWatch.ElapsedMilliseconds + " ms; notch in it: " + (unseen ? "left out" : "can't leave it out")
                            + ", its place " + BlackShare(shot, o.NotchInScreen()).ToString("0.00", CultureInfo.InvariantCulture) + " black");
                }
                // (Otherwise it's still shrinking away: it grows back from where it is.)
                Goal = true;
                o.immersiveUp = true;
                failed = false;
                if (!pageReady) { Start(); return; } // shown once the page says it's ready
                if (!shown) Show();
                else
                {
                    Activate();
                    Post("{\"type\":\"open\"," + RectJson("from", fromPx) + ",\"radius\":" + Num(fromRadius) + "}");
                }
            }

            /// Playing a script: the window's shown at once, under everything, with the made-up
            /// desktop's picture, so it's filmed from before it opens (ffmpeg takes a moment to start).
            void Prestage()
            {
                if (form == null || form.Visible) return;
                form.Shot = o.ScriptBackdrop();
                var r = o.screen;
                Native.SetWindowPos(form.Handle, new IntPtr(1), r.X, r.Y, r.Width, r.Height, 0x0010 | 0x0040); // HWND_BOTTOM, SWP_NOACTIVATE | SWP_SHOWWINDOW
                form.Invalidate();
                o.ScriptStageReady(form);
            }

            /// The window over the screen, the page told to grow out of the notch.
            void Show()
            {
                long before = openWatch.ElapsedMilliseconds;
                form.Shot = shot;
                var r = o.screen;
                form.Invalidate();
                Native.SetWindowPos(form.Handle, IntPtr.Zero, r.X, r.Y, r.Width, r.Height, 0x0004 | 0x0010);
                form.Show();
                form.Update();
                long painted = openWatch.ElapsedMilliseconds;
                form.TopMost = true;
                form.Activate();
                controller.Bounds = form.ClientRectangle;
                controller.IsVisible = true;
                try { controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); } catch { }
                o.KeepNotchOnTop();
                shown = true;
                o.ScriptWindow("stage", true, r);
                if (Program.Debug)
                    Program.Log("immersive: shown " + before + " ms after the click; the window painted in " + (painted - before)
                        + " ms, up in " + (openWatch.ElapsedMilliseconds - before) + " ms");
                Pump();
                Post("{\"type\":\"open\"," + RectJson("from", fromPx)
                    + ",\"radius\":" + Num(fromRadius)
                    + ",\"look\":\"" + look + "\"}");
            }

            void Activate()
            {
                form.TopMost = true;
                form.Activate();
                try { controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); } catch { }
                o.KeepNotchOnTop();
            }

            public void Close(Rectangle to)
            {
                Goal = false;
                fromPx = to;
                if (!shown) { Hide(); return; } // never got as far as showing
                Post("{\"type\":\"close\"," + RectJson("to", to) + ",\"radius\":" + Num(NotchBottom * o.displayScale) + "}");
                hideLate.Start();
            }

            /// Back in the notch: the window goes, the page stays loaded a while.
            void Hide()
            {
                hideLate.Stop();
                if (form != null && shown)
                {
                    if (controller != null) controller.IsVisible = false;
                    form.Hide();
                    form.Shot = null;
                }
                if (shown) o.ScriptWindow("stage", false, Rectangle.Empty);
                shown = false;
                if (shot != null) { shot.Dispose(); shot = null; }
                o.immersiveUp = false;
                if (o.seeking) o.EndSeek();
                idle.Start();
            }

            public void Shut()
            {
                quitting = true;
                idle.Stop();
                hideLate.Stop();
                shown = false;
                if (controller != null) { try { controller.Close(); } catch { } }
                controller = null;
                if (form != null) form.Dispose();
                form = null;
                o.immersiveUp = false;
            }

            static Bitmap Capture(Rectangle r)
            {
                try
                {
                    var bitmap = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppRgb);
                    using (var g = Graphics.FromImage(bitmap))
                        g.CopyFromScreen(r.X, r.Y, 0, 0, r.Size, CopyPixelOperation.SourceCopy);
                    return bitmap;
                }
                catch (Exception ex) { Program.Log("immersive: can't capture the screen: " + ex.Message); return null; }
            }

            /// How much of a part of the picture is pure black, as the notch is (for the log).
            static double BlackShare(Bitmap b, Rectangle r)
            {
                r.Intersect(new Rectangle(0, 0, b.Width, b.Height));
                if (r.Width <= 0 || r.Height <= 0) return 0;
                var data = b.LockBits(r, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                try
                {
                    var row = new int[r.Width];
                    long black = 0;
                    for (int y = 0; y < r.Height; y++)
                    {
                        Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), row, 0, r.Width);
                        foreach (int px in row) if ((px & 0xFFFFFF) == 0) black++;
                    }
                    return (double)black / ((long)r.Width * r.Height);
                }
                finally { b.UnlockBits(data); }
            }

            public async void SavePage(string path)
            {
                if (controller == null || !shown) return;
                try
                {
                    using (var file = File.Create(path))
                        await controller.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, file);
                    Program.Log("immersive: saved the page (" + look + ") to " + path);
                }
                catch (Exception ex) { Program.Log("immersive: can't save the page: " + ex.Message); }
            }

            public void NextLook()
            {
                SetLook((LyricLook)(((int)look + 1) % Enum.GetValues(typeof(LyricLook)).Length));
            }

            /// A look picked from the page's menu (by name); anything unknown changes nothing.
            void SetLook(string name)
            {
                LyricLook picked;
                if (Enum.TryParse(name ?? "", out picked) && Enum.IsDefined(typeof(LyricLook), picked)) SetLook(picked);
            }

            void SetLook(LyricLook next)
            {
                look = next;
                Settings.Set("immersiveLook", look.ToString());
                Program.Log("immersive: lyrics " + look);
                Post("{\"type\":\"look\",\"look\":\"" + look + "\"}");
            }

            // MARK: Talking to the page

            void Post(string message)
            {
                if (web == null || !pageReady) return;
                try { web.PostWebMessageAsJson(message); } catch (Exception ex) { Program.Log("immersive: post: " + ex.Message); }
            }

            void OnRequest(object sender, CoreWebView2WebResourceRequestedEventArgs e)
            {
                string path = new Uri(e.Request.Uri).AbsolutePath.TrimStart('/');
                byte[] body = null;
                string type = "text/plain";
                try
                {
                    var exe = Assembly.GetExecutingAssembly();
                    if (path == "index.html" || path == "") { body = WebViewParts.Resource(exe, "Immersive.index.html"); type = "text/html; charset=utf-8"; }
                    else if (path == "app.js") { body = WebViewParts.Resource(exe, "Immersive.app.js"); type = "text/javascript; charset=utf-8"; }
                    else if (coverPng != null && path == "cover/" + coverSerial) { body = coverPng; type = "image/png"; }
                }
                catch (Exception ex) { Program.Log("immersive: serving " + path + ": " + ex.Message); }
                if (body == null)
                {
                    e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", "");
                    return;
                }
                e.Response = env.CreateWebResourceResponse(new MemoryStream(body), 200, "OK",
                    "Content-Type: " + type + "\r\nCache-Control: no-store\r\nContent-Security-Policy: default-src 'self' 'unsafe-inline' data: blob:");
            }

            void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
            {
                Dictionary<string, object> m;
                try { m = json.Deserialize<Dictionary<string, object>>(e.TryGetWebMessageAsString()); }
                catch { return; }
                object typeObject;
                if (m == null || !m.TryGetValue("type", out typeObject)) return;
                var np = o.NowPlaying;
                switch (typeObject as string)
                {
                    case "ready":
                        pageReady = true;
                        ForgetSent();
                        Program.Log("immersive: page ready");
                        o.SendSongAhead();
                        if (Program.Script != null && !shown) Prestage();
                        if (Goal && o.immersiveUp && !shown && !failed) Show();
                        break;
                    case "hidden":
                        if (!Goal) Hide();
                        break;
                    case "close": o.CloseImmersive(); break;
                    case "toggle": if (np != null) o.TogglePlay(np); break;
                    case "prev": if (np != null && np.CanPrevious) o.media.Previous(np.Id); break;
                    case "next": if (np != null && np.CanNext) o.media.Next(np.Id); break;
                    case "seek": SeekTo(Number(m, "t")); break;
                    case "skip": if (np != null) SeekTo(np.PositionNow.TotalSeconds + Number(m, "d")); break;
                    case "look":
                        object name;
                        if (m.TryGetValue("look", out name)) SetLook(name as string); else NextLook();
                        break;
                    case "vis": o.CycleVisualizer(); o.visNameUntil = o.Now + 1.4; break;
                    case "log":
                        object text;
                        if (m.TryGetValue("msg", out text)) Program.Log("immersive: " + text);
                        break;
                }
            }

            static double Number(Dictionary<string, object> m, string key)
            {
                object v;
                if (!m.TryGetValue(key, out v) || v == null) return 0;
                try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return 0; }
            }

            void SeekTo(double seconds)
            {
                var np = o.NowPlaying;
                // Whenever there's a length, as in the music view: some players (QQ Music) say
                // they can't seek and then do.
                if (np == null || np.Duration <= TimeSpan.Zero) return;
                o.seekSource = np;
                o.seekFraction = (float)Math.Max(0, Math.Min(1, seconds / np.Duration.TotalSeconds));
                o.EndSeek();
            }

            /// While the page waits hidden: the song and its lyrics, as they change.
            public void Preload()
            {
                if (shown || !pageReady || web == null) return;
                var np = o.NowPlaying;
                SendTrack(np);
                SendLyrics(np);
            }

            /// Every media frame while up: what changed since last time, and where the song is.
            public void Pump()
            {
                if (!shown || !pageReady) return;
                var np = o.NowPlaying;
                SendTrack(np);
                SendLyrics(np);
                if (o.visualizer != visSent)
                {
                    visSent = o.visualizer;
                    Post("{\"type\":\"vis\",\"style\":\"" + visSent + "\"}");
                }
                var b = new StringBuilder(900);
                b.Append("{\"type\":\"tick\"");
                if (np != null && np.HasTrack)
                {
                    b.Append(",\"pos\":").Append(Num(np.PositionNow.TotalSeconds));
                    b.Append(",\"dur\":").Append(Num(np.Duration.TotalSeconds));
                    b.Append(",\"playing\":").Append(np.Playing ? "true" : "false");
                    b.Append(",\"rate\":").Append(Num(np.Rate));
                }
                if (o.seeking || o.Now < o.seekShownUntil) b.Append(",\"seek\":").Append(Num(o.seekFraction));
                if (o.visualizer != VisualizerStyle.Off)
                {
                    b.Append(",\"bands\":[");
                    for (int i = 0; i < Spectrum.Bands; i++)
                    {
                        if (i > 0) b.Append(',');
                        b.Append(Num(Math.Round(o.visLevel[i], 3)));
                    }
                    b.Append(']');
                    if (o.visualizer == VisualizerStyle.Scope)
                    {
                        // Every other point: the line is already smooth at that spacing.
                        const int n = Spectrum.WaveLength / 2;
                        b.Append(",\"wave\":[");
                        for (int i = 0; i < n; i++)
                        {
                            if (i > 0) b.Append(',');
                            b.Append(Num(Math.Round(o.visWave[i * 2], 3)));
                        }
                        b.Append(']');
                    }
                }
                b.Append('}');
                Post(b.ToString());
            }

            Task<byte[]> coverPacking;

            static Task<byte[]> PackCover(Bitmap copy)
            {
                return Task.Run(() =>
                {
                    try
                    {
                        using (copy)
                        using (var stream = new MemoryStream())
                        {
                            copy.Save(stream, ImageFormat.Png);
                            return stream.ToArray();
                        }
                    }
                    catch { return null; }
                });
            }

            void SendTrack(MediaSource np)
            {
                bool has = np != null && np.HasTrack;
                Bitmap art = has ? np.Art : null;
                if (art != coverOf)
                {
                    coverOf = art;
                    coverPng = null;
                    coverSerial++;
                    // Packed in the background, a copy (a picture can't be used by two at once).
                    coverPacking = art == null ? null : PackCover(new Bitmap(art));
                }
                if (coverPacking != null)
                {
                    if (!coverPacking.IsCompleted) return; // the song's sent with its cover, next time
                    coverPng = coverPacking.Result;
                    coverPacking = null;
                }
                var c = np != null ? np.Accent : Color.FromArgb(70, 155, 255);
                var b = new StringBuilder(400);
                b.Append("{\"type\":\"track\",\"has\":").Append(has ? "true" : "false");
                if (np != null)
                {
                    b.Append(",\"title\":").Append(json.Serialize(np.Title ?? ""));
                    b.Append(",\"artist\":").Append(json.Serialize(np.Artist ?? ""));
                    b.Append(",\"album\":").Append(json.Serialize(np.Album ?? ""));
                    b.Append(",\"app\":").Append(json.Serialize(np.AppName ?? ""));
                    b.Append(",\"canPrev\":").Append(np.CanPrevious ? "true" : "false");
                    b.Append(",\"canNext\":").Append(np.CanNext ? "true" : "false");
                    b.Append(",\"canPlay\":").Append(np.CanPlayPause ? "true" : "false");
                    b.Append(",\"canSeek\":").Append(np.CanSeek || np.Duration > TimeSpan.Zero ? "true" : "false");
                }
                b.Append(",\"cover\":").Append(coverPng != null ? "\"" + Origin + "cover/" + coverSerial + "\"" : "null");
                b.Append(",\"accent\":[").Append(c.R).Append(',').Append(c.G).Append(',').Append(c.B).Append("]}");
                string message = b.ToString();
                if (message == trackSent) return;
                trackSent = message;
                Post(message);
            }

            void SendLyrics(MediaSource np)
            {
                var lines = np != null && np.HasTrack ? o.ShownLyrics : null;
                if (lyricsSentOnce && lines == lyricsSent) return;
                lyricsSentOnce = true;
                lyricsSent = lines;
                var b = new StringBuilder(4096);
                b.Append("{\"type\":\"lyrics\",\"lines\":");
                if (lines == null) b.Append("null");
                else
                {
                    b.Append('[');
                    for (int i = 0; i < lines.Length; i++)
                    {
                        if (i > 0) b.Append(',');
                        // [time, text] or, timed word by word,
                        // [time, text, end, [[start, end, word], …], backing words or null, translation or null, duet]
                        var line = lines[i];
                        b.Append('[').Append(Num(line.Time)).Append(',').Append(json.Serialize(line.Text ?? ""));
                        if (line.Words != null)
                        {
                            b.Append(',').Append(Num(line.End)).Append(',');
                            AppendWords(b, line.Words);
                            b.Append(',');
                            if (line.Background != null) AppendWords(b, line.Background); else b.Append("null");
                            b.Append(',').Append(line.Translation != null ? json.Serialize(line.Translation) : "null");
                            b.Append(',').Append(line.Duet ? "true" : "false");
                        }
                        b.Append(']');
                    }
                    b.Append(']');
                }
                b.Append('}');
                Post(b.ToString());
            }

            void AppendWords(StringBuilder b, LyricWord[] words)
            {
                b.Append('[');
                for (int k = 0; k < words.Length; k++)
                {
                    if (k > 0) b.Append(',');
                    b.Append('[').Append(Num(words[k].Start)).Append(',').Append(Num(words[k].End)).Append(',').Append(json.Serialize(words[k].Text)).Append(']');
                }
                b.Append(']');
            }

            static string RectJson(string name, Rectangle r)
            {
                return "\"" + name + "\":[" + r.X + "," + r.Y + "," + r.Width + "," + r.Height + "]";
            }

            static string Num(double v)
            {
                if (double.IsNaN(v) || double.IsInfinity(v)) v = 0;
                return v.ToString("0.####", CultureInfo.InvariantCulture);
            }
        }
    }
}
