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
            };
            var result = new LyricLine[lines.Length];
            for (int i = 0; i < lines.Length; i++) result[i] = new LyricLine { Time = 80 + i * 3.2, Text = lines[i] };
            return result;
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
