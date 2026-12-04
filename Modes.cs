// Display modes, the shortcut that cycles them, click-through, opacity and the tray icon.
//
//   Default (AlwaysBump)        the bump; opens when pointed at, collapses when left
//   Auto                        the notch over the desktop, the bump over windows
//   Always open (AlwaysNotch)   the notch stays open
//   Always open with charts     the notch and the detail charts stay open
//
// Ctrl+Alt+N cycles: your default (Default or Auto) → Always open → Always open with charts →
// back. In the always-open modes the notch is click-through, so it never blocks what's behind
// it; hold Ctrl to use it. Pointed at, it says so in the island below itself, a slim opacity
// slider comes out beside that island (the slider works without Ctrl), and held open with charts (or music) it fades
// to 40% so what's under it shows through. The tray icon has the same menu, so settings stay reachable.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace WinNotch
{
    sealed partial class NotchWindow
    {
        /// Default or Auto: where the shortcut's cycle returns to.
        NotchMode defaultMode = NotchMode.AlwaysBump;
        int opacity = 100;
        bool clickThrough;
        NotifyIcon tray;

        internal bool AlwaysOpen { get { return mode == NotchMode.AlwaysNotch || mode == NotchMode.AlwaysDetail || mode == NotchMode.AlwaysMusic; } }
        internal int NotchOpacity { get { return opacity; } }

        static string ModeName(NotchMode value)
        {
            switch (value)
            {
                case NotchMode.Auto: return "Auto";
                case NotchMode.AlwaysNotch: return "Always open";
                case NotchMode.AlwaysDetail: return "Always open with charts";
                case NotchMode.AlwaysMusic: return "Always open with music";
                default: return "Default";
            }
        }

        void LoadModeSettings()
        {
            NotchMode saved;
            if (Enum.TryParse(Settings.Get("defaultMode"), out saved) && (saved == NotchMode.AlwaysBump || saved == NotchMode.Auto))
                defaultMode = saved;
            int value;
            if (int.TryParse(Settings.Get("opacity"), out value)) opacity = Math.Max(30, Math.Min(100, value));
        }

        // MARK: The pin

        /// The pin's target on the window (empty while it isn't drawn), for clicks and so it
        /// stays clickable in the always-open modes.
        Rectangle pinRect;

        /// A small pin at the right edge of the header: outlined while the notch opens and closes
        /// on its own, filled while it's held open.
        void DrawPin(float edge, int bottom, float alpha)
        {
            float s = scale;
            bool held = AlwaysOpen;
            // In the slot past the content, nearer the notch's edge than the last item.
            int cx = (int)Math.Round(edge - (NotchTop + 12) * s);
            PutColored(held ? "\uE840" : "\uE718", pinFont, held ? Color.FromArgb(235, 235, 235) : Color.FromArgb(120, 120, 120), alpha, cx, bottom, 0);
            int reach = (int)Math.Round(12 * s);
            pinRect = new Rectangle(cx - reach, 0, 2 * reach, bottom);
            AddHeaderHit(pinRect, pt => TogglePin());
        }

        /// Holds the notch open as it is now (open, with charts, with music), the same as the
        /// mode the shortcut would pick; pressed again, back to your default.
        void TogglePin()
        {
            NotchMode next;
            if (AlwaysOpen) next = defaultMode;
            else if (MusicFull) next = NotchMode.AlwaysMusic;
            else if (dTarget > 0.5 && detailPage == DetailPage.Charts) next = NotchMode.AlwaysDetail;
            else next = NotchMode.AlwaysNotch;
            Program.Log("pin: " + mode + " -> " + next);
            ApplyMode(next);
            hovering = true; // the pointer is on it: don't fold up underneath it
        }

        void ApplyMode(NotchMode next)
        {
            SetMode(next, true);
            Evaluate();
            bool open = next == NotchMode.AlwaysNotch || next == NotchMode.AlwaysDetail || next == NotchMode.AlwaysMusic;
            ShowMessage("mode", ModeName(next), open ? "hold Ctrl to click it" : null, 1.6);
        }

        /// The shortcut: the next mode in the cycle (your default → always open → with charts →
        /// with music → your default), named briefly in the notch.
        void CycleMode()
        {
            NotchMode next;
            if (mode == NotchMode.AlwaysNotch) next = NotchMode.AlwaysDetail;
            else if (mode == NotchMode.AlwaysDetail) next = NotchMode.AlwaysMusic;
            else if (mode == NotchMode.AlwaysMusic) next = defaultMode;
            else next = NotchMode.AlwaysNotch;
            ApplyMode(next);
            Program.Log("mode: " + next);
        }

        internal void SetOpacity(int percent)
        {
            opacity = Math.Max(30, Math.Min(100, percent));
            Settings.Set("opacity", opacity.ToString());
            Render();
        }

        // MARK: Pointed at while held open

        const int PeekOpacity = 40;     // percent, while held open with charts under the pointer
        const double CtrlHintDelay = 0.25;
        float peek;                     // 0: as set, 1: faded to PeekOpacity (linear; eased when used)
        bool peekWanted;
        double ctrlHintSince = -1;
        bool ctrlHintShown;

        /// From Poll: in the always-open modes, pointing at the notch without Ctrl shows "hold
        /// Ctrl" in the island below it, and with the charts or music held open fades the notch,
        /// so what it covers shows through. Ctrl (or leaving) brings it back.
        void UpdatePinnedHover(bool inside, double now)
        {
            bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0; // VK_CONTROL
            bool busy = pressing || dragging || seeking || volumeDragging || cardPressing || cardDragging || shelfPress >= 0
                || menu.Visible || fileDragOver || barDragging;
            bool pointed = AlwaysOpen && inside && !ctrl && !busy;

            // The slider: out while the pointer is on the notch or on it, a moment longer after.
            Point pointer = Cursor.Position;
            bool onBar = barMix > 0.5f && !barRect.IsEmpty
                && RectangleF.Inflate(barRect, 8 * scale, 8 * scale).Contains(pointer.X - origin.X, pointer.Y - origin.Y);
            bool near = AlwaysOpen && (inside || onBar || barDragging) && !menu.Visible;
            if (near) barLeftAt = -1;
            else if (barWanted && barLeftAt < 0) barLeftAt = now;
            bool bar = near || (barWanted && AlwaysOpen && now - barLeftAt < BarLinger);
            if (bar != barWanted)
            {
                barWanted = bar;
                if (bar) SizeCanvas(false); // room beside the notch
                StartAnimation();
            }

            bool fade = pointed && dTarget > 0.5;
            if (fade != peekWanted)
            {
                peekWanted = fade;
                StartAnimation();
            }

            if (pointed && ctrlHintSince < 0) ctrlHintSince = now;
            if (!pointed) ctrlHintSince = -1;
            bool hint = pointed && now - ctrlHintSince >= CtrlHintDelay;
            if (hint == ctrlHintShown) return;
            ctrlHintShown = hint;
            if (!hint) { DismissActivity("ctrl-hint"); return; }
            ShowActivity(new Activity
            {
                // The lowest priority and no time limit: any real activity goes first.
                Key = "ctrl-hint", Priority = 0, Duration = 0, Width = CtrlHintW,
                Draw = (l, r, b, a) =>
                {
                    float s = scale;
                    int gap = (int)Math.Round(8 * s);
                    int keyW = Measure("Ctrl", fontSmall) + (int)Math.Round(12 * s);
                    int width = keyW + gap + Measure("Hold to use it", fontLabel);
                    int x = (l + r - width) / 2;
                    int keyH = (int)Math.Round(18 * s), y = (b - keyH) / 2;
                    using (var path = RoundRect(new RectangleF(x + 0.5f, y + 0.5f, keyW - 1, keyH - 1), 4f * s))
                    using (var pen = new Pen(Gray(170, a), 1f))
                        cg.DrawPath(pen, path);
                    PutText("Ctrl", fontSmall, 225, a, x + keyW / 2, b, 0, true);
                    PutText("Hold to use it", fontLabel, 200, a, x + keyW + gap, b, -1, true);
                },
            });
        }

        /// Eases the fade (0.18 s) and the slider (0.26 s) in and out. True when settled.
        bool StepPeek(double dt)
        {
            float goal = peekWanted ? 1 : 0, step = (float)(dt / 0.18);
            peek = goal > peek ? Math.Min(goal, peek + step) : Math.Max(goal, peek - step);
            float barGoal = barWanted ? 1 : 0, barStep = (float)(dt / 0.26);
            barMix = barGoal > barMix ? Math.Min(barGoal, barMix + barStep) : Math.Max(barGoal, barMix - barStep);
            return peek == goal && barMix == barGoal;
        }

        // MARK: The opacity slider

        /// A small black capsule hanging below the notch beside the "Hold Ctrl" island, like a
        /// second island: it fills from the bottom with the opacity, the number at its top, a
        /// half-filled circle at its foot.
        internal const float BarW = 26f, BarH = 96f, BarGap = 8f, BarTop = 4f;
        const float CtrlHintW = 200f;
        const double BarLinger = 0.6;
        float barMix;                   // 0: in, 1: out (linear; eased when drawn)
        bool barWanted, barDragging;
        double barLeftAt = -1;
        RectangleF barRect;             // where it's drawn this frame (window pixels), empty when in
        RectangleF barTrack;            // its fill's extent

        /// Draws it straight onto the window surface (outside the notch, where content isn't
        /// copied). Part of the shape: redrawn when it moves or the opacity changes.
        void DrawOpacityBar(Graphics g, float x0, float w, float h)
        {
            barRect = barTrack = RectangleF.Empty;
            if (barMix <= 0.001f) return;
            float s = scale, e = Smooth(barMix);
            float bw = BarW * s, bh = BarH * s * (0.55f + 0.45f * e);
            // Just right of the island (where the hint shows; a wider activity pushes it out),
            // grown down from the notch's bottom edge.
            float center = x0 + w / 2, anchor = center + CtrlHintW * s / 2;
            if (!island.IsEmpty) anchor = Math.Max(anchor, island.Right);
            var rect = new RectangleF(anchor + BarGap * s, h + BarTop * s * e, bw, bh);
            if (rect.Right > canvasW - 2 || rect.Bottom > canvasH - 2) return;
            barRect = rect;
            using (var path = RoundRect(rect, bw / 2))
            {
                DrawShadow(g, path, e);
                using (var fill = new SolidBrush(Color.FromArgb((int)(255 * e), 0, 0, 0))) g.FillPath(fill, path);
            }
            float a = Clamp01((barMix - 0.35f) / 0.65f);
            if (a <= 0) return;
            float inset = 4 * s;
            var track = RectangleF.Inflate(rect, -inset, -inset);
            track.Y += 13 * s; track.Height -= 13 * s; // the number sits above it
            barTrack = track;
            float level = opacity / 100f;
            using (var path = RoundRect(track, track.Width / 2))
            {
                using (var back = new SolidBrush(Gray(40, a))) g.FillPath(back, path);
                var clip = g.Clip;
                g.SetClip(path);
                float fh = track.Height * level;
                using (var fill = new SolidBrush(Gray(236, a))) g.FillRectangle(fill, track.X, track.Bottom - fh, track.Width, fh);
                g.Clip = clip;
            }
            // The opacity glyph: a circle, its left half filled, dark on the light fill.
            float d = 8 * s, cx = track.X + track.Width / 2, cy = track.Bottom - track.Width / 2;
            var dot = new RectangleF(cx - d / 2, cy - d / 2, d, d);
            using (var pen = new Pen(Gray(level * track.Height > track.Width ? 30 : 200, a), 1.2f * s)) g.DrawEllipse(pen, dot);
            using (var half = new SolidBrush(Gray(level * track.Height > track.Width ? 30 : 200, a))) g.FillPie(half, dot.X, dot.Y, d, d, 90, 180);
            // The number, small, above the track.
            var smoothing = g.TextRenderingHint;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using (var font = new Font("Segoe UI Semibold", 9f * s, GraphicsUnit.Pixel))
            using (var ink = new SolidBrush(Gray(225, a)))
            using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(opacity.ToString(), font, ink, new RectangleF(rect.X, rect.Y + 2 * s, rect.Width, 15 * s), format);
            g.TextRenderingHint = smoothing;
        }

        /// A press on the slider (it takes clicks without Ctrl, like the pin) sets the opacity
        /// and keeps following the pointer until released.
        bool OnBarPress(Point point)
        {
            if (barMix < 0.9f || barRect.IsEmpty || !RectangleF.Inflate(barRect, 4 * scale, 4 * scale).Contains(point)) return false;
            barDragging = true;
            Capture = true;
            MoveBar(point.Y);
            return true;
        }

        void MoveBar(float y)
        {
            if (barTrack.IsEmpty) return;
            float f = (barTrack.Bottom - y) / barTrack.Height;
            int value = Math.Max(30, Math.Min(100, (int)Math.Round(f * 100)));
            if (value == opacity) return;
            opacity = value;
            Render();
        }

        void EndBar()
        {
            barDragging = false;
            Capture = false;
            SetOpacity(opacity); // saves it
            Program.Log("opacity: " + opacity + "%");
        }

        /// The window's alpha: the opacity setting, faded toward PeekOpacity while peeking.
        byte WindowAlpha
        {
            get
            {
                float percent = Lerp(opacity, Math.Min(opacity, PeekOpacity), Smooth(peek));
                return (byte)Math.Round(255 * percent / 100);
            }
        }

        /// From Poll: in the always-open modes, clicks pass through the notch unless Ctrl is
        /// held. (The pointer is still watched, so hovering works either way.)
        void UpdateClickThrough()
        {
            bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0; // VK_CONTROL
            // The pin, the shelf's tray and the opacity slider always take clicks, so they work
            // without Ctrl; and files dragged in from another app can be dropped on the shelf.
            Point pointer = Cursor.Position;
            var local = new Point(pointer.X - origin.X, pointer.Y - origin.Y);
            bool overButton = (!pinRect.IsEmpty && pinRect.Contains(local)) || (!shelfButton.IsEmpty && shelfButton.Contains(local))
                || (barMix > 0.9f && !barRect.IsEmpty && RectangleF.Inflate(barRect, 4 * scale, 4 * scale).Contains(local));
            bool buttonHeld = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0; // VK_LBUTTON
            bool fileComing = buttonHeld && (notchRect.Contains(pointer) || (dTarget > 0.5 && DetailRect().Contains(pointer)));
            bool through = AlwaysOpen && !ctrl && !overButton && !fileComing && !fileDragOver && !dragging && !seeking && !volumeDragging && !barDragging
                && !cardPressing && !cardDragging && shelfPress < 0;
            if (through == clickThrough || !IsHandleCreated) return;
            clickThrough = through;
            int ex = Native.GetWindowLong(Handle, -20);
            ex = through ? ex | 0x20 : ex & ~0x20; // WS_EX_TRANSPARENT
            Native.SetWindowLong(Handle, -20, ex);
        }

        // MARK: Tray

        void CreateTray()
        {
            tray = new NotifyIcon { Text = "WinNotch", Icon = TrayIcon(), ContextMenuStrip = menu, Visible = true };
            tray.MouseDoubleClick += delegate { OpenSettings(null); };
        }

        void RemoveTray()
        {
            if (tray == null) return;
            tray.Visible = false;
            tray.Dispose();
            tray = null;
        }

        /// A small notch shape, white on transparent, drawn at the tray's size.
        static Icon TrayIcon()
        {
            int size = SystemInformation.SmallIconSize.Width;
            using (var bitmap = new Bitmap(size, size))
            {
                using (var g = Graphics.FromImage(bitmap))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    float w = size * 0.9f, h = size * 0.42f, x = (size - w) / 2, y = size * 0.29f, r = h / 2;
                    using (var path = new GraphicsPath())
                    {
                        path.AddArc(x, y, 2 * r, 2 * r, 90, 180);
                        path.AddArc(x + w - 2 * r, y, 2 * r, 2 * r, 270, 180);
                        path.CloseFigure();
                        using (var brush = new SolidBrush(Color.White)) g.FillPath(brush, path);
                    }
                    using (var dot = new SolidBrush(Color.FromArgb(48, 209, 88)))
                        g.FillEllipse(dot, x + w - 2 * r + r * 0.5f, y + r * 0.5f, r, r);
                }
                return Icon.FromHandle(bitmap.GetHicon());
            }
        }
    }
}
