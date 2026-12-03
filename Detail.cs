// The detail view: hover over the open notch for a moment and it grows a row of cards below
// the header, one per shown group, each with a chart of its last minute in the manner of Task
// Manager: a grid, a line, and a soft fill under it.
//
// CPU, RAM and network are recorded every second all the time, so their charts are full the
// moment the detail opens. The frame-rate chart is rebuilt from the frame timestamps the ETW
// counter already keeps. The GPU is only read while the notch is open (so a laptop's GPU can
// sleep), so its chart starts when the notch opened.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace WinNotch
{
    /// The last minute of one reading, once a second. NaN marks seconds with no reading.
    sealed class History
    {
        public const int Length = 60;
        readonly float[] values = new float[Length];
        int head;

        public History()
        {
            for (int i = 0; i < Length; i++) values[i] = float.NaN;
        }

        public void Push(float value)
        {
            values[head] = value;
            head = (head + 1) % Length;
        }

        /// Oldest first.
        public float[] ToArray()
        {
            var result = new float[Length];
            for (int i = 0; i < Length; i++) result[i] = values[(head + i) % Length];
            return result;
        }
    }

    sealed partial class NotchWindow
    {
        // Sizes in DIPs.
        const float DetailH = 118f;        // height the detail adds below the header
        const float DetailBottom = 22f;    // bottom corner radius when it's open
        const float CardMinW = 190f, CardGap = 10f, CardInset = 10f, CardPad = 10f;
        const double DetailDelay = 2.5;    // seconds of hovering before it opens

        double dp, dv, dTarget;            // detail spring: 0 closed, 1 open
        float detailWTarget;               // the notch's width with the detail open
        double dwellSince = -1;

        readonly History cpuHistory = new History(), memHistory = new History(), gpuHistory = new History();
        readonly History downHistory = new History(), upHistory = new History();
        float[] fpsHistory = new float[0];
        ulong memUsed, memTotal;

        static readonly Group[] ChartGroups = { Group.Cpu, Group.Ram, Group.Gpu, Group.Fps, Group.Network, Group.Media };

        static float CardMin(Group group) { return CardMinW; }

        static readonly Color CpuColor = Color.FromArgb(70, 155, 255);
        static readonly Color MemColor = Color.FromArgb(180, 120, 255);
        static readonly Color GpuColor = Color.FromArgb(80, 210, 120);
        static readonly Color FpsColor = Color.FromArgb(255, 172, 60);
        static readonly Color UpColor = Color.FromArgb(255, 110, 110);

        /// The groups that get a card: in the order they were dragged into, else as they're
        /// arranged in the header.
        List<Group> CardGroups()
        {
            List<Group> left, right;
            Arrange(out left, out right);
            var cards = new List<Group>();
            foreach (var g in left) if (Array.IndexOf(ChartGroups, g) >= 0) cards.Add(g);
            foreach (var g in right) if (Array.IndexOf(ChartGroups, g) >= 0) cards.Add(g);
            if (cardOrder.Count > 0)
            {
                var header = new List<Group>(cards);
                cards.Sort((a, b) =>
                {
                    int ia = cardOrder.IndexOf(a), ib = cardOrder.IndexOf(b);
                    if (ia < 0) ia = cardOrder.Count + header.IndexOf(a); // new ones go last
                    if (ib < 0) ib = cardOrder.Count + header.IndexOf(b);
                    return ia.CompareTo(ib);
                });
            }
            return cards;
        }

        // MARK: Rearranging the cards

        // A long press on a card lifts it; it follows the pointer and the others make room.
        readonly List<Group> cardOrder = new List<Group>();
        readonly List<KeyValuePair<Group, RectangleF>> cardRects = new List<KeyValuePair<Group, RectangleF>>();
        bool cardPressing, cardDragging;
        double cardPressTime;
        Point cardPressPoint;
        Group cardDragGroup;
        float cardDragX, cardGrab;   // the lifted card's left edge; where it was grabbed
        int cardDropIndex;

        void LoadCardOrder()
        {
            cardOrder.Clear();
            foreach (string name in (Settings.Get("cardOrder") ?? "").Split(','))
            {
                Group group;
                if (Enum.TryParse(name.Trim(), out group) && !cardOrder.Contains(group)) cardOrder.Add(group);
            }
        }

        /// A press on the charts that didn't land on a button: maybe the start of a long press.
        void OnCardPress(Point point)
        {
            foreach (var pair in cardRects)
                if (pair.Value.Contains(point))
                {
                    cardPressing = true;
                    cardPressTime = Now;
                    cardPressPoint = point;
                    cardDragGroup = pair.Key;
                    cardGrab = point.X - pair.Value.X;
                    return;
                }
        }

        /// From Poll: held long enough, the card lifts.
        void CheckCardPress(double now)
        {
            if (!cardPressing || now - cardPressTime < LongPress) return;
            cardPressing = false;
            cardDragging = true;
            Capture = true;
            MoveCard(cardPressPoint.X);
            Program.Log("cards: lifted " + cardDragGroup);
        }

        void MoveCard(int pointerX)
        {
            if (cardRects.Count == 0) return;
            float first = cardRects[0].Value.X, last = cardRects[cardRects.Count - 1].Value.X;
            cardDragX = Math.Max(first, Math.Min(last, pointerX - cardGrab));
            // The drop slot: whichever slot's left edge the card's left edge is nearest.
            float slot = cardRects.Count > 1 ? (last - first) / (cardRects.Count - 1) : 1;
            cardDropIndex = Math.Max(0, Math.Min(cardRects.Count - 1, (int)Math.Round((cardDragX - first) / slot)));
            Render();
        }

        void OnCardPointerMove(Point point)
        {
            if (cardPressing && (Math.Abs(point.X - cardPressPoint.X) > PressSlop || Math.Abs(point.Y - cardPressPoint.Y) > PressSlop))
                cardPressing = false; // moved before the long press: not a drag
            if (cardDragging) MoveCard(point.X);
        }

        void OnCardRelease()
        {
            // A click (released before the long press) on the Now Playing card grows it.
            bool click = cardPressing;
            cardPressing = false;
            if (click && cardDragGroup == Group.Media && !musicExpanded)
            {
                ExpandMusic();
                return;
            }
            if (!cardDragging) return;
            cardDragging = false;
            Capture = false;
            var cards = CardGroups();
            cards.Remove(cardDragGroup);
            cards.Insert(Math.Min(cardDropIndex, cards.Count), cardDragGroup);
            cardOrder.Clear();
            cardOrder.AddRange(cards);
            var names = new List<string>();
            foreach (var g in cards) names.Add(g.ToString());
            Settings.Set("cardOrder", string.Join(",", names.ToArray()));
            Program.Log("cards: order " + Settings.Get("cardOrder"));
            Render();
        }

        /// Wide enough for every card at its minimum width, and never narrower than the header.
        float DetailWidth()
        {
            if (detailPage == DetailPage.Music) return Math.Min(Math.Max(headerWTarget, MusicWidth), maxNotchW);
            var cards = CardGroups();
            if (cards.Count == 0) return headerWTarget;
            float needed = (cards.Count - 1) * CardGap + 2 * (NotchTop + CardInset);
            foreach (var g in cards) needed += CardMin(g);
            return Math.Min(Math.Max(headerWTarget, needed), maxNotchW);
        }

        /// Where the open detail sits on screen, for keeping it open while the pointer is over it.
        Rectangle DetailRect()
        {
            int w = (int)(detailWTarget * scale), h = (int)((NotchH + DetailHeight) * scale);
            return new Rectangle(screen.X + (screen.Width - w) / 2, screen.Y, w, h);
        }

        void SetDetail(bool open)
        {
            double t = open ? 1 : 0;
            if (t == dTarget) return;
            dTarget = t;
            SizeCanvas(false); // room for the wider shape before it animates in
            UpdateSensorNeeds();
            if (open)
            {
                sensors.Poke();
                RecordFrames();
            }
            Program.Log("detail: " + (open ? "open" : "closed"));
            StartAnimation();
        }

        /// Read the displayed items, plus the data needed by the charts and alerts.
        void UpdateSensorNeeds()
        {
            var needed = shown;
            if (dTarget > 0.5 && Shows(Group.Cpu)) needed |= Item.CpuTemp | Item.CpuClock | Item.CpuPower;
            bool gpuShown = Shows(Group.Gpu);
            if (gpuShown)
            {
                needed |= Item.Gpu; // The GPU chart tracks utilization even if the header only shows temperature.
                if (dTarget > 0.5 || gpuBackground) needed |= Item.GpuTemp | Item.GpuClock | Item.GpuPower;
            }
            bool alerts = (live & LiveKind.Alerts) != 0;
            if (alerts) needed |= Item.CpuTemp;
            if (alerts && gpuBackground) needed |= Item.GpuTemp;
            sensors.Needed = (int)needed;
            sensors.GpuAlways = gpuBackground && (gpuShown || alerts);
        }

        /// Once a second, from the metrics tick.
        void RecordHistory()
        {
            cpuHistory.Push((float)cpu);
            memHistory.Push((float)mem);
            gpuHistory.Push((target > 0.5 || sensors.GpuAlways) && Shows(Group.Gpu) ? sensors.GpuUsage : float.NaN);
            bool network = Shows(Item.Network);
            downHistory.Push(network ? (float)netDown : float.NaN);
            upHistory.Push(network ? (float)netUp : float.NaN);
            if (dTarget > 0.5) RecordFrames();
        }

        void RecordFrames()
        {
            if (frames.Running && Shows(Group.Fps)) fpsHistory = frames.History(AppProcesses(), History.Length);
        }

        // MARK: Drawing

        /// The cards, side by side below the header, inside the notch's straight sides.
        void DrawDetail(float x0, float w, float h, float rt, float alpha)
        {
            float s = scale;
            var cards = CardGroups();
            if (cards.Count == 0) return;
            float left = x0 + rt + CardInset * s, right = x0 + w - rt - CardInset * s;
            float top = NotchH * s + 2 * s, bottom = h - CardInset * s;
            if (bottom - top < 30 * s || right - left < 40 * s) return;

            // Equal slots. While a card is lifted, the others fill the slots around its drop
            // slot, and it's drawn last, following the pointer.
            float gap = CardGap * s;
            float cardW = (right - left - (cards.Count - 1) * gap) / cards.Count;
            cardRects.Clear();
            if (expandMix > 0 && cards.Contains(Group.Media))
            {
                DrawExpanding(cards, left, top, right, bottom, cardW, gap, alpha);
                return;
            }
            for (int i = 0; i < cards.Count; i++)
                cardRects.Add(new KeyValuePair<Group, RectangleF>(cards[i], new RectangleF(left + i * (cardW + gap), top, cardW, bottom - top)));
            if (!cardDragging || !cards.Contains(cardDragGroup))
            {
                foreach (var pair in cardRects) DrawCard(pair.Key, pair.Value, alpha);
                return;
            }
            var others = new List<Group>(cards);
            others.Remove(cardDragGroup);
            int slot = 0;
            foreach (var g in others)
            {
                if (slot == cardDropIndex) slot++;
                DrawCard(g, cardRects[slot].Value, alpha * 0.85f);
                slot++;
            }
            var lifted = new RectangleF(cardDragX, top - 3 * s, cardW, bottom - top);
            using (var ring = new Pen(Gray(90, alpha), 1.5f * s))
            using (var path = RoundRect(RectangleF.Inflate(lifted, 1.5f * s, 1.5f * s), (DetailBottom - CardInset) * s + 1.5f * s))
            {
                DrawCard(cardDragGroup, lifted, alpha);
                cg.DrawPath(ring, path);
            }
        }

        void DrawCard(Group group, RectangleF r, float alpha)
        {
            float s = scale, pad = CardPad * s;
            // Corners concentric with the notch's own bottom corners.
            using (var brush = new SolidBrush(Gray(21, alpha)))
            using (var path = RoundRect(r, (DetailBottom - CardInset) * s))
                cg.FillPath(brush, path);
            if (group == Group.Media)
            {
                DrawMediaCard(r, alpha);
                return;
            }

            string title, value, detail;
            float[] series, second = null;
            float max = 1;
            Color color, secondColor = UpColor;
            switch (group)
            {
                case Group.Cpu:
                    title = "CPU";
                    value = Percent(cpu);
                    detail = Joined(Celsius(sensors.CpuTemp), Gigahertz(sensors.CpuClockMHz), Watts(sensors.CpuPowerW));
                    series = cpuHistory.ToArray();
                    color = CpuColor;
                    break;
                case Group.Ram:
                    title = "Memory";
                    value = Percent(mem);
                    detail = memTotal > 0 ? Gigabytes(memUsed) + " / " + Gigabytes(memTotal) + " GB" : null;
                    series = memHistory.ToArray();
                    color = MemColor;
                    break;
                case Group.Gpu:
                    title = "GPU";
                    value = Percent(sensors.GpuUsage);
                    detail = Joined(Celsius(sensors.GpuTemp), Megahertz(sensors.GpuClockMHz), Watts(sensors.GpuPowerW));
                    series = gpuHistory.ToArray();
                    color = GpuColor;
                    break;
                case Group.Fps:
                    title = "Frame rate";
                    value = float.IsNaN(fps) ? Dash : Whole(fps) + " FPS";
                    detail = "1% low " + Whole(fpsLow);
                    series = fpsHistory;
                    max = Math.Max(60, (float)Math.Ceiling(Peak(series) * 1.1 / 30) * 30);
                    color = FpsColor;
                    break;
                default: // network
                    title = "Network";
                    value = "↓ " + Rate(netDown);
                    detail = "↑ " + Rate(netUp);
                    series = downHistory.ToArray();
                    second = upHistory.ToArray();
                    max = Math.Max(100 * 1024, Math.Max(Peak(series), Peak(second)) * 1.15f);
                    color = CpuColor;
                    break;
            }

            int x = (int)Math.Round(r.X + pad), xr = (int)Math.Round(r.Right - pad);
            int titleTop = (int)Math.Round(r.Y + pad - 3 * s), titleBottom = titleTop + (int)Math.Round(20 * s);
            int subBottom = titleBottom + (int)Math.Round(15 * s);
            PutText(title, fontLabel, 175, alpha, x, titleBottom, -1, true, titleTop);
            PutText(value, fontTime, 255, alpha, xr, titleBottom, 1, true, titleTop);
            if (detail != null) PutText(detail, fontLabel, 125, alpha, x, subBottom, -1, true, titleBottom);

            float chartTop = subBottom + 4 * s;
            var chart = new RectangleF(x, chartTop, xr - x, r.Bottom - pad - chartTop);
            if (chart.Height < 8) return;
            DrawChart(chart, series, max, color, alpha, true);
            if (second != null) DrawChart(chart, second, max, secondColor, alpha, false);
        }

        /// A Task Manager-style chart: grid and frame (primary only), then the line, with a soft
        /// fill under it (primary only). Gaps (NaN) break the line.
        void DrawChart(RectangleF r, float[] values, float max, Color color, float alpha, bool primary)
        {
            if (primary)
            {
                using (var grid = new Pen(Gray(33, alpha), 1f))
                {
                    for (int i = 1; i < 4; i++)
                    {
                        float y = (float)Math.Round(r.Y + r.Height * i / 4) + 0.5f;
                        cg.DrawLine(grid, r.X, y, r.Right, y);
                    }
                    for (int i = 1; i < 6; i++)
                    {
                        float x = (float)Math.Round(r.X + r.Width * i / 6) + 0.5f;
                        cg.DrawLine(grid, x, r.Y, x, r.Bottom);
                    }
                }
                using (var frame = new Pen(Gray(52, alpha), 1f))
                    cg.DrawRectangle(frame, r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1);
            }
            if (values == null || values.Length < 2 || max <= 0) return;

            float step = (r.Width - 2) / (values.Length - 1);
            var points = new List<PointF>();
            using (var fill = new SolidBrush(Dim(color, 0.2f * alpha)))
            using (var pen = new Pen(Dim(color, alpha), Math.Max(1.2f, 1.4f * scale)))
            {
                pen.LineJoin = LineJoin.Round;
                for (int i = 0; i <= values.Length; i++)
                {
                    float v = i < values.Length ? values[i] : float.NaN;
                    if (!float.IsNaN(v))
                    {
                        points.Add(new PointF(r.X + 1 + i * step, r.Bottom - 1 - Clamp01(v / max) * (r.Height - 2)));
                        continue;
                    }
                    if (points.Count >= 2)
                    {
                        if (primary)
                        {
                            var area = new List<PointF>(points);
                            area.Add(new PointF(points[points.Count - 1].X, r.Bottom - 1));
                            area.Add(new PointF(points[0].X, r.Bottom - 1));
                            cg.FillPolygon(fill, area.ToArray());
                        }
                        cg.DrawLines(pen, points.ToArray());
                    }
                    points.Clear();
                }
            }
        }

        static float Peak(float[] values)
        {
            float peak = 0;
            if (values != null)
                foreach (float v in values) if (!float.IsNaN(v) && v > peak) peak = v;
            return peak;
        }

        static string Gigabytes(ulong bytes) { return (bytes / 1073741824.0).ToString("0.0", English); }

        /// "92°C · 3.75 GHz · 45 W", leaving out what isn't available.
        static string Joined(params string[] parts)
        {
            var kept = new List<string>();
            foreach (var part in parts) if (part != Dash) kept.Add(part);
            return kept.Count > 0 ? string.Join("  ·  ", kept.ToArray()) : null;
        }
    }
}
