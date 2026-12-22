// Getting ready while nothing moves, so the first time a page or a window opens is as smooth as
// the tenth: the code is compiled in the background (.NET compiles each method the first time
// it runs, up to 50 ms of it in the first frames of opening the music view), every page is drawn
// once out of sight, and the settings window and the terminal are made before they're asked for.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Forms;

namespace WinNotch
{
    sealed partial class NotchWindow
    {
        System.Windows.Forms.Timer readyTimer;
        readonly Queue<Action> readySteps = new Queue<Action>();

        /// A new song's lyrics (and cover): measured and drawn once before the music view opens.
        void GetSongReady()
        {
            if (readyTimer == null) return;
            readySteps.Enqueue(() => DrawUnseen((x0, w, h, rt) => DrawMusicPanel(MusicArea(x0, w, h, rt), 1, false)));
            readySteps.Enqueue(WarmForSong);
            SendSongAhead();
        }

        /// The song and its cover handed to the page, at rest too (the cover is packed in the
        /// background first, so more than one try).
        void SendSongAhead()
        {
            if (readyTimer == null) return;
            for (int i = 0; i < 3; i++) readySteps.Enqueue(PreloadPage);
            readyTimer.Start();
        }

        /// While a song plays, the full screen page is loaded and stays so. Starting its browser
        /// holds up this thread for about 100 ms: a pause in the music view, if done once that's open.
        bool SongWantsPage { get { var now = NowPlaying; return now != null && now.Playing && !covered; } }

        void WarmForSong()
        {
            if (SongWantsPage && WebViewParts.Prepare()) WarmImmersiveView();
        }

        void GetReady()
        {
            var worker = new Thread(CompileAll) { IsBackground = true, Name = "WinNotch compile", Priority = ThreadPriority.BelowNormal };
            worker.Start();

            var steps = readySteps;
            Action<Action<float, float, float, float>> page = draw => steps.Enqueue(() => DrawUnseen(draw));
            page((x0, w, h, rt) => DrawDetail(x0, w, h, rt, 1));
            page((x0, w, h, rt) => DrawMusicPanel(MusicArea(x0, w, h, rt), 1, false));
            page((x0, w, h, rt) => DrawTimer(x0, w, h, rt, 1));
            page((x0, w, h, rt) => DrawAgents(x0, w, h, rt, 1));
            page((x0, w, h, rt) => DrawMixer(x0, w, h, rt, 1));
            page((x0, w, h, rt) => DrawShelf(x0, w, h, rt, 1));
            steps.Enqueue(() => { if (terminal == null) { NewTerminal(); terminal.MakeReady(displayScale); } });
            steps.Enqueue(() => { if (settingsWindow == null) settingsWindow = new SettingsWindow(this); });
            for (int i = 0; i < SettingsWindow.PageCount; i++)
            {
                int index = i;
                steps.Enqueue(() => { if (settingsWindow != null && !settingsWindow.IsDisposed && !settingsWindow.Visible) settingsWindow.MakeReady(index); });
            }

            steps.Enqueue(() => { if (WebViewParts.Prepare()) MakeImmersive(); });
            steps.Enqueue(WarmForSong);

            readyTimer = new System.Windows.Forms.Timer { Interval = 150 };
            readyTimer.Tick += delegate
            {
                // Only while nothing's moving, nor about to.
                if (animating || liveFrames || dTarget > 0.5 || hoverSince >= 0 || hovering || pressing || immersiveUp || gfx == null) return;
                if (steps.Count == 0) { readyTimer.Stop(); return; }
                long began = Stopwatch.GetTimestamp();
                try { steps.Dequeue()(); }
                catch (Exception e) { Program.Log("ready: " + e.Message); }
                if (Program.Debug) Program.Log(string.Format(English, "ready: a step in {0:F1} ms, {1} left", (Stopwatch.GetTimestamp() - began) * 1000.0 / Stopwatch.Frequency, steps.Count));
            };
            readyTimer.Start();
        }

        /// A page drawn into the page layer, which nobody sees while none is open.
        void DrawUnseen(Action<float, float, float, float> draw)
        {
            float s = scale, w = Math.Max(detailWTarget, MusicVisW) * s;
            var hits = new List<KeyValuePair<RectangleF, Action<PointF>>>(detailHits);
            var names = new List<string>(detailHitNames);
            DrawInto(pageLayer, new Rectangle(0, 0, canvasW, canvasH), Pass.All, () => draw((canvasW - w) / 2f, w, (NotchH + DetailHeight) * s, NotchTop * s));
            pageLayer.Key = null; // to be drawn again when it's opened
            cardLayers.Clear();
            ClearHits();
            UseHits(hits, names);
        }

        static void CompileAll()
        {
            var watch = Stopwatch.StartNew();
            int count = 0;
            try
            {
                // The full screen view's code needs the WebView2 parts in place (looked for before
                // they are, they'd stay missing).
                if (WebViewParts.Prepare()) foreach (var type in Assembly.GetExecutingAssembly().GetTypes()) count += Compile(type);
                else count = Compile(typeof(NotchWindow)) + Compile(typeof(SettingsWindow)) + Compile(typeof(QuickTerminal));
            }
            catch (Exception e) { Program.Log("ready: " + e.Message); }
            Program.Log("ready: " + count + " methods compiled in " + watch.ElapsedMilliseconds + " ms");
        }

        static int Compile(Type type)
        {
            if (type.ContainsGenericParameters || type.IsInterface) return 0;
            int count = 0;
            const BindingFlags own = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var methods = new List<MethodBase>(type.GetMethods(own));
            methods.AddRange(type.GetConstructors(own));
            foreach (var method in methods)
            {
                if (method.IsAbstract || method.ContainsGenericParameters || (method.Attributes & MethodAttributes.PinvokeImpl) != 0) continue;
                try { RuntimeHelpers.PrepareMethod(method.MethodHandle); count++; }
                catch { } // compiled when it runs, as ever
            }
            return count;
        }
    }
}
