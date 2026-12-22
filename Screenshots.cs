// Screenshots: when one is saved (Win+Shift+S, Print Screen, Win+Print Screen all save into the
// Screenshots folder), the notch shows it for a few seconds: a thumbnail and its name. Drag it
// out to drop the file anywhere (onto the notch itself to keep it on the shelf), click it to open
// it, or Keep to put it on the shelf. Pointing at it holds it there.

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace WinNotch
{
    sealed partial class NotchWindow
    {
        FileSystemWatcher screenshotWatcher;
        string shotPath;          // the screenshot shown
        bool shotPressing;
        Point shotPressPoint;
        DateTime lastShotAt;

        static string ScreenshotsFolder()
        {
            IntPtr path;
            var id = new Guid("b7bede81-df94-4682-a7d8-57a52620b86f"); // FOLDERID_Screenshots
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out path) != 0) return null;
            try { return Marshal.PtrToStringUni(path); }
            finally { Marshal.FreeCoTaskMem(path); }
        }

        void StartScreenshots(Action<Action> post)
        {
            string folder = ScreenshotsFolder();
            if (folder == null) { Program.Log("screenshots: no folder"); return; }
            folder = folder.TrimEnd('\\');
            // On a new computer the folder only appears with the first screenshot: until then,
            // watch the nearest folder above it that's there (Pictures), for files in it.
            string watched = folder;
            while (watched != null && !Directory.Exists(watched)) watched = Path.GetDirectoryName(watched);
            if (watched == null) { Program.Log("screenshots: no folder"); return; }
            bool below = !string.Equals(watched, folder, StringComparison.OrdinalIgnoreCase);
            try
            {
                screenshotWatcher = new FileSystemWatcher(watched) { NotifyFilter = NotifyFilters.FileName, IncludeSubdirectories = below };
                Action<string> seen = path =>
                {
                    if (below && !string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase)) return;
                    OnScreenshotFile(path, post);
                };
                screenshotWatcher.Created += (s, e) => seen(e.FullPath);
                screenshotWatcher.Renamed += (s, e) => seen(e.FullPath);
                screenshotWatcher.EnableRaisingEvents = true;
                Program.Log("screenshots: watching");
            }
            catch (Exception e) { Program.Log("screenshots: " + e.Message); }
        }

        void StopScreenshots()
        {
            if (screenshotWatcher == null) return;
            try { screenshotWatcher.EnableRaisingEvents = false; screenshotWatcher.Dispose(); } catch { }
            screenshotWatcher = null;
        }

        /// On the watcher's thread: wait for the file to be written, make the thumbnail, then show it.
        void OnScreenshotFile(string path, Action<Action> post)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".png" && ext != ".jpg" && ext != ".jpeg") return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                Bitmap thumb = null;
                for (int attempt = 0; attempt < 20 && thumb == null; attempt++)
                {
                    Thread.Sleep(100);
                    thumb = Thumbnail(path, (int)Math.Round(26 * scale) * 2);
                }
                if (thumb == null) return;
                post(() => ShowScreenshot(path, thumb));
            });
        }

        /// The image scaled to a height (read from a copy of its bytes: the file stays free).
        static Bitmap Thumbnail(string path, int height)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length == 0) return null;
                using (var stream = new MemoryStream(bytes))
                using (var image = Image.FromStream(stream))
                {
                    int width = Math.Max(1, (int)Math.Round(image.Width * (double)height / image.Height));
                    var thumb = new Bitmap(width, height);
                    using (var g = Graphics.FromImage(thumb))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(image, 0, 0, width, height);
                    }
                    return thumb;
                }
            }
            catch { return null; }
        }

        void ShowScreenshot(string path, Bitmap thumb)
        {
            if (!LiveOn(LiveKind.Screenshot)) return;
            // Some tools save twice in a moment (a temporary name, then the real one).
            if (path == shotPath && (DateTime.UtcNow - lastShotAt).TotalSeconds < 3) return;
            lastShotAt = DateTime.UtcNow;
            shotPath = path;
            Program.Log("screenshots: new " + thumb.Width + "x" + thumb.Height);
            ShowActivity(new Activity
            {
                Key = "screenshot", Priority = 2, Duration = 5, Width = 330, Interactive = true,
                Draw = (l, r, b, a) => DrawScreenshot(path, thumb, l, r, b, a),
            });
        }

        void DrawScreenshot(string path, Bitmap thumb, int l, int r, int b, float a)
        {
            float s = scale;
            // The thumbnail, rounded, at most a wide strip.
            float th = 24 * s, tw = Math.Min(46 * s, th * thumb.Width / thumb.Height);
            var rect = new RectangleF(l + 2 * s, (b - th) / 2f, tw, th);
            using (var clip = RoundRect(rect, 4 * s))
            {
                var old = cg.InterpolationMode;
                cg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                cg.SetClip(clip);
                // Cropped to the middle when it's wider than the strip.
                float sourceW = Math.Min(thumb.Width, thumb.Height * tw / th);
                using (var att = new System.Drawing.Imaging.ImageAttributes())
                {
                    att.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = path == draggingOut ? a * 0.3f : a });
                    cg.DrawImage(thumb, Rectangle.Round(rect), (thumb.Width - sourceW) / 2, 0, sourceW, thumb.Height, GraphicsUnit.Pixel, att);
                }
                cg.ResetClip();
                cg.InterpolationMode = old;
                using (var pen = new Pen(Gray(90, a), 1f)) cg.DrawPath(pen, clip);
            }
            int x = (int)Math.Round(rect.Right + 10 * s);

            // Keep, a quiet pill at the right: onto the shelf.
            string keep = "Keep";
            int keepW = Measure(keep, fontSmall) + (int)Math.Round(18 * s);
            var keepRect = new RectangleF(r - 2 * s - keepW, (b - 20 * s) / 2f, keepW, 20 * s);
            using (var pen = new Pen(Gray(70, a), 1f * s))
            using (var round = RoundRect(keepRect, 10 * s)) cg.DrawPath(pen, round);
            PutText(keep, fontSmall, 200, a, (int)Math.Round(keepRect.X + keepRect.Width / 2), (int)Math.Round(keepRect.Bottom), 0, true, (int)Math.Round(keepRect.Y));
            AddActivityHit(RectangleF.Inflate(keepRect, 4 * s, 6 * s), pt => KeepScreenshot(path));

            int room = (int)Math.Round(keepRect.X - 10 * s) - x;
            int titleEnd = PutText("Screenshot", fontValue, 255, a, x, b, -1, true);
            if (titleEnd + (int)Math.Round(8 * s) < x + room)
                PutText(Fit("Drag it out", fontLabel, x + room - titleEnd - (int)Math.Round(8 * s)), fontLabel, 158, a, titleEnd + (int)Math.Round(8 * s), b, -1, true);

            // The rest of it: press to drag out, or click to open.
            AddActivityHit(RectangleF.FromLTRB(l, 0, keepRect.X - 4 * s, b), pt => { shotPressing = true; shotPressPoint = Point.Round(pt); });
        }

        void KeepScreenshot(string path)
        {
            if (!File.Exists(path)) return;
            if (!shelf.Contains(path)) shelf.Add(path);
            while (shelf.Count > ShelfMost) shelf.RemoveAt(0);
            SaveShelf();
            Program.Log("screenshots: kept on the shelf");
            // The pointer is still on the popup: without this, the notch would open under it at
            // once, and "On the shelf" wait behind it.
            hovering = false;
            hoverBlocked = true;
            DismissActivity("screenshot");
            ShowMessage("screenshot-kept", "On the shelf", null, 1.4);
        }

        /// From OnPointerMove: a press on the screenshot that moves becomes a drag out of the notch.
        void OnShotPointerMove(Point point)
        {
            if (!shotPressing) return;
            if (Math.Abs(point.X - shotPressPoint.X) <= PressSlop && Math.Abs(point.Y - shotPressPoint.Y) <= PressSlop) return;
            shotPressing = false;
            string path = shotPath;
            if (path == null || !File.Exists(path)) return;
            Program.Log("screenshots: dragging out");
            // The thumbnail fades in the popup while the picture goes with the pointer.
            draggingOut = path;
            Render();
            Bitmap image;
            using (var big = Thumbnail(path, (int)Math.Round(120 * scale)))
                image = DragImage(big, (int)Math.Round(180 * scale), 8 * scale);
            var effect = DragOut(path, image);
            draggingOut = null;
            Program.Log("screenshots: dropped (" + effect + ")");
            // A move on the same drive is done by the target and reported as none: the file is gone.
            if (effect != DragDropEffects.None || !File.Exists(path)) DismissActivity("screenshot");
            Render();
        }

        /// From OnRelease: a press that didn't move opens it.
        void OnShotRelease()
        {
            if (!shotPressing) return;
            shotPressing = false;
            string path = shotPath;
            if (path == null || !File.Exists(path)) return;
            Program.Log("screenshots: open");
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (Exception e) { Program.Log("screenshots: " + e.Message); }
            DismissActivity("screenshot");
        }

        [DllImport("shell32.dll")]
        static extern int SHGetKnownFolderPath(ref Guid id, int flags, IntPtr token, out IntPtr path);
    }
}
