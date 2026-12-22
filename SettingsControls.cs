// The settings window's own controls: Windows Forms' flat ones draw white frames, grey boxes and
// near-black disabled text on a dark window. These keep the standard behavior (keyboard, focus,
// screen readers) and only draw differently.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace WinNotch
{
    static class DarkUI
    {
        public static readonly Color Back = Color.FromArgb(32, 32, 32);
        public static readonly Color Field = Color.FromArgb(48, 48, 48);
        public static readonly Color FieldHot = Color.FromArgb(58, 58, 58);
        public static readonly Color Edge = Color.FromArgb(84, 84, 84);
        public static readonly Color EdgeHot = Color.FromArgb(140, 140, 140);
        public static readonly Color Muted = Color.FromArgb(165, 165, 165);
        public static readonly Color Off = Color.FromArgb(128, 128, 128); // what can't be used now
        public static readonly Color Accent = Color.FromArgb(70, 155, 255);

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = radius * 2;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static void Box(Graphics g, RectangleF r, float radius, Color fill, Color edge)
        {
            using (var path = Round(r, radius))
            using (var brush = new SolidBrush(fill))
            using (var pen = new Pen(edge))
            {
                g.FillPath(brush, path);
                g.DrawPath(pen, path);
            }
        }

        public const TextFormatFlags OneLine = TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
    }

    /// The box or the circle and its words, drawn alike for the two.
    static class DarkMark
    {
        public static Size Measure(Control c, float s)
        {
            var text = TextRenderer.MeasureText(c.Text, c.Font, new Size(int.MaxValue, int.MaxValue), DarkUI.OneLine);
            return new Size((int)Math.Ceiling(24 * s) + text.Width + (int)Math.Ceiling(4 * s), Math.Max((int)Math.Ceiling(22 * s), text.Height + 2));
        }

        public static void Paint(Graphics g, Control c, float s, bool on, bool round, bool hot, bool ring)
        {
            g.Clear(c.BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float d = (float)Math.Round(16 * s), y = (float)Math.Floor((c.Height - d) / 2);
            var box = new RectangleF(0.5f, y + 0.5f, d - 1, d - 1);
            Color fill = !on ? DarkUI.Field : c.Enabled ? DarkUI.Accent : Color.FromArgb(82, 82, 82);
            Color edge = on ? fill : !c.Enabled ? Color.FromArgb(66, 66, 66) : hot ? DarkUI.EdgeHot : Color.FromArgb(112, 112, 112);
            DarkUI.Box(g, box, round ? (d - 1) / 2 : 4 * s, fill, edge);
            if (on)
            {
                Color ink = c.Enabled ? Color.FromArgb(10, 22, 40) : Color.FromArgb(170, 170, 170);
                if (round)
                    using (var dot = new SolidBrush(ink)) g.FillEllipse(dot, d * 0.31f, y + d * 0.31f, d * 0.38f, d * 0.38f);
                else
                    using (var pen = new Pen(ink, 1.9f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                        g.DrawLines(pen, new[] { new PointF(d * 0.27f, y + d * 0.52f), new PointF(d * 0.43f, y + d * 0.68f), new PointF(d * 0.74f, y + d * 0.34f) });
            }
            int x = (int)Math.Round(24 * s);
            TextRenderer.DrawText(g, c.Text, c.Font, new Rectangle(x, 0, c.Width - x, c.Height), c.Enabled ? c.ForeColor : DarkUI.Off, c.BackColor, DarkUI.OneLine);
            if (ring)
                using (var path = DarkUI.Round(new RectangleF(x - 4 * s, 0.5f, c.Width - x + 4 * s - 1.5f, c.Height - 1.5f), 3 * s))
                using (var pen = new Pen(DarkUI.Accent)) g.DrawPath(pen, path);
        }
    }

    sealed class DarkCheck : CheckBox
    {
        readonly float s;
        bool hot;
        public DarkCheck(float s) { this.s = s; SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); BackColor = DarkUI.Back; }
        public override Size GetPreferredSize(Size proposed) { return DarkMark.Measure(this, s); }
        protected override void OnMouseEnter(EventArgs e) { hot = true; base.OnMouseEnter(e); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { hot = false; base.OnMouseLeave(e); Invalidate(); }
        protected override void OnPaint(PaintEventArgs e) { DarkMark.Paint(e.Graphics, this, s, Checked, false, hot, Focused && ShowFocusCues); }
    }

    sealed class DarkRadio : RadioButton
    {
        readonly float s;
        bool hot;
        public DarkRadio(float s) { this.s = s; SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); BackColor = DarkUI.Back; }
        public override Size GetPreferredSize(Size proposed) { return DarkMark.Measure(this, s); }
        protected override void OnMouseEnter(EventArgs e) { hot = true; base.OnMouseEnter(e); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { hot = false; base.OnMouseLeave(e); Invalidate(); }
        protected override void OnPaint(PaintEventArgs e) { DarkMark.Paint(e.Graphics, this, s, Checked, true, hot, Focused && ShowFocusCues); }
    }

    sealed class DarkButton : Button
    {
        readonly float s;
        bool hot, down;
        public DarkButton(float s) { this.s = s; SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); }
        protected override void OnMouseEnter(EventArgs e) { hot = true; base.OnMouseEnter(e); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { hot = down = false; base.OnMouseLeave(e); Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; base.OnMouseDown(e); Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; base.OnMouseUp(e); Invalidate(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(DarkUI.Back);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color fill = !Enabled ? Color.FromArgb(38, 38, 38) : down ? Color.FromArgb(42, 42, 42) : hot ? Color.FromArgb(64, 64, 64) : DarkUI.Field;
            Color edge = !Enabled ? Color.FromArgb(58, 58, 58) : Focused && ShowFocusCues ? DarkUI.Accent : DarkUI.Edge;
            DarkUI.Box(g, new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 5 * s, fill, edge);
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, Enabled ? ForeColor : DarkUI.Off, fill, DarkUI.OneLine | TextFormatFlags.HorizontalCenter);
        }
    }

    /// A text box with a grey hint while it's empty (Windows' own is too dark to read here).
    sealed class CueBox : TextBox
    {
        string cue = "";
        public string Cue { get { return cue; } set { cue = value; Invalidate(); } }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg != 0x000F || TextLength > 0 || cue.Length == 0) return; // WM_PAINT
            using (var g = Graphics.FromHwnd(Handle))
                TextRenderer.DrawText(g, cue, Font, ClientRectangle, Color.FromArgb(150, 150, 150), BackColor, DarkUI.OneLine | TextFormatFlags.EndEllipsis);
        }

        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); if (TextLength == 0) Invalidate(); }
    }

    /// The frame around a text box, like the lists' and the buttons'.
    sealed class DarkField : Panel
    {
        readonly float s;
        public readonly CueBox Box = new CueBox { BorderStyle = BorderStyle.None, BackColor = DarkUI.Field, ForeColor = Color.White };

        public DarkField(float s)
        {
            this.s = s;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.IBeam;
            Controls.Add(Box);
            Box.Enter += delegate { Invalidate(); };
            Box.Leave += delegate { Invalidate(); };
            Box.FontChanged += delegate { PlaceBox(); };
        }

        void PlaceBox() { Box.SetBounds((int)(8 * s), (Height - Box.Height) / 2, Width - (int)(14 * s), Box.Height); }
        protected override void OnLayout(LayoutEventArgs e) { base.OnLayout(e); PlaceBox(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Box.Focus(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(DarkUI.Back);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            DarkUI.Box(e.Graphics, new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 5 * s, DarkUI.Field, Box.Focused ? DarkUI.Accent : DarkUI.Edge);
        }
    }

    /// A drop-down list: the closed face drawn whole over Windows' own, the items dark.
    sealed class DarkCombo : ComboBox
    {
        readonly float s;
        bool hot;

        public DarkCombo(float s)
        {
            this.s = s;
            DropDownStyle = ComboBoxStyle.DropDownList;
            DrawMode = DrawMode.OwnerDrawFixed;
            FlatStyle = FlatStyle.Flat;
            BackColor = DarkUI.Field;
            ForeColor = Color.White;
            ItemHeight = (int)Math.Round(22 * s);
        }

        protected override void OnMouseEnter(EventArgs e) { hot = true; base.OnMouseEnter(e); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { hot = false; base.OnMouseLeave(e); Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index < 0 || (e.State & DrawItemState.ComboBoxEdit) != 0) return; // the face: below
            bool picked = (e.State & DrawItemState.Selected) != 0;
            Color back = picked ? Color.FromArgb(70, 70, 70) : DarkUI.Field;
            using (var brush = new SolidBrush(back)) e.Graphics.FillRectangle(brush, e.Bounds);
            var text = e.Bounds;
            text.X += (int)(9 * s); text.Width -= (int)(12 * s);
            TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, text, e.Index == SelectedIndex ? Color.FromArgb(130, 188, 255) : Color.White, back,
                DarkUI.OneLine | TextFormatFlags.EndEllipsis);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg != 0x000F || Width < 4) return; // WM_PAINT
            using (var screen = Graphics.FromHwnd(Handle))
            using (var buffer = BufferedGraphicsManager.Current.Allocate(screen, ClientRectangle))
            {
                PaintFace(buffer.Graphics);
                buffer.Render(screen);
            }
        }

        void PaintFace(Graphics g)
        {
            g.Clear(DarkUI.Back);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color fill = !Enabled ? Color.FromArgb(38, 38, 38) : hot || DroppedDown ? DarkUI.FieldHot : DarkUI.Field;
            Color edge = !Enabled ? Color.FromArgb(58, 58, 58) : Focused ? DarkUI.Accent : DarkUI.Edge;
            DarkUI.Box(g, new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 5 * s, fill, edge);
            var text = new Rectangle((int)(10 * s), 0, Width - (int)(38 * s), Height);
            TextRenderer.DrawText(g, SelectedIndex < 0 ? "" : GetItemText(SelectedItem), Font, text, Enabled ? Color.White : DarkUI.Off, fill, DarkUI.OneLine | TextFormatFlags.EndEllipsis);
            float x = Width - 17 * s, y = Height / 2f - 1.5f * s, w = 4 * s;
            using (var pen = new Pen(Enabled ? Color.FromArgb(200, 200, 200) : DarkUI.Off, 1.5f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(pen, new[] { new PointF(x - w, y), new PointF(x, y + w), new PointF(x + w, y) });
        }
    }

    /// A slider like the notch's own. It's a TrackBar underneath, for the keys and screen readers;
    /// a click goes straight to that place.
    sealed class DarkSlider : TrackBar
    {
        readonly float s;
        bool dragging;

        public DarkSlider(float s)
        {
            this.s = s;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            AutoSize = false;
            BackColor = DarkUI.Back;
            Cursor = Cursors.Hand;
        }

        float Inset { get { return 9 * s; } }

        void Pick(int x)
        {
            float u = Math.Max(0, Math.Min(1, (x - Inset) / Math.Max(1, Width - 2 * Inset)));
            Value = Minimum + (int)Math.Round(u * (Maximum - Minimum));
        }

        protected override void WndProc(ref Message m)
        {
            // The mouse is handled here alone: Windows' own thumb isn't where this one is drawn.
            if (m.Msg == 0x0201 || m.Msg == 0x0203) { Focus(); dragging = Capture = true; Pick((short)((long)m.LParam & 0xFFFF)); return; }
            if (m.Msg == 0x0200) { if (dragging) Pick((short)((long)m.LParam & 0xFFFF)); return; }
            if (m.Msg == 0x0202) { dragging = Capture = false; return; }
            if (m.Msg == 0x0215) dragging = false; // WM_CAPTURECHANGED
            base.WndProc(ref m);
        }

        protected override void OnValueChanged(EventArgs e) { base.OnValueChanged(e); Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(DarkUI.Back);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float u = (Value - Minimum) / (float)Math.Max(1, Maximum - Minimum), x = Inset + u * (Width - 2 * Inset), y = Height / 2f, t = 4 * s, r = 8 * s;
            using (var rail = DarkUI.Round(new RectangleF(Inset - t / 2, y - t / 2, Width - 2 * Inset + t, t), t / 2))
            using (var brush = new SolidBrush(Color.FromArgb(76, 76, 76))) g.FillPath(brush, rail);
            using (var done = DarkUI.Round(new RectangleF(Inset - t / 2, y - t / 2, Math.Max(t, x - Inset + t), t), t / 2))
            using (var brush = new SolidBrush(DarkUI.Accent)) g.FillPath(brush, done);
            using (var brush = new SolidBrush(Color.White)) g.FillEllipse(brush, x - r, y - r, 2 * r, 2 * r);
            if (Focused && ShowFocusCues)
                using (var pen = new Pen(DarkUI.Accent, 1.5f * s)) g.DrawEllipse(pen, x - r, y - r, 2 * r, 2 * r);
        }
    }
}
