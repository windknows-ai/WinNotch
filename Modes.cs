// Display modes, the shortcut that cycles them, click-through, opacity and the tray icon.
//
//   Default (AlwaysBump)        the bump; opens when pointed at, collapses when left
//   Auto                        the notch over the desktop, the bump over windows
//   Always open (AlwaysNotch)   the notch stays open
//   Always open with charts     the notch and the detail charts stay open
//
// Ctrl+Alt+N cycles: your default (Default or Auto) → Always open → Always open with charts →
// back. In the always-open modes the notch is click-through, so it never blocks what's behind
// it; hold Ctrl to use it. Pointed at, its island comes out below it saying so, with an opacity
// slider beside the words (the slider works without Ctrl), and held open with charts (or music) it fades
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

        /// The page open now (agents, mixer or timer) held open by the pin, pointer or not.
        bool pageHeld;
        bool HoldablePage { get { return detailPage == DetailPage.Agents || detailPage == DetailPage.Mixer || detailPage == DetailPage.Timer; } }
        bool PageHeld { get { return pageHeld && HoldablePage && dTarget > 0.5; } }

        /// A small pin at the right edge of the header: outlined while the notch opens and closes
        /// on its own, filled while it's held open.
        void DrawPin(float edge, int bottom, float alpha)
        {
            float s = scale;
            bool held = AlwaysOpen || PageHeld;
            // In the slot past the content, nearer the notch's edge than the last item.
            int cx = (int)Math.Round(edge - (NotchTop + 12) * s);
            PutColored(held ? "\uE840" : "\uE718", pinFont, held ? Color.FromArgb(235, 235, 235) : Color.FromArgb(145, 145, 145), alpha, cx, bottom, 0);
            int reach = (int)Math.Round(12 * s);
            pinRect = new Rectangle(cx - reach, 0, 2 * reach, bottom);
            AddHeaderHit(pinRect, pt => TogglePin());
        }

        /// Holds the notch open as it is now (open, with charts, with music), the same as the
        /// mode the shortcut would pick; pressed again, back to your default.
        void TogglePin()
        {
            // On the agents, mixer or timer page: that page stays open until pressed again.
            if (dTarget > 0.5 && HoldablePage)
            {
                pageHeld = !pageHeld;
                if (pageHeld)
                {
                    if (detailPage == DetailPage.Agents) agentsPinned = true;
                    else if (detailPage == DetailPage.Mixer) mixerPinned = true;
                    else timerPinned = true;
                }
                Program.Log("pin: " + detailPage + (pageHeld ? " held" : " let go"));
                hovering = true;
                Evaluate();
                Render();
                return;
            }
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
        const double HintDelay = 0.2, HintLinger = 0.6;
        const float HintW = 380f;       // the island's width: the hint, then the opacity slider
        float peek;                     // 0: as set, 1: faded to PeekOpacity (linear; eased when used)
        bool peekWanted;
        double hintSince = -1, hintLeftAt = -1;
        bool hintShown, barDragging;
        RectangleF barTrack;            // the slider's track as last drawn (window pixels)

        /// The hint's island is out (not some other activity's).
        bool HintOnScreen
        {
            get { return hintShown && activity != null && activity.Key == "notch-hint" && islandMix > 0.9f && !island.IsEmpty; }
        }

        /// From Poll: in the always-open modes, pointing at the notch brings out its island:
        /// "Hold Ctrl to use it", and beside that an opacity slider, which works without Ctrl.
        /// With the charts or music held open the notch also fades while pointed at, so what it
        /// covers shows through; Ctrl (or leaving) brings it back.
        void UpdatePinnedHover(bool inside, double now)
        {
            bool ctrl = Held(0x11); // VK_CONTROL
            bool busy = pressing || dragging || seeking || volumeDragging || cardPressing || cardDragging || shelfPress >= 0
                || menu.Visible || fileDragOver;
            Point pointer = PointerNow;
            bool onIsland = HintOnScreen
                && RectangleF.Inflate(island, 6 * scale, 6 * scale).Contains(pointer.X - origin.X, pointer.Y - origin.Y);

            bool fade = AlwaysOpen && inside && !ctrl && !busy && !barDragging && dTarget > 0.5;
            if (fade != peekWanted)
            {
                peekWanted = fade;
                StartAnimation();
            }

            // Out after a moment on the notch; stays while the pointer is on it or on the island
            // (on the way to the slider), and a moment after.
            bool near = AlwaysOpen && !busy && (inside || onIsland || barDragging);
            if (near)
            {
                hintLeftAt = -1;
                if (hintSince < 0) hintSince = now;
            }
            else
            {
                hintSince = -1;
                if (hintShown && hintLeftAt < 0) hintLeftAt = now;
            }
            bool hint = near ? hintShown || now - hintSince >= HintDelay : hintShown && AlwaysOpen && !busy && now - hintLeftAt < HintLinger;
            if (hint == hintShown) return;
            hintShown = hint;
            if (!hint) { DismissActivity("notch-hint"); return; }
            // The lowest priority and no time limit: any real activity goes first.
            ShowActivity(new Activity { Key = "notch-hint", Priority = 0, Duration = 0, Width = HintW, Draw = DrawNotchHint });
        }

        /// The island's content: a Ctrl key and "Hold to use it", a hairline, then the opacity
        /// slider (a half-filled circle, the track with its knob, the percentage), in the same
        /// style as the volume popup.
        void DrawNotchHint(int l, int r, int b, float a)
        {
            float s = scale;
            int x = l + (int)Math.Round(4 * s);
            int keyW = Measure("Ctrl", fontSmall) + (int)Math.Round(12 * s), keyH = (int)Math.Round(18 * s), ky = (b - keyH) / 2;
            using (var path = RoundRect(new RectangleF(x + 0.5f, ky + 0.5f, keyW - 1, keyH - 1), 4f * s))
            using (var pen = new Pen(Gray(170, a), 1f))
                cg.DrawPath(pen, path);
            PutText("Ctrl", fontSmall, 225, a, x + keyW / 2, b, 0, true);
            x = PutText("Hold to use it", fontLabel, 200, a, x + keyW + (int)Math.Round(8 * s), b, -1, true);

            x += (int)Math.Round(14 * s);
            using (var pen = new Pen(Gray(70, a), 1f))
                cg.DrawLine(pen, x + 0.5f, b * 0.28f, x + 0.5f, b * 0.72f);
            x += (int)Math.Round(14 * s);

            // The opacity glyph: a circle, its left half filled.
            float d = 12 * s, cy = b / 2f;
            var dot = new RectangleF(x, cy - d / 2, d, d);
            using (var pen = new Pen(Gray(220, a), 1.3f * s)) cg.DrawEllipse(pen, dot);
            using (var half = new SolidBrush(Gray(220, a))) cg.FillPie(half, dot.X, dot.Y, d, d, 90, 180);
            x += (int)Math.Ceiling(d) + (int)Math.Round(12 * s);

            int valueRight = r - (int)Math.Round(4 * s);
            int valueLeft = valueRight - Measure("100%", fontValue);
            PutText(opacity + "%", fontValue, 255, a, valueRight, b, 1, true);
            int trackRight = valueLeft - (int)Math.Round(12 * s);
            if (trackRight - x < 30 * s) { barTrack = RectangleF.Empty; return; }
            int th = Math.Max(3, (int)Math.Round(5 * s)), ty = (b - th) / 2;
            var track = new RectangleF(x, ty, trackRight - x, th);
            barTrack = new RectangleF(track.X, track.Y + rowOffset, track.Width, track.Height);
            using (var back = new SolidBrush(Gray(60, a)))
            using (var path = RoundRect(track, th / 2f))
                cg.FillPath(back, path);
            float level = opacity / 100f, fill = track.Width * level;
            using (var brush = new SolidBrush(Dim(Color.White, a)))
            using (var path = RoundRect(new RectangleF(track.X, track.Y, Math.Max(fill, th), th), th / 2f))
                cg.FillPath(brush, path);
            // The knob, so it reads as something to drag.
            float k = 13 * s, kx = Math.Max(track.X, Math.Min(track.Right, track.X + fill)) - k / 2;
            using (var knob = new SolidBrush(Gray(245, a))) cg.FillEllipse(knob, kx, cy - k / 2, k, k);
        }

        /// Eases the fade in and out (0.18 s). True when settled.
        bool StepPeek(double dt)
        {
            float goal = peekWanted ? 1 : 0, step = (float)(dt / 0.18);
            peek = goal > peek ? Math.Min(goal, peek + step) : Math.Max(goal, peek - step);
            return peek == goal;
        }

        /// A press on the island (it takes clicks without Ctrl, like the pin): on or near the
        /// slider it sets the opacity and follows the pointer until released; elsewhere on the
        /// island it does nothing.
        bool OnBarPress(Point point)
        {
            if (!HintOnScreen || !island.Contains(point)) return false;
            if (barTrack.IsEmpty || point.X < barTrack.X - 10 * scale || point.X > barTrack.Right + 10 * scale) return true;
            barDragging = true;
            Capture = true;
            MoveBar(point.X);
            return true;
        }

        void MoveBar(float x)
        {
            if (barTrack.IsEmpty) return;
            float f = (x - barTrack.X) / barTrack.Width;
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
            bool ctrl = Held(0x11); // VK_CONTROL
            // The pin, the shelf's tray and the hint's island (its slider) always take clicks, so they work
            // without Ctrl; and files dragged in from another app can be dropped on the shelf.
            Point pointer = PointerNow;
            var local = new Point(pointer.X - origin.X, pointer.Y - origin.Y);
            bool overButton = (!pinRect.IsEmpty && pinRect.Contains(local)) || (!shelfButton.IsEmpty && shelfButton.Contains(local))
                || (HintOnScreen && island.Contains(local));
            bool buttonHeld = Held(0x01); // VK_LBUTTON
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

        /// The exe's own icon, for WinNotch's windows (the tray's is made for a dark taskbar).
        internal static Icon AppIcon()
        {
            try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { return TrayIcon(); }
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
