// The shelf: somewhere to keep files for a moment. Drag files onto the notch (or the bump) and
// it opens on the shelf; drop them and they stay there, as references (nothing is copied).
// Drag one out to drop it anywhere (copied or moved as the target decides), click it to open
// it, or remove it with its ×. While the shelf holds anything, a small tray at the left end of
// the header shows how many and opens it.
//
// The paths are kept in settings.ini ("shelf"), so the shelf survives a restart; files that
// are gone are dropped from it.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace WinNotch
{
    sealed partial class NotchWindow
    {
        const float ShelfH = 106f, ShelfW = 560f, TileW = 78f;
        const int ShelfMost = 24;

        readonly List<string> shelf = new List<string>();
        bool shelfPinned;
        /// Files are being dragged in: from the first DragEnter until they're dropped, the button
        /// is let go, or the pointer goes well away. Not just while the window is under the
        /// pointer: the notch reshapes as the shelf opens (and in the always-open modes it lets
        /// the pointer through when it isn't over it), and each DragLeave that caused used to end
        /// the drag, which closed the shelf and opened it again, over and over.
        bool fileDragOver;
        int shelfPress = -1, shelfHover = -1;
        readonly List<KeyValuePair<int, RectangleF>> tileRects = new List<KeyValuePair<int, RectangleF>>();
        Point shelfPressPoint;
        Rectangle shelfButton;

        bool ShelfOpen { get { return detailPage == DetailPage.Shelf && dTarget > 0.5; } }

        void LoadShelf()
        {
            shelf.Clear();
            foreach (string path in (Settings.Get("shelf") ?? "").Split('|'))
                if (path.Length > 0 && Exists(path) && !shelf.Contains(path)) shelf.Add(path);
            AllowDrop = true;
            DragEnter += OnFileDragEnter;
            DragOver += OnFileDragOver;
            DragLeave += delegate { DropHelper(h => h.DragLeave()); }; // the drag goes on: see PollFileDrag
            MouseLeave += delegate { if (shelfHover >= 0) { shelfHover = -1; Render(); } };
            DragDrop += OnFileDrop;
        }

        static bool Exists(string path) { return File.Exists(path) || Directory.Exists(path); }

        void SaveShelf()
        {
            Settings.Set("shelf", string.Join("|", shelf.ToArray()));
            // The tray's slot in the header widens or narrows with it (after this frame: this
            // can run while drawing).
            if (IsHandleCreated) BeginInvoke((Action)(() => { UpdateTargetWidth(); StartAnimation(); }));
        }

        /// Opens the shelf page (pinned: stays until closed; otherwise closes when left).
        void OpenShelf(bool pinned)
        {
            if (ShelfOpen) { shelfPinned |= pinned; return; }
            if (dTarget > 0.5 || dp > 0.05)
            {
                pendingPage = DetailPage.Shelf;
                pendingPin = pinned;
                SetDetail(false);
                return;
            }
            detailPage = DetailPage.Shelf;
            shelfPinned = pinned;
            UpdateTargetWidth();
            SetDetail(true);
            Evaluate();
            Program.Log("shelf: open (" + shelf.Count + ")");
        }

        void CloseShelf()
        {
            shelfPinned = false;
            dwellBlocked = true;
            if (ShelfOpen) SetDetail(false);
            Evaluate();
        }

        // MARK: Dropping files in

        static string[] DraggedFiles(DragEventArgs e)
        {
            return e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop) ? e.Data.GetData(DataFormats.FileDrop) as string[] : null;
        }

        void OnFileDragEnter(object sender, DragEventArgs e)
        {
            if (DraggedFiles(e) == null) { e.Effect = DragDropEffects.None; return; }
            if (draggingOut != null)
            {
                // Our own drag on its way out: not something new for the shelf. The image still
                // shows while it's over the notch.
                e.Effect = DragDropEffects.None;
                var at = new Native.POINT { X = e.X, Y = e.Y };
                DropHelper(h => h.DragEnter(Handle, (ComDataObject)e.Data, ref at, 0));
                return;
            }
            e.Effect = DragDropEffects.Copy;
            var point = new Native.POINT { X = e.X, Y = e.Y };
            DropHelper(h => h.DragEnter(Handle, (ComDataObject)e.Data, ref point, (int)e.Effect));
            SetFileDragOver(true);
        }

        void OnFileDragOver(object sender, DragEventArgs e)
        {
            e.Effect = DraggedFiles(e) != null && draggingOut == null ? DragDropEffects.Copy : DragDropEffects.None;
            var point = new Native.POINT { X = e.X, Y = e.Y };
            DropHelper(h => h.DragOver(ref point, (int)e.Effect));
        }

        /// From Poll: the drag in ends when the button is let go or the pointer is well away from
        /// where the notch and its shelf are (or will be, while it reshapes).
        void PollFileDrag()
        {
            if (!fileDragOver || demoDrag) return;
            bool held = Held(0x01) || Held(0x02);
            if (held && FileDragZone().Contains(PointerNow)) return;
            Program.Log("shelf: drag " + (held ? "went away" : "ended"));
            SetFileDragOver(false);
        }

        Rectangle FileDragZone()
        {
            float s = scale;
            int margin = (int)Math.Round(28 * s);
            float w = Math.Max(Math.Max(notchRect.Width, ShelfW * s), detailWTarget * s);
            float h = (NotchH + Math.Max(ShelfH, DetailHeight)) * s;
            int cx = notchRect.X + notchRect.Width / 2;
            return Rectangle.FromLTRB((int)(cx - w / 2) - margin, screen.Y, (int)(cx + w / 2) + margin, screen.Y + (int)h + margin);
        }

        void SetFileDragOver(bool over)
        {
            if (over == fileDragOver) return;
            fileDragOver = over;
            Program.Log("shelf: files over the notch " + over);
            if (over)
            {
                hovering = true;
                Evaluate();
                OpenShelf(false);
            }
            Render();
        }

        void OnFileDrop(object sender, DragEventArgs e)
        {
            var files = DraggedFiles(e);
            var point = new Native.POINT { X = e.X, Y = e.Y };
            DropHelper(h => h.Drop((ComDataObject)e.Data, ref point, (int)DragDropEffects.Copy));
            if (files == null) { SetFileDragOver(false); return; }
            // The files first, then the drag ends: the other way round, the empty shelf's
            // "Drop files here" showed for a frame before they appeared.
            int added = 0;
            foreach (string path in files)
            {
                if (shelf.Contains(path) || !Exists(path)) continue;
                shelf.Add(path);
                added++;
            }
            while (shelf.Count > ShelfMost) shelf.RemoveAt(0);
            SaveShelf();
            SetFileDragOver(false);
            Program.Log("shelf: dropped " + added + ", now " + shelf.Count);
            if (!ShelfOpen) OpenShelf(false);
            StartAnimation();
        }

        // MARK: Drawing

        /// The tray at the left end of the header, while the shelf holds anything: a small inbox
        /// drawn at the pin's size, weight and grey, so the two ends of the header match, with
        /// how many files as a badge on its corner.
        void DrawShelfButton(float x0, int bottom, float alpha)
        {
            shelfButton = Rectangle.Empty;
            if (shelf.Count == 0 && !ShelfOpen) return;
            float s = scale;
            int cx = (int)Math.Round(x0 + (NotchTop + 12) * s);
            bool lit = ShelfOpen || fileDragOver;
            Color color = fileDragOver ? CpuColor : lit ? Color.FromArgb(245, 245, 245) : Color.FromArgb(200, 200, 200);
            // The size and stroke of the rings beside it (the timer's, the meters'): 15 DIPs
            // across, 13 tall, outside edge to outside edge.
            float stroke = 1.7f * s;
            float cy = bottom / 2f, hw = 7.5f * s - stroke / 2, hh = 6.5f * s - stroke / 2;
            using (var pen = new Pen(Dim(color, alpha), stroke) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                using (var box = RoundRect(new RectangleF(cx - hw, cy - hh, 2 * hw, 2 * hh), 3f * s)) cg.DrawPath(pen, box);
                float slot = cy + 0.8f * s, dip = cy + 3f * s, d = 2.8f * s;
                cg.DrawLines(pen, new[]
                {
                    new PointF(cx - hw, slot), new PointF(cx - d - 1f * s, slot), new PointF(cx - d, dip),
                    new PointF(cx + d, dip), new PointF(cx + d + 1f * s, slot), new PointF(cx + hw, slot),
                });
            }
            if (shelf.Count > 0)
            {
                string count = shelf.Count > 9 ? "9+" : shelf.Count.ToString();
                float bh = 10f * s, bw = Math.Max(bh, Measure(count, fontBadge) + 5 * s);
                var badge = new RectangleF(cx + hw - 4f * s, cy - hh - 5f * s, bw, bh);
                // A ring of the notch's black around it, so it sits on the icon's corner cleanly.
                using (var cut = new SolidBrush(Dim(NotchBackground(), 1)))
                using (var ring = RoundRect(RectangleF.Inflate(badge, 1.5f * s, 1.5f * s), bh / 2 + 1.5f * s)) cg.FillPath(cut, ring);
                using (var fill = new SolidBrush(lit ? Gray(240, alpha) : Gray(185, alpha)))
                using (var pill = RoundRect(badge, bh / 2)) cg.FillPath(fill, pill);
                PutText(count, fontBadge, 0, alpha, (int)Math.Round(badge.X + badge.Width / 2), (int)Math.Round(badge.Bottom), 0, true, (int)Math.Round(badge.Y));
            }
            int reach = (int)Math.Round(14 * s);
            shelfButton = new Rectangle(cx - reach, 0, 2 * reach, bottom);
            AddHeaderHit(shelfButton, pt => { if (ShelfOpen) CloseShelf(); else OpenShelf(true); });
        }

        /// The shelf page: a row of tiles (icon, name, a × to remove), or where to drop.
        void DrawShelf(float x0, float w, float h, float rt, float alpha)
        {
            float s = scale;
            float left = x0 + rt + 14 * s, right = x0 + w - rt - 14 * s;
            float top = NotchH * s + 4 * s, bottom = h - 12 * s;
            var area = RectangleF.FromLTRB(left, top, right, bottom);
            if (area.Width < 60 * s || area.Height < 30 * s) return;

            // Gone files leave the shelf.
            if (shelf.RemoveAll(path => !Exists(path)) > 0) SaveShelf();

            if (shelf.Count == 0 || fileDragOver)
            {
                using (var pen = new Pen(fileDragOver ? Dim(CpuColor, alpha) : Gray(70, alpha), 1.5f * s) { DashStyle = DashStyle.Dash })
                using (var path = RoundRect(RectangleF.Inflate(area, -2 * s, -2 * s), 12 * s))
                    cg.DrawPath(pen, path);
                if (shelf.Count == 0)
                {
                    int cy = (int)Math.Round(area.Y + area.Height / 2);
                    PutText(fileDragOver ? "Drop to keep them here" : "Drop files here", fontBody, 210, alpha, (int)Math.Round(area.X + area.Width / 2), cy, 0, true, cy - (int)Math.Round(20 * s));
                    PutText("Drag them out again to use them anywhere", fontSmall, 150, alpha, (int)Math.Round(area.X + area.Width / 2), cy + (int)Math.Round(18 * s), 0, true, cy);
                    return;
                }
            }

            // Tiles, left to right; the count and "Clear" at the far right.
            float tile = TileW * s, icon = 40 * s;
            string count = shelf.Count == 1 ? "1 item" : shelf.Count + " items";
            int sideW = Math.Max(Measure(count, fontSmall), Measure("Clear", fontSmall) + (int)Math.Round(20 * s));
            float tilesRight = right - sideW - 20 * s;
            int fits = Math.Max(1, (int)((tilesRight - left) / tile));
            int first = Math.Max(0, shelf.Count - fits); // the newest, when there are more than fit
            float x = left;
            tileRects.Clear();
            for (int i = first; i < shelf.Count; i++)
            {
                string path = shelf[i];
                var rect = new RectangleF(x, top + 2 * s, tile - 6 * s, Math.Min(area.Height - 4 * s, 86 * s));
                tileRects.Add(new KeyValuePair<int, RectangleF>(i, rect));
                bool hot = i == shelfHover || i == shelfPress;
                if (hot && !fileDragOver && draggingOut == null)
                    using (var fill = new SolidBrush(Gray(i == shelfPress ? 40 : 26, alpha)))
                    using (var round = RoundRect(rect, 12 * s)) cg.FillPath(fill, round);
                // The one being dragged out stays behind faintly, with a dashed outline.
                float tileAlpha = alpha;
                if (path == draggingOut)
                {
                    tileAlpha = alpha * 0.3f;
                    using (var pen = new Pen(Gray(70, alpha), 1.2f * s) { DashStyle = DashStyle.Dash })
                    using (var round = RoundRect(RectangleF.Inflate(rect, -1 * s, -1 * s), 12 * s)) cg.DrawPath(pen, round);
                }

                // The shell's own image at twice the size, scaled down: crisper than its small one.
                var image = FileIcon(path, (int)Math.Round(icon * 2));
                float iconY = rect.Y + 7 * s;
                if (image != null)
                {
                    var old = cg.InterpolationMode;
                    cg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    using (var att = new ImageAttributes())
                    {
                        att.SetColorMatrix(new ColorMatrix { Matrix33 = tileAlpha });
                        cg.DrawImage(image, new Rectangle((int)Math.Round(rect.X + (rect.Width - icon) / 2), (int)Math.Round(iconY), (int)icon, (int)icon),
                            0, 0, image.Width, image.Height, GraphicsUnit.Pixel, att);
                    }
                    cg.InterpolationMode = old;
                }
                int textW = (int)rect.Width - (int)Math.Round(8 * s), mid = (int)Math.Round(rect.X + rect.Width / 2);
                int nameTop = (int)Math.Round(iconY + icon + 3 * s), nameBottom = nameTop + (int)Math.Round(15 * s);
                PutText(Fit(ShelfName(path), fontSmall, textW), fontSmall, 215, tileAlpha, mid, nameBottom, 0, true, nameTop);
                PutText(Fit(ShelfKind(path), fontSmall, textW), fontSmall, 150, tileAlpha, mid, nameBottom + (int)Math.Round(14 * s), 0, true, nameBottom);
                int index = i;
                AddHit(rect, pt => { shelfPress = index; shelfPressPoint = Point.Round(pt); }, "tile");

                // ×, on the tile under the pointer only.
                if (i == shelfHover && shelfPress < 0 && !fileDragOver)
                {
                    float r = 7.5f * s, cx = rect.Right - r - 4 * s, cy = rect.Y + r + 4 * s;
                    using (var fill = new SolidBrush(Gray(62, alpha))) cg.FillEllipse(fill, cx - r, cy - r, 2 * r, 2 * r);
                    using (var pen = new Pen(Gray(225, alpha), 1.2f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        float d = 2.6f * s;
                        cg.DrawLine(pen, cx - d, cy - d, cx + d, cy + d);
                        cg.DrawLine(pen, cx - d, cy + d, cx + d, cy - d);
                    }
                    AddHit(new RectangleF(cx - r - 3 * s, cy - r - 3 * s, 2 * r + 6 * s, 2 * r + 6 * s), pt => RemoveFromShelf(index), "remove");
                }
                x += tile;
            }
            if (first > 0)
                PutText("+" + first, fontSmall, 158, alpha, (int)Math.Round(tilesRight), (int)Math.Round(top + 14 * s), 1, true, (int)Math.Round(top));

            // How many, and Clear as a quiet text button under it.
            int sideX = (int)Math.Round(right - 10 * s), midY = (int)Math.Round(area.Y + area.Height / 2);
            PutText(count, fontSmall, 150, alpha, sideX, midY - (int)Math.Round(4 * s), 1, true, midY - (int)Math.Round(20 * s));
            int clearW = Measure("Clear", fontSmall) + (int)Math.Round(20 * s);
            var clear = new RectangleF(sideX - clearW, midY + 2 * s, clearW, 22 * s);
            using (var pen = new Pen(Gray(60, alpha), 1f * s))
            using (var round = RoundRect(clear, 11 * s)) cg.DrawPath(pen, round);
            PutText("Clear", fontSmall, 190, alpha, (int)Math.Round(clear.X + clear.Width / 2), (int)Math.Round(clear.Bottom), 0, true, (int)Math.Round(clear.Y));
            AddHit(clear, pt => { shelf.Clear(); shelfHover = -1; SaveShelf(); Program.Log("shelf: cleared"); Render(); }, "clear");
        }

        /// A file's or folder's name as shown on its tile.
        static string ShelfName(string path)
        {
            string name = Path.GetFileName(path.TrimEnd('\\'));
            return name.Length > 0 ? name : path;
        }

        readonly Dictionary<string, string> shelfKinds = new Dictionary<string, string>();

        /// The second line of a tile: "XLSX · 269 KB", or "Folder". Cached (it reads the disk).
        string ShelfKind(string path)
        {
            string kind;
            if (shelfKinds.TryGetValue(path, out kind)) return kind;
            try
            {
                if (Directory.Exists(path)) kind = "Folder";
                else
                {
                    string ext = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
                    kind = (ext.Length > 0 && ext.Length <= 5 ? ext + " · " : "") + FileSize(new FileInfo(path).Length);
                }
            }
            catch { kind = ""; }
            if (shelfKinds.Count > 100) shelfKinds.Clear();
            shelfKinds[path] = kind;
            return kind;
        }

        static string FileSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            double kb = bytes / 1024.0;
            if (kb < 1000) return Math.Round(kb).ToString(English) + " KB";
            double mb = kb / 1024;
            if (mb < 1000) return (mb < 10 ? mb.ToString("0.0", English) : Math.Round(mb).ToString(English)) + " MB";
            return (mb / 1024).ToString("0.0", English) + " GB";
        }

        /// Tracks the tile under the pointer, for its highlight and ×.
        void UpdateShelfHover(Point point)
        {
            int hover = -1;
            if (ShelfOpen && dp > 0.9)
                foreach (var pair in tileRects)
                    if (pair.Value.Contains(point)) { hover = pair.Key; break; }
            if (hover == shelfHover) return;
            shelfHover = hover;
            Render();
        }

        void RemoveFromShelf(int index)
        {
            if (index < 0 || index >= shelf.Count) return;
            shelf.RemoveAt(index);
            shelfPress = shelfHover = -1;
            SaveShelf();
            Program.Log("shelf: removed, now " + shelf.Count);
            Render();
        }

        // MARK: Dragging out, clicking

        /// From OnPointerMove: a press on a tile that moves becomes a drag out of the notch.
        void OnShelfPointerMove(Point point)
        {
            if (shelfPress < 0) UpdateShelfHover(point);
            if (shelfPress < 0 || shelfPress >= shelf.Count) return;
            if (Math.Abs(point.X - shelfPressPoint.X) <= PressSlop && Math.Abs(point.Y - shelfPressPoint.Y) <= PressSlop) return;
            string path = shelf[shelfPress];
            shelfPress = -1;
            Program.Log("shelf: dragging out");
            // Its tile fades while it's away; the file's image goes with the pointer.
            draggingOut = path;
            Render();
            var effect = DragOut(path, DragImage(FileIcon(path, (int)Math.Round(96 * scale)), (int)Math.Round(72 * scale), 0));
            draggingOut = null;
            Program.Log("shelf: dropped out (" + effect + ")");
            if (!Exists(path)) { shelf.Remove(path); SaveShelf(); } // moved away
            Render();
        }

        /// From OnRelease: a press that didn't move opens the file.
        void OnShelfRelease()
        {
            if (shelfPress < 0) return;
            int index = shelfPress;
            shelfPress = -1;
            if (index >= shelf.Count) return;
            string path = shelf[index];
            Program.Log("shelf: open file");
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (Exception e) { Program.Log("shelf: " + e.Message); }
            Render();
        }

        // MARK: The drag image
        // Explorer's drag image (the file's icon under the pointer) only shows over windows that
        // pass the drag on to the shell's drop-target helper; WinForms doesn't.

        IDropTargetHelper dropHelper;
        bool dropHelperFailed;

        void DropHelper(Action<IDropTargetHelper> call)
        {
            if (dropHelperFailed) return;
            try
            {
                if (dropHelper == null)
                    dropHelper = (IDropTargetHelper)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("4657278A-411B-11D2-839A-00C04FD918D0")));
            }
            catch (Exception e)
            {
                dropHelperFailed = true; // no helper on this system: don't try again
                Program.Log("shelf: no drag-image helper (" + e.Message + ")");
                return;
            }
            // A drag from an app that offers no image (only Explorer and the like do) just shows none.
            try { call(dropHelper); }
            catch (Exception e) { Program.Log("shelf: no drag image (" + e.Message + ")"); }
        }

        [ComImport, Guid("4657278B-411B-11D2-839A-00C04FD918D0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDropTargetHelper
        {
            void DragEnter(IntPtr hwnd, ComDataObject data, ref Native.POINT point, int effect);
            void DragLeave();
            void DragOver(ref Native.POINT point, int effect);
            void Drop(ComDataObject data, ref Native.POINT point, int effect);
            void Show([MarshalAs(UnmanagedType.Bool)] bool show);
        }

        // MARK: Dragging out
        // The file goes out as the shell's own data object (what Explorer hands over, so every
        // target takes it as it would from Explorer), with an image under the pointer from the
        // shell's drag-source helper. WinForms' DoDragDrop offers neither: the pointer just
        // gained a small badge, and nothing showed what was being carried.

        /// The path being dragged out of the notch (a shelf tile or the screenshot), or null.
        string draggingOut;

        DragDropEffects DragOut(string path, Bitmap image)
        {
            if (Program.Script != null) return ScriptDragOut(path, image);
            const int all = (int)(DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
            ComDataObject data = null;
            try
            {
                var iid = typeof(IShellItem).GUID;
                IShellItem item;
                Marshal.ThrowExceptionForHR(ShellItemFromPath(path, IntPtr.Zero, ref iid, out item));
                var handler = new Guid("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4"); // BHID_DataObject
                var dataIid = typeof(ComDataObject).GUID;
                IntPtr pointer;
                item.BindToHandler(IntPtr.Zero, ref handler, ref dataIid, out pointer);
                Marshal.ReleaseComObject(item);
                try { data = (ComDataObject)Marshal.GetObjectForIUnknown(pointer); }
                finally { Marshal.Release(pointer); }
            }
            catch (Exception e)
            {
                Program.Log("drag out: no shell data object (" + e.Message + ")");
                var plain = new DataObject(DataFormats.FileDrop, new[] { path });
                return DoDragDrop(plain, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
            }

            if (image != null)
            {
                IntPtr dib = ToDib(image);
                try
                {
                    var helper = (IDragSourceHelper)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("4657278A-411B-11D2-839A-00C04FD918D0")));
                    var drag = new SHDRAGIMAGE
                    {
                        size = new SIZE { cx = image.Width, cy = image.Height },
                        // The pointer a little below the middle, as if holding it from beneath.
                        offset = new Native.POINT { X = image.Width / 2, Y = image.Height * 2 / 3 },
                        bitmap = dib,
                        colorKey = -1, // CLR_NONE: the alpha says what shows
                    };
                    helper.InitializeFromBitmap(ref drag, data);
                    dib = IntPtr.Zero; // the helper owns it now
                    Marshal.ReleaseComObject(helper);
                }
                catch (Exception e) { Program.Log("drag out: no image (" + e.Message + ")"); }
                finally { if (dib != IntPtr.Zero) Native.DeleteObject(dib); image.Dispose(); }
            }

            int effect;
            int hr = SHDoDragDrop(Handle, data, IntPtr.Zero, all, out effect);
            Marshal.ReleaseComObject(data);
            if (hr < 0) { Program.Log("drag out: failed (0x" + hr.ToString("X8") + ")"); return DragDropEffects.None; }
            return (DragDropEffects)effect;
        }

        /// An image fitted into a square of the given size, on a clear ground, its corners
        /// rounded when a radius is given: what goes with the pointer.
        static Bitmap DragImage(Image source, int box, float radius)
        {
            if (source == null || box < 4) return null;
            float fit = Math.Min(box / (float)source.Width, box / (float)source.Height);
            int w = Math.Max(1, (int)Math.Round(source.Width * fit)), h = Math.Max(1, (int)Math.Round(source.Height * fit));
            var image = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(image))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                if (radius <= 0) g.DrawImage(source, 0, 0, w, h);
                else
                {
                    // Scaled first, then painted through a rounded shape (smooth edges, unlike a clip).
                    using (var scaled = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
                    {
                        using (var sg = Graphics.FromImage(scaled))
                        {
                            sg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            sg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            sg.DrawImage(source, 0, 0, w, h);
                        }
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        using (var brush = new TextureBrush(scaled))
                        using (var round = RoundedPath(new RectangleF(0, 0, w, h), radius)) g.FillPath(brush, round);
                        using (var pen = new Pen(Color.FromArgb(90, 255, 255, 255), 1f))
                        using (var round = RoundedPath(new RectangleF(0.5f, 0.5f, w - 1, h - 1), radius)) g.DrawPath(pen, round);
                    }
                }
            }
            return image;
        }

        static GraphicsPath RoundedPath(RectangleF r, float radius)
        {
            float d = Math.Min(2 * radius, Math.Min(r.Width, r.Height));
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        /// A top-down 32-bit DIB with premultiplied alpha, as the drag-source helper wants it.
        static IntPtr ToDib(Bitmap image)
        {
            int w = image.Width, h = image.Height;
            var header = new BITMAPINFOHEADER { size = 40, width = w, height = -h, planes = 1, bitCount = 32 };
            IntPtr bits;
            IntPtr dib = CreateDIBSection(IntPtr.Zero, ref header, 0, out bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return IntPtr.Zero;
            var data = image.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            var row = new byte[w * 4];
            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), row, 0, row.Length);
                Marshal.Copy(row, 0, new IntPtr(bits.ToInt64() + (long)y * w * 4), row.Length);
            }
            image.UnlockBits(data);
            return dib;
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid iid, out IntPtr result);
        }

        [ComImport, Guid("DE5BF786-477A-11D2-839D-00C04FD918D0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDragSourceHelper
        {
            void InitializeFromBitmap(ref SHDRAGIMAGE image, ComDataObject data);
            void InitializeFromWindow(IntPtr hwnd, ref Native.POINT point, ComDataObject data);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SHDRAGIMAGE
        {
            public SIZE size;
            public Native.POINT offset;
            public IntPtr bitmap;
            public int colorKey;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER
        {
            public int size, width, height;
            public short planes, bitCount;
            public int compression, sizeImage, xPelsPerMeter, yPelsPerMeter, clrUsed, clrImportant;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHCreateItemFromParsingName")]
        static extern int ShellItemFromPath(string path, IntPtr bindContext, ref Guid iid, out IShellItem item);

        [DllImport("shell32.dll")]
        static extern int SHDoDragDrop(IntPtr hwnd, ComDataObject data, IntPtr source, int effect, out int resultEffect);

        [DllImport("gdi32.dll")]
        static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER header, uint usage, out IntPtr bits, IntPtr section, uint offset);

        // MARK: Icons

        readonly Dictionary<string, Bitmap> fileIcons = new Dictionary<string, Bitmap>();

        /// The shell's icon (or thumbnail) for a file or folder, at a pixel size, cached.
        Bitmap FileIcon(string path, int size)
        {
            string key = size + "|" + path;
            Bitmap icon;
            if (fileIcons.TryGetValue(key, out icon)) return icon;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            // Playing a script: drawn, not this computer's (its apps' icons).
            icon = Program.Script != null && ext != ".png" && ext != ".jpg" ? DrawnIcon(path, size) : ShellImage(path, size);
            if (fileIcons.Count > 100) fileIcons.Clear();
            fileIcons[key] = icon;
            return icon;
        }

        static Bitmap ShellImage(string path, int size)
        {
            IntPtr hbitmap = IntPtr.Zero;
            try
            {
                var iid = typeof(IShellItemImageFactory).GUID;
                IShellItemImageFactory factory;
                if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory) != 0 || factory == null) return null;
                // SIIGBF_BIGGERSIZEOK: a larger image is fine, it's scaled down.
                if (factory.GetImage(new SIZE { cx = size, cy = size }, 0x1, out hbitmap) != 0) return null;
                Marshal.ReleaseComObject(factory);
                return FromHBitmap(hbitmap);
            }
            catch (Exception e) { Program.Log("shelf icon: " + e.Message); return null; }
            finally { if (hbitmap != IntPtr.Zero) Native.DeleteObject(hbitmap); }
        }

        /// A 32-bit DIB with alpha (Image.FromHbitmap drops the alpha).
        static Bitmap FromHBitmap(IntPtr hbitmap)
        {
            BITMAP info;
            GetObject(hbitmap, Marshal.SizeOf(typeof(BITMAP)), out info);
            if (info.bmBitsPixel != 32 || info.bmBits == IntPtr.Zero) return Image.FromHbitmap(hbitmap);
            int w = info.bmWidth, h = Math.Abs(info.bmHeight);
            var result = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            var data = result.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            var row = new byte[w * 4];
            for (int y = 0; y < h; y++)
            {
                // Bottom-up when the height is positive.
                int source = info.bmHeight > 0 ? h - 1 - y : y;
                Marshal.Copy(new IntPtr(info.bmBits.ToInt64() + (long)source * info.bmWidthBytes), row, 0, w * 4);
                Marshal.Copy(row, 0, new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), w * 4);
            }
            result.UnlockBits(data);
            return result;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SIZE { public int cx, cy; }

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAP
        {
            public int bmType, bmWidth, bmHeight, bmWidthBytes;
            public ushort bmPlanes, bmBitsPixel;
            public IntPtr bmBits;
        }

        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemImageFactory
        {
            [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr hbitmap);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid, out IShellItemImageFactory item);

        [DllImport("gdi32.dll")]
        static extern int GetObject(IntPtr handle, int size, out BITMAP bitmap);
    }
}
