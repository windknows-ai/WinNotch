// Display modes, the shortcut that cycles them, click-through, opacity and the tray icon.
//
//   Default (AlwaysBump)        the bump; opens when pointed at, collapses when left
//   Auto                        the notch over the desktop, the bump over windows
//   Always open (AlwaysNotch)   the notch stays open
//   Always open with charts     the notch and the detail charts stay open
//
// Ctrl+Alt+N cycles: your default (Default or Auto) → Always open → Always open with charts →
// back. In the two always-open modes the notch is click-through, so it never blocks what's
// behind it; hold Ctrl to use it. The tray icon has the same menu, so settings stay reachable.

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

        /// From Poll: in the always-open modes, clicks pass through the notch unless Ctrl is
        /// held. (The pointer is still watched, so hovering works either way.)
        void UpdateClickThrough()
        {
            bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0; // VK_CONTROL
            // The pin and the shelf's tray always take clicks, so they work without Ctrl; and files
            // dragged in from another app can be dropped on the shelf.
            Point pointer = Cursor.Position;
            var local = new Point(pointer.X - origin.X, pointer.Y - origin.Y);
            bool overButton = (!pinRect.IsEmpty && pinRect.Contains(local)) || (!shelfButton.IsEmpty && shelfButton.Contains(local));
            bool buttonHeld = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0; // VK_LBUTTON
            bool fileComing = buttonHeld && (notchRect.Contains(pointer) || (dTarget > 0.5 && DetailRect().Contains(pointer)));
            bool through = AlwaysOpen && !ctrl && !overButton && !fileComing && !fileDragOver && !dragging && !seeking && !volumeDragging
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
