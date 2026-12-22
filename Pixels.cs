// The parts of a frame that GDI+ takes too long over, written straight into the pixels: the
// shadow around the shape, the content's way into the window, the visualizer's bars and dots.
// They come out as before (edges anti-aliased by how much of a pixel they cover), in about a
// twentieth of the time.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace WinNotch
{
    sealed partial class NotchWindow
    {
        /// Where FillBox may draw, in canvas pixels; empty: everywhere.
        Rectangle pixelClip;

        // MARK: Content into the window

        /// Copies the content buffer into the window surface with full alpha (it's solid black
        /// underneath), row by row between a shape's straight sides, narrowing through its bottom
        /// corners.
        unsafe void CopyContent(float x0, float w, float top, float h, float rt, float rb)
        {
            float cornerTop = h - rb;
            int rows = (int)Math.Floor(h), y0 = (int)Math.Round(top);
            for (int y = 0; y < rows && y0 + y < canvasH; y++)
            {
                float inset = 0;
                if (y + 1 > cornerTop)
                {
                    float dy = y + 1 - cornerTop;
                    if (dy >= rb) continue;
                    inset = rb - (float)Math.Sqrt(rb * rb - dy * dy);
                }
                int from = Math.Max(0, (int)Math.Ceiling(x0 + rt + inset));
                int width = Math.Min(canvasW, (int)Math.Floor(x0 + w - rt - inset)) - from;
                if (width <= 0) continue;
                long offset = ((long)(y0 + y) * canvasW + from) * 4;
                uint* read = (uint*)((byte*)contentBits + offset), write = (uint*)((byte*)dibBits + offset);
                int i = 0;
                for (; i + 1 < width; i += 2) *(ulong*)(write + i) = *(ulong*)(read + i) | 0xFF000000FF000000UL;
                if (i < width) write[i] = read[i] | 0xFF000000U;
            }
        }

        // MARK: Shadow

        /// A soft shadow around a shape (see NotchPath) whose top edge is at `top`: nine faint
        /// outlines, each wider than the last, 3 DIPs down. Only outside it (the rest is covered
        /// by the shape), and over what's there only where it's darker.
        unsafe void DrawShadow(float x0, float w, float top, float h, float rt, float rb, float amount)
        {
            const int steps = 9;
            float s = scale, drop = 3 * s, step = 1.3f * s, reach = steps * step + 1;
            int each = (int)(4 * amount);
            if (each <= 0) return;
            // How dark, by the distance from the outline, in eighths of a pixel.
            var dark = new byte[(int)(reach * 8) + 2];
            for (int i = 0; i < dark.Length; i++)
            {
                double clear = 1;
                for (int k = 1; k <= steps; k++) clear *= 1 - each / 255.0 * Clamp01(k * step - i / 8f + 0.5f);
                dark[i] = (byte)Math.Round(255 * (1 - clear));
            }
            float side = x0 + rt, floor = h - rb, cornerX = side + rb;
            uint* bits = (uint*)dibBits;
            int left = Math.Max(0, (int)Math.Floor(x0 - reach)), inner = Math.Min(canvasW / 2, (int)Math.Ceiling(cornerX));
            int first = Math.Max(0, (int)Math.Floor(top)), last = Math.Min(canvasH - 1, (int)Math.Ceiling(top + h + drop + reach));
            int mirror = (int)Math.Round(2 * x0 + w) - 1; // the other side's pixel for x is mirror - x
            for (int y = first; y <= last; y++)
            {
                uint* line = bits + (long)y * canvasW;
                float down = y + 0.5f - top - drop;
                bool below = y >= top + h - rb - 1; // the bottom corners' rows and under
                int end = below ? inner : Math.Min(inner, (int)Math.Ceiling(side) + 1);
                for (int x = left; x < end; x++)
                {
                    float at = x + 0.5f, d;
                    if (down < rt)
                    {
                        // The top corner curves outward, into the edge above.
                        if (at >= x0) { float a = at - x0, b = rt - down; d = Math.Abs(rt - (float)Math.Sqrt(a * a + b * b)); }
                        else { float a = x0 - at, b = Math.Max(0, down); d = (float)Math.Sqrt(a * a + b * b); }
                    }
                    else if (down <= floor) d = Math.Abs(side - at);
                    else if (at < cornerX) { float a = cornerX - at, b = down - floor; d = Math.Abs((float)Math.Sqrt(a * a + b * b) - rb); }
                    else d = Math.Abs(h - down);
                    int i = (int)(d * 8);
                    if (i >= dark.Length) continue;
                    uint shade = (uint)dark[i] << 24;
                    if (shade > line[x]) line[x] = shade;
                    int over = mirror - x;
                    if (over >= 0 && over < canvasW && shade > line[over]) line[over] = shade;
                }
                if (!below || y < (int)(top + h) - 1) continue;
                int along = (int)(Math.Abs(h - down) * 8);
                if (along >= dark.Length) continue;
                uint flat = (uint)dark[along] << 24;
                for (int x = inner; x <= mirror - inner; x++) if (flat > line[x]) line[x] = flat;
            }
        }

        /// The surface see-through again.
        unsafe void ClearSurface()
        {
            ulong* p = (ulong*)dibBits;
            long n = (long)canvasW * canvasH / 2;
            for (long i = 0; i < n; i++) p[i] = 0;
            if ((canvasW * canvasH & 1) != 0) ((uint*)dibBits)[(long)canvasW * canvasH - 1] = 0;
        }

        // MARK: Bars and dots

        /// A rectangle with rounded corners in the content, its color changing from top to bottom
        /// (rowColors, from row `rowsFrom`) or one color. The caller flushes GDI+ and GDI first.
        unsafe void FillBox(float x, float y, float w, float h, float radius, uint color, uint[] rowColors = null, int rowsFrom = 0)
        {
            int x0 = Math.Max(0, (int)Math.Floor(x)), x1 = Math.Min(canvasW, (int)Math.Ceiling(x + w));
            int y0 = Math.Max(0, (int)Math.Floor(y)), y1 = Math.Min(canvasH, (int)Math.Ceiling(y + h));
            if (!pixelClip.IsEmpty)
            {
                x0 = Math.Max(x0, pixelClip.Left); x1 = Math.Min(x1, pixelClip.Right);
                y0 = Math.Max(y0, pixelClip.Top); y1 = Math.Min(y1, pixelClip.Bottom);
            }
            float cx = x + w / 2, cy = y + h / 2, hw = w / 2, hh = h / 2;
            radius = Math.Min(radius, Math.Min(hw, hh));
            uint* bits = (uint*)contentBits;
            for (int row = y0; row < y1; row++)
            {
                uint* line = bits + (long)row * canvasW;
                if (rowColors != null) color = rowColors[Math.Max(0, Math.Min(rowColors.Length - 1, row - rowsFrom))];
                float dy = Math.Abs(row + 0.5f - cy), qy = dy - hh + radius;
                float rowCover = Math.Min(1, hh - dy + 0.5f);
                // Between the corners (or the sides' edges) a row is all one color.
                float round = Math.Max(1, qy > 0 ? radius : 1);
                int solid0 = Math.Max(x0, (int)Math.Ceiling(x + round)), solid1 = Math.Min(x1, (int)Math.Floor(x + w - round));
                bool solid = rowCover >= 0.996f && solid1 > solid0;
                if (solid) for (int col = solid0; col < solid1; col++) line[col] = color;
                for (int col = x0; col < x1; col++)
                {
                    if (solid && col == solid0) { col = solid1 - 1; continue; }
                    float dx = Math.Abs(col + 0.5f - cx), qx = dx - hw + radius, cover;
                    if (qx > 0 && qy > 0) cover = radius - (float)Math.Sqrt(qx * qx + qy * qy) + 0.5f;
                    else cover = Math.Min(rowCover, hw - dx + 0.5f);
                    if (cover >= 0.996f) line[col] = color;
                    else if (cover > 0.004f) line[col] = Blend(line[col], color, (uint)(cover * 256));
                }
            }
        }

        /// Text's cut-off end fading into what's behind it: all `back` at the end, none of it
        /// `w` pixels in.
        unsafe void FadeEdge(int x, int y, int w, int h, Color back, bool left)
        {
            cg.Flush(FlushIntention.Sync);
            Native.GdiFlush();
            var area = Rectangle.Intersect(new Rectangle(x, y, w, h), new Rectangle(0, 0, canvasW, canvasH));
            if (!pixelClip.IsEmpty) area.Intersect(pixelClip);
            uint color = Bgra(back);
            for (int col = area.Left; col < area.Right; col++)
            {
                float t = (col + 0.5f - x) / w;
                uint k = (uint)(256 * (left ? 1 - t : t));
                uint* p = (uint*)contentBits + (long)area.Top * canvasW + col;
                for (int row = area.Top; row < area.Bottom; row++, p += canvasW) *p = Blend(*p, color, k);
            }
        }

        static uint Blend(uint under, uint over, uint k)
        {
            uint rb = ((under & 0xFF00FF) * (256 - k) + (over & 0xFF00FF) * k) >> 8 & 0xFF00FF;
            uint g = ((under & 0x00FF00) * (256 - k) + (over & 0x00FF00) * k) >> 8 & 0x00FF00;
            return 0xFF000000 | rb | g;
        }

        static uint Bgra(Color c) { return 0xFF000000 | (uint)c.R << 16 | (uint)c.G << 8 | c.B; }
    }
}
