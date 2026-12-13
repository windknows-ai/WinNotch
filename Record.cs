// --record DIR [seconds]: saves every frame the notch draws, as it would appear on screen with
// nothing behind it, to DIR as PNGs named by the millisecond they were drawn at (f0001234.png),
// then exits after the given seconds (default 12). For making videos of WinNotch: only the
// notch is captured, never the desktop behind it. Frames are copied on the UI thread and
// written on a background one, so recording doesn't slow the animation down.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace WinNotch
{
    sealed partial class NotchWindow
    {
        /// The captured box, in pixels: centered on the canvas, from its top.
        const int RecordW = 2000, RecordH = 600;

        double recordStart = -1;
        BlockingCollection<KeyValuePair<int, byte[]>> recordQueue;
        Thread recordWriter;

        /// From Push: copies the frame just shown.
        void CaptureFrame()
        {
            if (recordStart < 0)
            {
                recordStart = Now;
                Directory.CreateDirectory(Program.RecordDir);
                recordQueue = new BlockingCollection<KeyValuePair<int, byte[]>>(400);
                recordWriter = new Thread(WriteFrames) { IsBackground = false, Name = "record" };
                recordWriter.Start();
                var stop = new System.Windows.Forms.Timer { Interval = (int)(Program.RecordSeconds * 1000) };
                stop.Tick += delegate
                {
                    stop.Stop();
                    recordQueue.CompleteAdding();
                    recordWriter.Join();
                    Program.Log("record: done");
                    Application.Exit();
                };
                stop.Start();
            }
            if (recordQueue.IsAddingCompleted) return;
            int ms = (int)Math.Round((Now - recordStart) * 1000);
            var frame = new byte[RecordW * RecordH * 4];
            int left = (canvasW - RecordW) / 2; // canvas x of the box's left edge (may be negative)
            int srcX = Math.Max(0, left), dstX = srcX - left;
            int width = Math.Min(canvasW, left + RecordW) - srcX;
            int rows = Math.Min(canvasH, RecordH);
            if (width > 0)
                for (int y = 0; y < rows; y++)
                    Marshal.Copy(new IntPtr(dibBits.ToInt64() + ((long)y * canvasW + srcX) * 4), frame, (y * RecordW + dstX) * 4, width * 4);
            recordQueue.Add(new KeyValuePair<int, byte[]>(ms, frame));
        }

        void WriteFrames()
        {
            foreach (var item in recordQueue.GetConsumingEnumerable())
            {
                var handle = GCHandle.Alloc(item.Value, GCHandleType.Pinned);
                try
                {
                    using (var premultiplied = new Bitmap(RecordW, RecordH, RecordW * 4, PixelFormat.Format32bppPArgb, handle.AddrOfPinnedObject()))
                    using (var image = premultiplied.Clone(new Rectangle(0, 0, RecordW, RecordH), PixelFormat.Format32bppArgb))
                        image.Save(Path.Combine(Program.RecordDir, "f" + item.Key.ToString("0000000") + ".png"), ImageFormat.Png);
                }
                finally { handle.Free(); }
            }
        }

        string layoutDumped;

        /// With --debug, after each frame: where the clickable parts are, in screen pixels, in
        /// %TEMP%\winnotch-layout.txt (rewritten when they move), for scripts that drive the
        /// pointer for videos. One per line: "card Media 1720 160", "hit immersive 2300 63",
        /// "header DrawMedia 1900 20" (named for what drew it).
        void DumpLayout()
        {
            string text = LayoutText();
            if (text == layoutDumped) return;
            layoutDumped = text;
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "winnotch-layout.txt"), text); } catch { }
        }

        /// The clickable parts, in screen pixels, a line each: "card Media 1720 160".
        string LayoutText()
        {
            var b = new System.Text.StringBuilder();
            foreach (var card in cardRects)
                b.Append("card ").Append(card.Key).Append(' ').Append(origin.X + (int)(card.Value.X + card.Value.Width / 2))
                    .Append(' ').Append(origin.Y + (int)(card.Value.Y + card.Value.Height / 2)).Append('\n');
            foreach (string named in detailHitNames)
            {
                int at = named.LastIndexOf('@'), comma = named.LastIndexOf(',');
                if (at < 0 || comma < at) continue;
                b.Append("hit ").Append(named.Substring(0, at)).Append(' ')
                    .Append(origin.X + int.Parse(named.Substring(at + 1, comma - at - 1))).Append(' ')
                    .Append(origin.Y + int.Parse(named.Substring(comma + 1))).Append('\n');
            }
            foreach (var hit in headerHits)
            {
                string by = hit.Value.Method.Name;
                int open = by.IndexOf('<'), close = by.IndexOf('>');
                if (open >= 0 && close > open) by = by.Substring(open + 1, close - open - 1);
                b.Append("header ").Append(by).Append(' ').Append(origin.X + (int)(hit.Key.X + hit.Key.Width / 2))
                    .Append(' ').Append(origin.Y + (int)(hit.Key.Y + hit.Key.Height / 2)).Append('\n');
            }
            return b.ToString();
        }

        // MARK: Demo material for videos

        /// Lyrics for the made-up demo song (written for WinNotch), so the music view can show
        /// them in screenshots and videos without looking anything up.
        static LyricLine[] DemoLyrics()
        {
            string[] lines =
            {
                "Streetlights falling into rain", "Every window a different song", "We take the long way past the bridge",
                "And let the city hum along", "Turn it up, the night is ours", "Neon fading into stars",
                "Hold the moment, don't let go", "Drive until the sky is gold",
                "Radio static, half a tune", "Your hand out the window catching air", "Every signal turning green",
                "Like the whole town knows we're there", "Past the diner, past the pier", "Headlights painting silver lines",
                "Nothing waiting, nowhere near", "Only you and borrowed time",
                "Turn it up, the night is ours", "Neon fading into stars", "Hold the moment, don't let go",
                "Drive until the sky is gold", "Morning's coming, let it wait", "One more mile and one more song",
                "Streetlights fading into day", "Keep on driving, keep it on",
            };
            // Timed word by word, as the AMLL database's are: the words over about 2.4 s, the
            // last one held; one line with a backing vocal.
            var result = new LyricLine[lines.Length];
            for (int i = 0; i < lines.Length; i++)
            {
                double start = 80 + i * 3.2;
                string[] parts = lines[i].Split(' ');
                var words = new LyricWord[parts.Length];
                double at = start;
                for (int k = 0; k < parts.Length; k++)
                {
                    double length = k == parts.Length - 1 ? 0.75 : 1.65 / Math.Max(1, parts.Length - 1);
                    words[k] = new LyricWord { Start = at, End = at + length, Text = parts[k] + (k < parts.Length - 1 ? " " : "") };
                    at += length;
                }
                result[i] = new LyricLine { Time = start, End = at, Text = lines[i], Words = words };
            }
            result[4].Background = new[]
            {
                new LyricWord { Start = 93.6, End = 94.2, Text = "the night " },
                new LyricWord { Start = 94.2, End = 95.0, Text = "is ours" },
            };
            return result;
        }

        // MARK: Tours

        bool demoDrag; // a made-up drag of files over the notch (the real one ends with the button)

        /// One-shot: runs `step` this many seconds after launch.
        void At(double seconds, Action step)
        {
            var timer = new System.Windows.Forms.Timer { Interval = Math.Max(1, (int)((seconds - Now) * 1000)) };
            timer.Tick += delegate { timer.Stop(); timer.Dispose(); step(); Render(); };
            timer.Start();
        }

        /// --tour: a few seconds of use, scripted, for videos.
        ///   grow:  (with --hover) once the charts are open, the Now Playing card grows into the
        ///          music view, then the visualizer goes through some styles.
        ///   shelf: (with --hover) files are dragged over the notch and dropped on the shelf, twice;
        ///          the files are the ones in the folder given after it.
        ///   modes: the modes shortcut, pressed every few seconds, with a popup in the island.
        ///   immersive: (with --music) the music view goes full screen, goes through every
        ///          look (back to the first), and goes back after the seconds given after it
        ///          (default 12).
        void StartTour(string name)
        {
            if (name == "grow")
            {
                At(6.2, ExpandMusic);
                foreach (double t in new[] { 9.0, 10.8, 12.6 })
                    At(t, () => { CycleVisualizer(); visNameUntil = Now + 1.4; });
            }
            else if (name == "shelf")
            {
                shelf.Clear(); // this run's own files only
                var files = Program.TourArg != null && Directory.Exists(Program.TourArg) ? Directory.GetFiles(Program.TourArg) : new string[0];
                Array.Sort(files);
                int half = (files.Length + 1) / 2;
                At(1.7, () => { demoDrag = true; SetFileDragOver(true); });
                At(3.3, () => DemoDrop(files, 0, half));
                At(5.0, () => { demoDrag = true; SetFileDragOver(true); });
                At(6.6, () => DemoDrop(files, half, files.Length - half));
            }
            else if (name == "modes")
            {
                foreach (double t in new[] { 1.5, 4.5, 7.5, 10.5 }) At(t, CycleMode);
                At(2.9, () => ShowTestActivity("volume"));
            }
            else if (name == "interact")
            {
                // A test of the interactive popups, with a made-up pointer: the image given is
                // shown as a screenshot, pointed at (it should stay past its 5 s), kept on the
                // shelf; then the volume popup is clicked, which opens the mixer.
                string image = Program.TourArg;
                At(1.5, () => { if (image != null) ShowScreenshot(image, Thumbnail(image, (int)Math.Round(52 * scale))); });
                At(2.0, () => testPointer = new Point(origin.X + canvasW / 2 - (int)(60 * scale), screen.Y + (int)(12 * scale)));
                At(8.0, () => Program.Log("tour: screenshot still up after 6 s pointed at: " + (activity != null && activity.Key == "screenshot")));
                At(8.3, () => ClickActivityHit(0));
                At(9.0, () => { Program.Log("tour: on the shelf: " + shelf.Contains(image)); testPointer = null; });
                At(11.0, () => ShowTestActivity("volume"));
                At(11.3, () => testPointer = new Point(origin.X + canvasW / 2 - (int)(80 * scale), screen.Y + (int)(12 * scale)));
                At(11.8, () => ClickActivityHit(0));
                At(14.0, () => Program.Log("tour: mixer open: " + MixerOpen));
                At(16.0, () => testPointer = null);
            }
            else if (name == "agents")
            {
                // Made-up sessions (Claude Code and Codex at work, one waiting, one done), then
                // the page with them, opened as a click on the header would.
                At(1.0, () => { agents.AddDemo(); UpdateTargetWidth(); agentSpin.Start(); StartAnimation(); });
                At(3.0, () => OpenAgents(true));
            }
            else if (name == "immersive")
            {
                double back;
                if (!double.TryParse(Program.TourArg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out back)) back = 12;
                At(3.2, OpenImmersive);
                // Every look in turn, back to the first just before it goes.
                int looks = Enum.GetValues(typeof(LyricLook)).Length;
                for (int k = 1; k < looks; k++) At(3.2 + back * k / looks, CycleImmersiveLook);
                // With --debug, each look is saved as a picture of the page, just before the next.
                if (Program.Debug)
                    for (int k = 0; k < looks; k++)
                    {
                        string path = Path.Combine(Path.GetTempPath(), "winnotch-look-" + k + ".png");
                        At(3.2 + back * (k + 1) / looks - 0.8, () => SaveImmersivePage(path));
                    }
                At(3.2 + back - 0.6, CycleImmersiveLook);
                At(3.2 + back, CloseImmersive);
                // With --debug, opened once more with the page already loaded, as it usually is
                // (the log says how each step of opening went).
                if (Program.Debug)
                {
                    At(3.2 + back + 2.5, OpenImmersive);
                    At(3.2 + back + 5, CloseImmersive);
                }
            }
        }

        Point? testPointer; // where Poll takes the pointer to be, while a tour says

        /// Presses and releases the middle of an interactive activity's clickable part (the
        /// first recorded one, when several are), as a click there would.
        void ClickActivityHit(int index)
        {
            if (index >= activityHits.Count) { Program.Log("tour: nothing to click"); return; }
            var rect = activityHits[index].Key;
            var args = new System.Windows.Forms.MouseEventArgs(System.Windows.Forms.MouseButtons.Left, 1,
                (int)(rect.X + Math.Min(12 * scale, rect.Width / 2)), (int)(rect.Y + rect.Height / 2), 0);
            OnPress(args);
            OnRelease(args);
        }

        void DemoDrop(string[] files, int first, int count)
        {
            demoDrag = false;
            SetFileDragOver(false);
            for (int i = first; i < first + count; i++)
                if (!shelf.Contains(files[i])) shelf.Add(files[i]);
            SaveShelf();
            if (!ShelfOpen) OpenShelf(false);
            StartAnimation();
        }

        /// --timer turn: turns the dial from 5 to 45 minutes as a hand would, then starts it.
        void TurnDialForDemo()
        {
            stopwatchMode = false;
            SetCustomMinutes(5);
            double start = Now;
            dialDragging = true;
            var turn = new System.Windows.Forms.Timer { Interval = 16 };
            turn.Tick += delegate
            {
                double t = Math.Min(1, (Now - start) / 1.8);
                double eased = t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
                SetCustomMinutes(5 + (int)Math.Round(40 * eased));
                if (t < 1) return;
                turn.Stop();
                dialDragging = false;
                var go = new System.Windows.Forms.Timer { Interval = 900 };
                go.Tick += delegate { go.Stop(); StartTimer(); };
                go.Start();
                Render();
            };
            turn.Start();
        }
    }
}
