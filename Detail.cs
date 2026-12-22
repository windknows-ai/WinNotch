// The detail view: hover over the open notch for a moment and it grows a row of cards below
// the header, one per shown group, each with a chart in the manner of Task Manager: a grid, a
// line, and a soft fill under it. A click on a chart switches all of them between the last
// minute, 5 minutes and 15 minutes. The CPU, memory and GPU cards list their busiest processes
// (a click on the list opens Task Manager).
//
// CPU, RAM, disk and network are recorded every second all the time (15 minutes of it), so their
// charts are full the moment the detail opens. The frame-rate chart is rebuilt from the frame timestamps the ETW
// counter already keeps. The GPU is only read while the notch is open (so a laptop's GPU can
// sleep), so its chart starts when the notch opened.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace WinNotch
{
    /// The last 15 minutes of one reading, once a second. NaN marks seconds with no reading.
    sealed class History
    {
        public const int Length = 900;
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

        /// The last `seconds`, oldest first, averaged into `points` buckets (NaN where a bucket
        /// has no reading at all).
        public float[] Last(int seconds, int points)
        {
            seconds = Math.Min(seconds, Length);
            points = Math.Max(2, Math.Min(points, seconds));
            var result = new float[points];
            for (int p = 0; p < points; p++)
            {
                int from = seconds * p / points, to = seconds * (p + 1) / points;
                double sum = 0;
                int count = 0;
                for (int i = from; i < to; i++)
                {
                    float v = values[(head - seconds + i + 2 * Length) % Length];
                    if (float.IsNaN(v)) continue;
                    sum += v;
                    count++;
                }
                result[p] = count > 0 ? (float)(sum / count) : float.NaN;
            }
            return result;
        }
    }

    sealed partial class NotchWindow
    {
        // Sizes in DIPs.
        const float DetailH = 168f;        // height the detail adds below the header
        const float DetailBottom = 22f;    // bottom corner radius when it's open
        const float CardMinW = 190f, CardGap = 10f, CardInset = 10f, CardPad = 10f;
        const double DetailDelay = 2.5;    // seconds of hovering before it opens

        double dp, dv, dTarget;            // detail spring: 0 closed, 1 open
        float detailWTarget;               // the notch's width with the detail open
        double dwellSince = -1;
        bool dwellBlocked;                 // a page was just clicked shut: no dwell until the pointer leaves
        bool hoverBlocked;                 // a popup was just used up by a click on it: the notch doesn't open
                                           // under the pointer (hiding what the click did) until it leaves

        readonly History cpuHistory = new History(), memHistory = new History(), gpuHistory = new History();
        readonly History downHistory = new History(), upHistory = new History();
        readonly History diskHistory = new History(), fpsRecord = new History();
        float[] fpsHistory = new float[0];
        /// Seconds the charts show: 60, 300 or 900.
        int chartRange = 60;
        static readonly int[] ChartRanges = { 60, 300, 900 };
        ulong memUsed, memTotal;

        static readonly Group[] ChartGroups = { Group.Cpu, Group.Ram, Group.Gpu, Group.Fps, Group.Network, Group.Disk, Group.Media };

        static float CardMin(Group group) { return CardMinW; }

        static readonly Color CpuColor = Color.FromArgb(70, 155, 255);
        static readonly Color MemColor = Color.FromArgb(180, 120, 255);
        static readonly Color GpuColor = Color.FromArgb(80, 210, 120);
        static readonly Color FpsColor = Color.FromArgb(255, 172, 60);
        static readonly Color UpColor = Color.FromArgb(255, 110, 110);
        static readonly Color DiskColor = Color.FromArgb(95, 200, 215);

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

        void LoadChartRange()
        {
            int range;
            if (int.TryParse(Settings.Get("chartRange") ?? "", out range) && Array.IndexOf(ChartRanges, range) >= 0) chartRange = range;
        }

        /// A click on a chart: the next time range, for all of them.
        void CycleChartRange()
        {
            int i = Array.IndexOf(ChartRanges, chartRange);
            chartRange = ChartRanges[(i + 1) % ChartRanges.Length];
            Settings.Set("chartRange", chartRange.ToString());
            Program.Log("charts: range " + chartRange + " s");
            if (chartRange == 60) RecordFrames();
            Render();
        }

        static string RangeName(int seconds) { return seconds < 120 ? "1 min" : seconds / 60 + " min"; }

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
            if (click && !musicExpanded)
            {
                CycleChartRange();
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
            if (detailPage == DetailPage.Shelf) return Math.Min(Math.Max(headerWTarget, ShelfW), maxNotchW);
            if (detailPage == DetailPage.Timer) return Math.Min(Math.Max(headerWTarget, TimerW), maxNotchW);
            if (detailPage == DetailPage.Mixer) return Math.Min(Math.Max(headerWTarget, MixerW), maxNotchW);
            if (detailPage == DetailPage.Agents) return Math.Min(Math.Max(headerWTarget, AgentsW), maxNotchW);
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

        /// Read the displayed items, plus the data needed by the charts.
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
            sensors.Needed = (int)needed;
            sensors.GpuAlways = gpuBackground && gpuShown;
            // The busiest processes, while the charts with a process list are open.
            sensors.TopNeeded = dTarget > 0.5 && detailPage == DetailPage.Charts
                && (Shows(Group.Cpu) || Shows(Group.Ram) || Shows(Group.Gpu));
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
            diskHistory.Push(Shows(Item.Disk) ? sensors.DiskActive : float.NaN);
            fpsRecord.Push(frames.Running && Shows(Group.Fps) ? fps : float.NaN);
            if (dTarget > 0.5) RecordFrames();
        }

        void RecordFrames()
        {
            // The last minute exactly, from the frame timestamps; longer ranges from the per-second record.
            if (frames.Running && Shows(Group.Fps)) fpsHistory = frames.History(family ?? AppProcesses(), 60);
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

        /// A card's surface: lit from above, a shade lighter at the top than the bottom, with a
        /// hairline edge that catches the light along the top and fades down the sides.
        void FillCard(RectangleF r, float radius, float alpha)
        {
            if (r.Width < 2 || r.Height < 2) return;
            int from = (int)Math.Floor(r.Y);
            var edge = new uint[(int)Math.Ceiling(r.Height) + 2];
            var fill = new uint[edge.Length];
            for (int i = 0; i < edge.Length; i++)
            {
                float t = Clamp01((from + i + 0.5f - r.Y) / r.Height);
                edge[i] = Bgra(Mix(Gray(62, alpha), Gray(22, alpha), t));
                fill[i] = Bgra(Mix(Gray(27, alpha), Gray(17, alpha), t));
            }
            cg.Flush(FlushIntention.Sync);
            Native.GdiFlush();
            FillBox(r.X, r.Y, r.Width, r.Height, radius, 0, edge, from);
            FillBox(r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2, Math.Max(0, radius - 1), 0, fill, from);
        }

        void DrawCard(Group group, RectangleF r, float alpha)
        {
            float s = scale, pad = CardPad * s;
            // Corners concentric with the notch's own bottom corners.
            FillCard(r, (DetailBottom - CardInset) * s, alpha);
            if (group == Group.Media)
            {
                DrawMediaCard(r, alpha);
                return;
            }

            int points = chartRange <= 60 ? 60 : 100;
            string title, value, detail;
            float[] series, second = null;
            float max = 1;
            Color color;
            TopProcess[] tops = null;
            bool topBytes = false;
            var processes = Program.MediaDemo ? DemoTops : sensors.Tops; // screenshots show made-up names
            switch (group)
            {
                case Group.Cpu:
                    title = "CPU";
                    value = Percent(cpu);
                    detail = Joined(Celsius(sensors.CpuTemp), Gigahertz(sensors.CpuClockMHz), Watts(sensors.CpuPowerW));
                    series = cpuHistory.Last(chartRange, points);
                    color = CpuColor;
                    tops = processes != null ? processes.Cpu : null;
                    break;
                case Group.Ram:
                    title = "Memory";
                    value = Percent(mem);
                    detail = memTotal > 0 ? Gigabytes(memUsed) + " / " + Gigabytes(memTotal) + " GB" : null;
                    series = memHistory.Last(chartRange, points);
                    color = MemColor;
                    tops = processes != null ? processes.Memory : null;
                    topBytes = true;
                    break;
                case Group.Gpu:
                    title = "GPU";
                    value = Percent(sensors.GpuUsage);
                    float vram = sensors.GpuMemUsed, vramTotal = sensors.GpuMemTotal;
                    // Video memory in place of the power, when NVML reports it (the header can show power).
                    detail = float.IsNaN(vramTotal)
                        ? Joined(Celsius(sensors.GpuTemp), Watts(sensors.GpuPowerW))
                        : Joined(Celsius(sensors.GpuTemp), "VRAM " + Gigabytes((ulong)vram) + " / " + Gigabytes((ulong)vramTotal) + " GB");
                    series = gpuHistory.Last(chartRange, points);
                    color = GpuColor;
                    tops = processes != null ? processes.Gpu : null;
                    break;
                case Group.Fps:
                    title = "Frame rate";
                    value = float.IsNaN(fps) ? Dash : Whole(fps) + " FPS";
                    detail = "1% low " + Whole(fpsLow);
                    series = chartRange <= 60 ? fpsHistory : fpsRecord.Last(chartRange, points);
                    max = Math.Max(60, (float)Math.Ceiling(Peak(series) * 1.1 / 30) * 30);
                    color = FpsColor;
                    break;
                case Group.Disk:
                    title = "Disk";
                    value = Percent(sensors.DiskActive);
                    detail = float.IsNaN(sensors.DiskRead) ? null : "R " + Rate(sensors.DiskRead) + "  \u00B7  W " + Rate(sensors.DiskWrite);
                    series = diskHistory.Last(chartRange, points);
                    color = DiskColor;
                    break;
                default: // network: download above the middle, upload below
                    title = "Network";
                    value = "\u2193 " + Rate(netDown);
                    detail = "\u2191 " + Rate(netUp);
                    series = downHistory.Last(chartRange, points);
                    second = upHistory.Last(chartRange, points);
                    color = CpuColor;
                    break;
            }

            int x = (int)Math.Round(r.X + pad), xr = (int)Math.Round(r.Right - pad);
            int titleTop = (int)Math.Round(r.Y + pad - 3 * s), titleBottom = titleTop + (int)Math.Round(20 * s);
            int subBottom = titleBottom + (int)Math.Round(15 * s);
            PutText(title, fontLabel, 175, alpha, x, titleBottom, -1, true, titleTop);
            PutText(value, fontTime, 255, alpha, xr, titleBottom, 1, true, titleTop);
            // The range on the right of the second line, the details left of it.
            int rangeLeft = PutText(RangeName(chartRange), fontSmall, 145, alpha, xr, subBottom, 1, true, titleBottom);
            if (detail != null) PutText(Fit(detail, fontLabel, rangeLeft - x - (int)Math.Round(8 * s)), fontLabel, 158, alpha, x, subBottom, -1, true, titleBottom);

            // The process list takes the bottom of the card; the chart the rest.
            float listH = group == Group.Cpu || group == Group.Ram || group == Group.Gpu ? ProcessMonitor.Shown * 15 * s + 6 * s : 0;
            float chartTop = subBottom + 4 * s;
            // The y axis in a column of its own on the left: top, middle, bottom.
            string[] marks = second != null
                ? new[] { Rate(NetScale(series)), "0", Rate(NetScale(second)) }
                : group == Group.Fps ? new[] { Whole(max), Whole(max / 2), "0" }
                : new[] { "100%", "50%", "0" };
            int gutter = 0;
            foreach (string mark in marks) gutter = Math.Max(gutter, Measure(mark, fontSmall));
            gutter += (int)Math.Round(6 * s);
            var chart = new RectangleF(x + gutter, chartTop, xr - x - gutter, r.Bottom - pad - listH - chartTop);
            if (chart.Height < 8) return;
            DrawScale(chart, marks, alpha);
            if (second != null) DrawNetworkChart(chart, series, second, alpha);
            else DrawChart(chart, series, max, color, alpha, true);
            if (listH > 0) DrawTops(tops, new RectangleF(x, chart.Bottom + 6 * s, xr - x, listH - 6 * s), topBytes, color, alpha);
        }

        static readonly ProcessTops DemoTops = new ProcessTops
        {
            Cpu = new[] { new TopProcess { Name = "game", Value = 0.18f }, new TopProcess { Name = "browser", Value = 0.04f }, new TopProcess { Name = "explorer", Value = 0.006f } },
            Memory = new[] { new TopProcess { Name = "browser", Value = 2.1f * 1073741824 }, new TopProcess { Name = "game", Value = 1.4f * 1073741824 }, new TopProcess { Name = "editor", Value = 620f * 1048576 } },
            Gpu = new[] { new TopProcess { Name = "game", Value = 0.71f }, new TopProcess { Name = "dwm", Value = 0.03f }, new TopProcess { Name = "browser", Value = 0.01f } },
        };

        /// The busiest processes: a dot in the card's color, the name, and its share (or memory).
        /// A click opens Task Manager.
        void DrawTops(TopProcess[] tops, RectangleF area, bool bytes, Color color, float alpha)
        {
            float s = scale, row = 15 * s;
            if (tops == null || tops.Length == 0)
            {
                PutText(tops == null ? "Reading processes\u2026" : "Nothing busy", fontSmall, 145, alpha, (int)Math.Round(area.X),
                    (int)Math.Round(area.Y + row - 2 * s), -1, true, (int)Math.Round(area.Y));
                return;
            }
            using (var dot = new SolidBrush(Dim(color, alpha * 0.9f)))
                for (int i = 0; i < tops.Length; i++)
                {
                    float y = area.Y + i * row;
                    int bottom = (int)Math.Round(y + row - 2 * s), top = (int)Math.Round(y);
                    float d = 4 * s;
                    cg.FillEllipse(dot, area.X, y + row / 2 - d / 2 - 1 * s, d, d);
                    string amount = bytes ? Bytes(tops[i].Value) : PercentFine(tops[i].Value);
                    int amountLeft = PutText(amount, fontSmall, 200, alpha, (int)Math.Round(area.Right), bottom, 1, true, top);
                    int nameX = (int)Math.Round(area.X + d + 6 * s);
                    PutText(Fit(tops[i].Name, fontSmall, amountLeft - nameX - (int)Math.Round(6 * s)), fontSmall, 165, alpha, nameX, bottom, -1, true, top);
                }
            AddHit(area, pt => OpenTaskManager(), "processes");
        }

        static void OpenTaskManager()
        {
            try { System.Diagnostics.Process.Start("taskmgr.exe"); }
            catch (Exception e) { Program.Log("taskmgr: " + e.Message); }
        }

        /// "12%", or "0.4%" below 1%.
        static string PercentFine(float fraction)
        {
            float p = fraction * 100;
            return p < 1 ? p.ToString("0.0", English) + "%" : Math.Round(p) + "%";
        }

        /// "850 MB", "1.2 GB".
        static string Bytes(float bytes)
        {
            return bytes >= 1024f * 1024 * 1024
                ? (bytes / (1024f * 1024 * 1024)).ToString("0.0", English) + " GB"
                : Math.Round(bytes / (1024f * 1024)) + " MB";
        }

        /// Download above the middle line, upload below it, each on its own scale, with its peak
        /// over the range marked and labeled.
        void DrawNetworkChart(RectangleF r, float[] down, float[] up, float alpha)
        {
            float s = scale;
            DrawChart(r, null, 1, CpuColor, alpha, true);
            float mid = (float)Math.Round(r.Y + r.Height / 2) + 0.5f;
            using (var axis = new Pen(Gray(60, alpha), 1f)) cg.DrawLine(axis, r.X, mid, r.Right, mid);
            var upper = RectangleF.FromLTRB(r.X, r.Y, r.Right, mid);
            var lower = RectangleF.FromLTRB(r.X, mid, r.Right, r.Bottom);
            float downPeak = Peak(down), upPeak = Peak(up);
            DrawHalf(upper, down, Math.Max(100 * 1024, downPeak * 1.15f), CpuColor, alpha, false);
            DrawHalf(lower, up, Math.Max(100 * 1024, upPeak * 1.15f), UpColor, alpha, true);
            if (downPeak > 0)
                PutText("peak \u2193 " + Rate(downPeak), fontSmall, 150, alpha, (int)Math.Round(r.X + 4 * s), (int)Math.Round(r.Y + 14 * s), -1, true, (int)Math.Round(r.Y));
            if (upPeak > 0)
                PutText("peak \u2191 " + Rate(upPeak), fontSmall, 150, alpha, (int)Math.Round(r.X + 4 * s), (int)Math.Round(mid + 14 * s), -1, true, (int)Math.Round(mid));
        }

        /// Each half of the network chart reaches this much (bytes a second).
        static float NetScale(float[] values) { return Math.Max(100 * 1024, Peak(values) * 1.15f); }

        /// The y axis, left of the chart and clear of it: the top mark level with its top, the
        /// middle one centered on the middle line, the bottom one level with the baseline.
        void DrawScale(RectangleF r, string[] marks, float alpha)
        {
            float s = scale;
            int right = (int)Math.Round(r.X - 6 * s), h = (int)Math.Round(12 * s);
            int top = (int)Math.Round(r.Y), bottom = (int)Math.Round(r.Bottom);
            PutText(marks[0], fontSmall, 145, alpha, right, top + h, 1, true, top);
            PutText(marks[2], fontSmall, 145, alpha, right, bottom, 1, true, bottom - h);
            if (r.Height < 3 * h) return; // no room for the middle
            int mid = (int)Math.Round(r.Y + r.Height / 2);
            PutText(marks[1], fontSmall, 145, alpha, right, mid + h / 2, 1, true, mid - h / 2);
        }

        /// One half of the network chart: the line from the axis (up, or down when flipped), a
        /// soft fill, and a dot on the peak.
        void DrawHalf(RectangleF r, float[] values, float max, Color color, float alpha, bool flipped)
        {
            if (values == null || values.Length < 2) return;
            float step = (r.Width - 2) / (values.Length - 1);
            float baseY = flipped ? r.Top : r.Bottom;
            Func<float, float> Y = v => flipped ? r.Top + Clamp01(v / max) * (r.Height - 1) : r.Bottom - Clamp01(v / max) * (r.Height - 1);
            var points = new List<PointF>();
            int peakAt = -1;
            float peak = 0;
            for (int i = 0; i < values.Length; i++)
                if (!float.IsNaN(values[i]) && values[i] > peak) { peak = values[i]; peakAt = i; }
            using (var fill = new SolidBrush(Dim(color, 0.2f * alpha)))
            using (var pen = new Pen(Dim(color, alpha), Math.Max(1.2f, 1.4f * scale)) { LineJoin = LineJoin.Round })
            {
                for (int i = 0; i <= values.Length; i++)
                {
                    float v = i < values.Length ? values[i] : float.NaN;
                    if (!float.IsNaN(v)) { points.Add(new PointF(r.X + 1 + i * step, Y(v))); continue; }
                    if (points.Count >= 2)
                    {
                        var area = new List<PointF>(points);
                        area.Add(new PointF(points[points.Count - 1].X, baseY));
                        area.Add(new PointF(points[0].X, baseY));
                        cg.FillPolygon(fill, area.ToArray());
                        cg.DrawLines(pen, points.ToArray());
                    }
                    points.Clear();
                }
            }
            if (peakAt >= 0)
            {
                float d = 4.5f * scale;
                using (var dot = new SolidBrush(Dim(Mix(color, Color.White, 0.4f), alpha)))
                    cg.FillEllipse(dot, r.X + 1 + peakAt * step - d / 2, Y(peak) - d / 2, d, d);
            }
        }

        /// A Task Manager-style chart: grid and frame (primary only), then the line, with a soft
        /// fill under it (primary only). Gaps (NaN) break the line.
        void DrawChart(RectangleF r, float[] values, float max, Color color, float alpha, bool primary)
        {
            if (primary)
            {
                using (var grid = new Pen(Gray(30, alpha), 1f) { DashStyle = DashStyle.Dot })
                    for (int i = 1; i < 4; i++)
                    {
                        float y = (float)Math.Round(r.Y + r.Height * i / 4) + 0.5f;
                        cg.DrawLine(grid, r.X, y, r.Right, y);
                    }
                using (var baseline = new Pen(Gray(44, alpha), 1f))
                    cg.DrawLine(baseline, r.X, r.Bottom - 0.5f, r.Right, r.Bottom - 0.5f);
            }
            if (values == null || values.Length < 2 || max <= 0) return;

            float step = (r.Width - 2) / (values.Length - 1);
            var points = new List<PointF>();
            using (var fill = new LinearGradientBrush(new RectangleF(r.X, r.Y - 1, r.Width, r.Height + 2), Dim(color, 0.32f * alpha), Dim(color, 0.02f * alpha), 90f))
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
