// The timer page: a countdown (5 minutes to an hour), Pomodoro (25 minutes of focus, then a
// 5-minute break, a 15-minute one after every fourth) and a stopwatch with laps. It has a page
// of its own in the detail view (right-click → Timer, or click the timer in the header): a
// watch-like dial of 60 ticks with the time inside, then the mode, the presets and round
// buttons. Turning the dial (drag round it, or the mouse wheel over it) sets a countdown of
// your own, a minute a tick, up to three hours. The stopwatch's laps list below the title; the
// page grows to show several, and the wheel scrolls the rest. One thing runs at a time: while
// the countdown or the stopwatch runs (or is paused) the tabs and presets step aside, so it
// can't be switched by accident; Reset brings them back.
// While either runs, a Timer group at the left of the header shows it. When a phase ends
// there's a chime and an activity; Pomodoro goes straight on into the next phase.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;

namespace WinNotch
{
    sealed partial class NotchWindow
    {
        const float TimerH = 106f, TimerW = 640f;
        const float LapRowH = 17f;
        const int LapRowsBase = 4, LapRowsMax = 7; // lap rows at the page's own height; at most, once grown
        const int CustomMax = 180;                 // minutes, for a countdown set on the dial
        const string IconTimer = ""; // Stopwatch
        const string IconStart = "", IconHold = "", IconReset = "", IconLap = "", IconSkip = "";

        /// Minutes for each preset; 0 is Pomodoro.
        static readonly int[] TimerPresets = { 0, 5, 10, 15, 30, 60 };
        const int FocusMinutes = 25, ShortBreakMinutes = 5, LongBreakMinutes = 15, FocusRounds = 4;
        static readonly Color FocusColor = Color.FromArgb(255, 99, 82), BreakColor = Color.FromArgb(52, 199, 150);

        int timerPreset;              // index into TimerPresets, or CustomPreset
        int customMinutes = 20;       // the countdown set on the dial
        bool dialDragging, dialTurned;
        double dialAngle;             // degrees, where the pointer was last
        float dialMinutes;            // the value being turned, unrounded
        RectangleF dialRect, lapsRect;// as last drawn
        int lapScroll;                // lap rows scrolled past
        float timerGrow;              // DIPs the page has grown for the laps (animated)
        bool timerActive;             // started and not reset: running or paused
        bool timerRunning;
        double timerEnd;              // Now when the running phase ends
        double timerLeft;             // seconds left, while paused (or before starting)
        double timerTotal;            // the current phase's length, in seconds
        bool pomodoroBreak;           // in a break (Pomodoro)
        int focusDone;                // focus phases finished since the start
        bool timerPinned;             // its page was opened on purpose (menu, the ring): it waits for the pointer
        bool timerVisited;            // the pointer has been on the open page: leaving it now closes it
        int timerShownSecond = -1;    // the last second drawn, to redraw once a second
        System.Windows.Forms.Timer timerTick;

        // The stopwatch.
        bool stopwatchMode;           // the page shows the stopwatch (not the countdown)
        bool swActive, swRunning;
        double swStart;               // Now when it last started running
        double swBanked;              // seconds run before that
        double lapMark;               // the elapsed time at the last lap
        readonly List<double> laps = new List<double>(); // each lap's length, oldest first

        int CustomPreset { get { return TimerPresets.Length; } }
        bool Pomodoro { get { return timerPreset < TimerPresets.Length && TimerPresets[timerPreset] == 0; } }
        int PresetMinutes(int index) { return index == CustomPreset ? customMinutes : TimerPresets[index]; }
        float TimerHeight { get { return TimerH + timerGrow; } }
        bool TimerOpen { get { return detailPage == DetailPage.Timer && dTarget > 0.5; } }
        double TimerLeft { get { return timerRunning ? Math.Max(0, timerEnd - Now) : timerLeft; } }
        double SwElapsed { get { return swBanked + (swRunning ? Now - swStart : 0); } }

        /// Something is running or paused: the header shows it, and the page can't switch.
        bool TimerBusy { get { return timerActive || swActive; } }

        void LoadTimer()
        {
            int preset;
            int custom;
            if (int.TryParse(Settings.Get("timerCustom"), out custom)) customMinutes = Math.Max(1, Math.Min(CustomMax, custom));
            if (int.TryParse(Settings.Get("timerPreset"), out preset) && preset >= 0 && preset <= CustomPreset) timerPreset = preset;
            stopwatchMode = Settings.Get("timerMode") == "stopwatch";
            timerTotal = timerLeft = PhaseSeconds();
            timerTick = new System.Windows.Forms.Timer { Interval = 200 };
            timerTick.Tick += delegate { TickTimer(); };
        }

        /// The current phase's full length.
        double PhaseSeconds()
        {
            if (!Pomodoro) return PresetMinutes(timerPreset) * 60;
            if (!pomodoroBreak) return FocusMinutes * 60;
            return (focusDone % FocusRounds == 0 ? LongBreakMinutes : ShortBreakMinutes) * 60;
        }

        Color PhaseColor { get { return !Pomodoro ? Color.FromArgb(235, 235, 235) : pomodoroBreak ? BreakColor : FocusColor; } }

        string PhaseName
        {
            get
            {
                if (!Pomodoro) return "Timer";
                if (pomodoroBreak) return focusDone % FocusRounds == 0 ? "Long break" : "Break";
                return "Focus " + (focusDone % FocusRounds + 1) + " of " + FocusRounds;
            }
        }

        /// A countdown's time: whole seconds, rounded up.
        static string Clock(double seconds)
        {
            int total = (int)Math.Ceiling(seconds - 0.001);
            if (total >= 3600) return (total / 3600) + ":" + (total / 60 % 60).ToString("00") + ":" + (total % 60).ToString("00");
            return (total / 60).ToString("00") + ":" + (total % 60).ToString("00");
        }

        /// The stopwatch's time: whole seconds, rounded down; with tenths for the page.
        static string Elapsed(double seconds, bool tenths)
        {
            int total = (int)Math.Floor(seconds);
            string text = total >= 3600
                ? (total / 3600) + ":" + (total / 60 % 60).ToString("00") + ":" + (total % 60).ToString("00")
                : (tenths ? (total / 60).ToString() : (total / 60).ToString("00")) + ":" + (total % 60).ToString("00");
            if (tenths && total < 3600) text += "." + (int)Math.Floor((seconds - total) * 10);
            return text;
        }

        // MARK: Control

        void StartTimer()
        {
            if (swActive) return;
            if (!timerActive)
            {
                timerActive = true;
                timerTotal = timerLeft = PhaseSeconds();
                UpdateTargetWidth(); // the Timer group joins the header
            }
            timerEnd = Now + timerLeft;
            timerRunning = true;
            timerTick.Interval = 200;
            timerTick.Start();
            Program.Log("timer: running, " + Clock(timerLeft) + " left (" + PhaseName + ")");
            StartAnimation();
        }

        void PauseTimer()
        {
            if (!timerRunning) return;
            timerLeft = TimerLeft;
            timerRunning = false;
            timerTick.Stop();
            Program.Log("timer: paused");
            StartAnimation();
        }

        void ResetTimer()
        {
            bool was = timerActive;
            timerActive = timerRunning = false;
            if (!swRunning) timerTick.Stop();
            pomodoroBreak = false;
            focusDone = 0;
            timerTotal = timerLeft = PhaseSeconds();
            if (was) UpdateTargetWidth();
            StartAnimation();
        }

        /// Only while nothing runs: a running countdown is never cut short by picking another.
        void SetTimerPreset(int index)
        {
            if (TimerBusy || index == timerPreset) return;
            timerPreset = index;
            Settings.Set("timerPreset", index.ToString());
            ResetTimer();
        }

        void SetStopwatchMode(bool on)
        {
            if (TimerBusy || on == stopwatchMode) return;
            stopwatchMode = on;
            Settings.Set("timerMode", on ? "stopwatch" : "timer");
            StartAnimation();
        }

        void StartStopwatch()
        {
            if (timerActive) return;
            if (!swActive)
            {
                swActive = true;
                swBanked = lapMark = 0;
                laps.Clear();
                UpdateTargetWidth();
            }
            swStart = Now;
            swRunning = true;
            timerTick.Interval = 33; // the tenths and the dial's sweep, while the page is open
            timerTick.Start();
            Program.Log("stopwatch: running");
            StartAnimation();
        }

        void PauseStopwatch()
        {
            if (!swRunning) return;
            swBanked = SwElapsed;
            swRunning = false;
            timerTick.Stop();
            Program.Log("stopwatch: paused at " + Elapsed(swBanked, true));
            StartAnimation();
        }

        void ResetStopwatch()
        {
            bool was = swActive;
            swActive = swRunning = false;
            if (!timerRunning) timerTick.Stop();
            swBanked = lapMark = 0;
            laps.Clear();
            lapScroll = 0;
            if (was) UpdateTargetWidth();
            StartAnimation();
        }

        void Lap()
        {
            if (!swRunning) return;
            double now = SwElapsed;
            laps.Add(now - lapMark);
            lapMark = now;
            lapScroll = 0; // back to the newest
            StartAnimation(); // the page may grow
        }

        void TickTimer()
        {
            if (timerRunning)
            {
                if (TimerLeft <= 0) { PhaseEnded(true); return; }
                int second = (int)Math.Ceiling(TimerLeft);
                if (second != timerShownSecond) { timerShownSecond = second; Render(); }
            }
            else if (swRunning)
            {
                int second = (int)Math.Floor(SwElapsed);
                if (TimerOpen || second != timerShownSecond) { timerShownSecond = second; Render(); }
            }
        }

        /// A phase is over (or skipped): chime, say so, and for Pomodoro go on to the next.
        void PhaseEnded(bool finished)
        {
            string title, status;
            Color tint;
            if (!Pomodoro)
            {
                title = "Time's up";
                status = Clock(timerTotal) + " timer";
                tint = Amber;
                ResetTimer();
            }
            else
            {
                if (!pomodoroBreak) { focusDone++; pomodoroBreak = true; }
                else pomodoroBreak = false;
                title = pomodoroBreak ? "Focus done" : "Break's over";
                status = pomodoroBreak ? "Take " + (int)(PhaseSeconds() / 60) + " minutes" : "Back to focus";
                tint = pomodoroBreak ? BreakColor : FocusColor;
                timerTotal = timerLeft = PhaseSeconds();
                timerEnd = Now + timerLeft;
            }
            Program.Log("timer: " + title);
            if (!finished) { StartAnimation(); return; } // skipped: no fuss
            Chime();
            ShowActivity(new Activity
            {
                Key = "timer", Priority = 3, Duration = 8, Width = 280, Tint = tint,
                Draw = (l, r, b, a) => DrawLine(IconTimer, Color.White, title, status, Color.FromArgb(235, 235, 235), l, r, b, a),
            });
        }

        static void Chime()
        {
            try
            {
                string wav = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Media\Alarm01.wav");
                if (File.Exists(wav)) new System.Media.SoundPlayer(wav).Play();
                else System.Media.SystemSounds.Asterisk.Play();
            }
            catch { }
        }

        // MARK: Page

        /// Opens the timer page (pinned: stays until closed; otherwise closes when left).
        void OpenTimer(bool pinned)
        {
            if (TimerOpen) { timerPinned |= pinned; return; }
            if (dTarget > 0.5 || dp > 0.05)
            {
                pendingPage = DetailPage.Timer;
                pendingPin = pinned;
                SetDetail(false);
                return;
            }
            detailPage = DetailPage.Timer;
            timerPinned = pinned;
            hovering = true;
            UpdateTargetWidth();
            SetDetail(true);
            Evaluate();
        }

        void CloseTimer()
        {
            timerPinned = false;
            // Still resting on the notch after clicking it shut: don't open the charts on top.
            dwellBlocked = true;
            if (TimerOpen) SetDetail(false);
            Evaluate();
        }

        /// The Timer group in the header: a small ring and the time. The countdown's ring is
        /// what's left; the stopwatch's sweeps once a minute.
        int DrawTimerGroup(int x, int bottom, float alpha, bool draw)
        {
            float s = scale;
            int d = (int)Math.Round(15 * s);
            int start = x;
            bool stopwatch = swActive && !timerActive;
            bool running = stopwatch ? swRunning : timerRunning;
            if (draw)
            {
                float stroke = 2.2f * s;
                var ring = new RectangleF(x + stroke / 2, (bottom - d) / 2f + stroke / 2, d - stroke, d - stroke);
                using (var track = new Pen(Gray(44, alpha), stroke)) cg.DrawEllipse(track, ring);
                float part = stopwatch ? (float)(SwElapsed % 60 / 60) : (float)(timerTotal > 0 ? TimerLeft / timerTotal : 0);
                Color color = stopwatch ? Color.FromArgb(235, 235, 235) : PhaseColor;
                if (part > 0.003f)
                    using (var pen = new Pen(Dim(color, alpha * (running ? 1 : 0.55f)), stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        cg.DrawArc(pen, ring, -90, 360 * part);
            }
            Ink(x + d);
            x += d + (int)Math.Round(7 * s);
            string text = stopwatch ? Elapsed(SwElapsed, false) : Clock(TimerLeft);
            x = Slot(text, text.Length > 5 ? "8:88:88" : "88:88", x, bottom, alpha, draw, fontValue, running ? 255 : 150);
            if (draw) AddHeaderHit(new RectangleF(start, rowOffset, x - start, bottom), pt => { if (TimerOpen) CloseTimer(); else OpenTimer(true); });
            return x;
        }

        /// The timer page. At the left a dial of 60 ticks, lit for what's left of the countdown
        /// (or the current minute of the stopwatch), with the time inside in a light display
        /// face. Beside it the mode tabs and presets (only while nothing runs) or what's running,
        /// and at the right round buttons, the main one tinted green to start, amber to pause.
        void DrawTimer(float x0, float w, float h, float rt, float alpha)
        {
            float s = scale;
            float left = x0 + rt + 16 * s, right = x0 + w - rt - 16 * s;
            float top = NotchH * s + 4 * s, bottom = h - 12 * s;
            if (right - left < 260 * s || bottom - top < 60 * s) return;

            // A block of fixed width in the middle, so nothing shifts as the state changes.
            float blockW = Math.Min(right - left, 560 * s);
            left = x0 + (w - blockW) / 2;
            right = left + blockW;

            float d = (TimerH - 18) * s; // the page's own height: it stays put as the page grows
            var dial = new RectangleF(left, top + 1 * s, d, d);
            float cx = dial.X + d / 2, cy = dial.Y + d / 2;
            if (Program.Debug && dial != dialRect) Program.Log(string.Format(English, "timer: dial at {0:F0},{1:F0} size {2:F0}", dial.X, dial.Y, dial.Width));
            dialRect = dial;
            lapsRect = RectangleF.Empty;

            bool stopwatch = TimerBusy ? swActive : stopwatchMode;
            bool running = stopwatch ? swRunning : timerRunning;
            bool active = stopwatch ? swActive : timerActive;

            // The dial. The countdown's is a kitchen timer's: a tick a minute, lit for the
            // minutes left (all of them past an hour). The stopwatch's fills once a minute.
            float lit; Color tickColor;
            if (stopwatch) { lit = active ? (float)(SwElapsed % 60 / 60) : 0; tickColor = Color.FromArgb(240, 240, 240); }
            else { lit = (float)Math.Min(1, TimerLeft / 3600); tickColor = PhaseColor; }
            float tickAlpha = alpha * (active && !running ? 0.5f : active || dialDragging ? 1 : 0.55f);
            DrawDial(dial, lit, tickColor, tickAlpha, alpha);
            if (stopwatch && active)
            {
                // The hand: a dot sweeping the rim once a minute.
                double angle = (lit * 360 - 90) * Math.PI / 180;
                float r = d / 2 - 2.6f * s, dot = 4.2f * s;
                using (var brush = new SolidBrush(Dim(Amber, alpha * (running ? 1 : 0.6f))))
                    cg.FillEllipse(brush, cx + (float)Math.Cos(angle) * r - dot / 2, cy + (float)Math.Sin(angle) * r - dot / 2, dot, dot);
            }

            string time = stopwatch ? Elapsed(active ? SwElapsed : 0, true) : Clock(TimerLeft);
            float inner = d - 26 * s;
            IntPtr face = DigitsWidth(time, fontDial) <= inner ? fontDial : fontDialSmall;
            // Under the time: the phase's length, the lap under way, or (before a countdown
            // starts) that the dial turns. With none, the time sits in the middle.
            string caption = stopwatch ? (laps.Count > 0 ? "Lap " + Elapsed(SwElapsed - lapMark, true) : "")
                : !active ? "Turn to set"
                : "of " + PresetName((int)Math.Round(timerTotal / 60));
            float lift = caption.Length > 0 ? 6 * s : 0;
            int digitsW = DigitsWidth(time, face);
            int brightness = active && !running ? 160 : 250;
            PutDigits(time, face, Color.FromArgb(brightness, brightness, brightness), alpha, cx - digitsW / 2f,
                (int)Math.Round(cy + 14 * s - lift), (int)Math.Round(cy - 14 * s - lift));
            if (caption.Length > 0) PutText(caption, fontSmall, 120, alpha, (int)Math.Round(cx), (int)Math.Round(cy + 24 * s), 0, true, (int)Math.Round(cy + 8 * s));

            // The round buttons, at the right.
            float bd = 36 * s, gap = 10 * s, bx = right - bd;
            if (stopwatch)
            {
                if (running)
                {
                    RoundButton(IconHold, Amber, true, bx, cy, bd, alpha, PauseStopwatch, "pause"); bx -= bd + gap;
                    RoundButton(IconLap, Color.FromArgb(225, 225, 225), false, bx, cy, bd, alpha, Lap, "lap");
                }
                else
                {
                    RoundButton(IconStart, Green, true, bx, cy, bd, alpha, StartStopwatch, "start"); bx -= bd + gap;
                    if (active) RoundButton(IconReset, Color.FromArgb(225, 225, 225), false, bx, cy, bd, alpha, ResetStopwatch, "reset");
                }
            }
            else
            {
                if (running) RoundButton(IconHold, Amber, true, bx, cy, bd, alpha, PauseTimer, "pause");
                else RoundButton(IconStart, Green, true, bx, cy, bd, alpha, StartTimer, "start");
                bx -= bd + gap;
                if (active && Pomodoro) { RoundButton(IconSkip, Color.FromArgb(225, 225, 225), false, bx, cy, bd, alpha, () => PhaseEnded(false), "skip"); bx -= bd + gap; }
                if (active) RoundButton(IconReset, Color.FromArgb(225, 225, 225), false, bx, cy, bd, alpha, ResetTimer, "reset");
            }

            // Between them: two rows, or one centered when there's nothing for the second; with
            // laps, the title at the top and the laps under it.
            float mid = dial.Right + 24 * s;
            bool list = stopwatch && active && laps.Count > 0;
            float rowA = list ? dial.Y + 10 * s : cy - 17 * s, rowB = cy + 17 * s;
            bool second = !active ? !stopwatch : !stopwatch && Pomodoro;
            if (!second && !list) rowA = cy;

            if (!active) Tabs(mid, rowA, alpha);
            else
            {
                string title = stopwatch ? "Stopwatch" : PhaseName;
                string status = !running ? "Paused"
                    : stopwatch ? (laps.Count > 0 ? laps.Count + (laps.Count == 1 ? " lap" : " laps") : "")
                    : "Ends " + DateTime.Now.AddSeconds(TimerLeft).ToString("HH:mm", English);
                int titleBottom = (int)Math.Round(rowA + 10 * s), titleTop = (int)Math.Round(rowA - 10 * s);
                int end = PutText(title, fontValue, 240, alpha, (int)Math.Round(mid), titleBottom, -1, true, titleTop);
                PutText(status, fontSmall, 130, alpha, end + (int)Math.Round(10 * s), titleBottom, -1, true, titleTop);
            }

            if (list) { DrawLapList(mid, Math.Min(bx - 22 * s, mid + 250 * s), rowA + 14 * s, h - 8 * s, alpha); return; }
            if (!second) return;
            if (!active)
            {
                float x = mid + 5.5f * s, chipH = 24 * s; // its words in line with the tabs' above
                for (int i = 0; i <= CustomPreset; i++)
                {
                    int index = i;
                    string label = i == CustomPreset ? "Custom" : PresetName(TimerPresets[i]);
                    x = Chip(label, x, rowB - chipH / 2, chipH, i == timerPreset, alpha, () => SetTimerPreset(index)) + 4 * s;
                }
            }
            else
            {
                // Pomodoro: a dot for each focus round, filled once done.
                float dot = 7 * s, x = mid;
                int done = focusDone % FocusRounds;
                if (pomodoroBreak && done == 0) done = FocusRounds; // the long break: all four done
                for (int i = 0; i < FocusRounds; i++)
                {
                    var rect = new RectangleF(x, rowB - dot / 2, dot, dot);
                    if (i < done) using (var brush = new SolidBrush(Dim(FocusColor, alpha))) cg.FillEllipse(brush, rect);
                    else if (i == done && !pomodoroBreak) using (var pen = new Pen(Dim(FocusColor, alpha), 1.4f * s)) cg.DrawEllipse(pen, RectangleF.Inflate(rect, -0.7f * s, -0.7f * s));
                    else using (var pen = new Pen(Gray(70, alpha), 1.2f * s)) cg.DrawEllipse(pen, RectangleF.Inflate(rect, -0.6f * s, -0.6f * s));
                    x += dot + 7 * s;
                }
            }
        }

        /// 60 ticks round the rim (every fifth longer); the first `lit` of them, clockwise from
        /// the top, in the color, the boundary one partly. The rest stay a dim grey.
        void DrawDial(RectangleF dial, float lit, Color color, float litAlpha, float alpha)
        {
            float s = scale, cx = dial.X + dial.Width / 2, cy = dial.Y + dial.Height / 2, outer = dial.Width / 2 - 0.5f * s;
            float shown = lit * 60;
            for (int i = 0; i < 60; i++)
            {
                bool major = i % 5 == 0;
                float length = (major ? 6.5f : 4f) * s, width = (major ? 1.7f : 1.15f) * s;
                double angle = (i * 6 - 90) * Math.PI / 180;
                float cos = (float)Math.Cos(angle), sin = (float)Math.Sin(angle);
                float on = Math.Max(0, Math.Min(1, shown - i));
                Color c = on <= 0 ? Gray(major ? 62 : 44, alpha)
                    : Mix(Gray(major ? 62 : 44, alpha), Dim(color, litAlpha), on);
                using (var pen = new Pen(c, width) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    cg.DrawLine(pen, cx + cos * outer, cy + sin * outer, cx + cos * (outer - length), cy + sin * (outer - length));
            }
        }

        /// Digits in fixed cells (the display face's are proportional), so the time doesn't
        /// wobble as it changes. From x (its left edge).
        void PutDigits(string text, IntPtr font, Color color, float alpha, float x, int bottom, int top)
        {
            foreach (char c in text)
            {
                int cell = DigitCell(c, font);
                PutColored(c.ToString(), font, color, alpha, (int)Math.Round(x + cell / 2f), bottom, 0, top);
                x += cell;
            }
        }

        int DigitsWidth(string text, IntPtr font)
        {
            int width = 0;
            foreach (char c in text) width += DigitCell(c, font);
            return width;
        }

        int DigitCell(char c, IntPtr font) { return char.IsDigit(c) ? Measure("0", font) : Measure(c.ToString(), font); }

        /// The mode tabs: a dark capsule with a lighter thumb under the one shown.
        void Tabs(float x, float cy, float alpha)
        {
            float s = scale, h = 24 * s, pad = 13 * s, inset = 2.5f * s;
            string[] names = { "Timer", "Stopwatch" };
            float[] widths = new float[2];
            float total = 2 * inset;
            for (int i = 0; i < 2; i++) { widths[i] = Measure(names[i], fontSmall) + 2 * pad; total += widths[i]; }
            var track = new RectangleF(x, cy - h / 2, total, h);
            using (var path = RoundRect(track, h / 2))
            using (var fill = new SolidBrush(Gray(30, alpha)))
                cg.FillPath(fill, path);
            float tx = x + inset;
            for (int i = 0; i < 2; i++)
            {
                bool selected = (i == 1) == stopwatchMode;
                var rect = new RectangleF(tx, track.Y + inset, widths[i], h - 2 * inset);
                if (selected)
                    using (var path = RoundRect(rect, rect.Height / 2))
                    using (var fill = new SolidBrush(Gray(66, alpha)))
                        cg.FillPath(fill, path);
                PutText(names[i], fontSmall, selected ? 245 : 140, alpha, (int)Math.Round(rect.X + rect.Width / 2), (int)Math.Round(rect.Bottom), 0, true, (int)Math.Round(rect.Y));
                bool toStopwatch = i == 1;
                AddHit(rect, pt => { SetStopwatchMode(toStopwatch); Render(); }, "timer: " + names[i]);
                tx += widths[i];
            }
        }

        /// The laps as a list, newest first, the one under way on top: its number, its time
        /// (the fastest green and the slowest red, once there are three) and the total at its
        /// end. As many rows as the page has room for; the wheel scrolls the rest, and a thin
        /// bar at the right says where.
        void DrawLapList(float x, float right, float y, float bottom, float alpha)
        {
            float s = scale, rowH = LapRowH * s;
            int rows = laps.Count + 1;
            int visible = Math.Max(1, (int)((bottom - y) / rowH));
            lapScroll = Math.Max(0, Math.Min(lapScroll, rows - visible));
            lapsRect = new RectangleF(x, y, right - x + 12 * s, visible * rowH);

            int fastest = -1, slowest = -1;
            if (laps.Count >= 3)
            {
                fastest = slowest = 0;
                for (int i = 1; i < laps.Count; i++)
                {
                    if (laps[i] < laps[fastest]) fastest = i;
                    if (laps[i] > laps[slowest]) slowest = i;
                }
            }

            float timeX = x + Measure("Lap 000", fontSmall) + 10 * s;
            for (int row = 0; row < visible && row + lapScroll < rows; row++)
            {
                int n = rows - 1 - (row + lapScroll); // the lap's index; laps.Count is the one under way
                bool current = n == laps.Count;
                double length = current ? SwElapsed - lapMark : laps[n];
                double total = current ? SwElapsed : LapTotal(n);
                int top = (int)Math.Round(y + row * rowH), rowBottom = (int)Math.Round(y + (row + 1) * rowH);
                PutText("Lap " + (n + 1), fontSmall, current ? 170 : 110, alpha, (int)Math.Round(x), rowBottom, -1, true, top);
                Color color = current ? Color.FromArgb(235, 235, 235) : n == fastest ? Green : n == slowest ? Red : Color.FromArgb(200, 200, 200);
                PutDigits(Elapsed(length, true), fontSmall, color, alpha, timeX, rowBottom, top);
                string sum = Elapsed(total, true);
                PutDigits(sum, fontSmall, Color.FromArgb(105, 105, 105), alpha, right - DigitsWidth(sum, fontSmall), rowBottom, top);
                if (row + 1 < visible && row + lapScroll + 1 < rows)
                    using (var pen = new Pen(Gray(28, alpha), 1f))
                        cg.DrawLine(pen, x, rowBottom + 0.5f, right, rowBottom + 0.5f);
            }

            if (rows > visible)
            {
                float trackX = right + 9 * s, trackH = visible * rowH - 4 * s, w = 2.5f * s;
                float thumbH = Math.Max(10 * s, trackH * visible / rows);
                float thumbY = y + 2 * s + (trackH - thumbH) * lapScroll / (rows - visible);
                using (var path = RoundRect(new RectangleF(trackX, y + 2 * s, w, trackH), w / 2))
                using (var fill = new SolidBrush(Gray(30, alpha)))
                    cg.FillPath(fill, path);
                using (var path = RoundRect(new RectangleF(trackX, thumbY, w, thumbH), w / 2))
                using (var fill = new SolidBrush(Gray(120, alpha)))
                    cg.FillPath(fill, path);
            }
        }

        double LapTotal(int index)
        {
            double total = 0;
            for (int i = 0; i <= index; i++) total += laps[i];
            return total;
        }

        /// Grows the page for the laps (up to LapRowsMax rows), and back once they're reset.
        /// True when settled.
        bool StepTimerGrow(double dt)
        {
            int rows = swActive && laps.Count > 0 ? Math.Min(laps.Count + 1, LapRowsMax) : 0;
            float goal = Math.Max(0, rows - LapRowsBase) * LapRowH;
            if (Math.Abs(goal - timerGrow) < 0.3f) { timerGrow = goal; return true; }
            timerGrow += (goal - timerGrow) * (float)Math.Min(1, dt * 14);
            return false;
        }

        // MARK: Turning the dial, and the wheel

        static double AngleAt(PointF center, Point point)
        {
            return Math.Atan2(point.Y - center.Y, point.X - center.X) * 180 / Math.PI;
        }

        /// A press on the dial while nothing runs (and it shows the countdown) starts turning it.
        bool OnDialPress(Point point)
        {
            if (!TimerOpen || dp < 0.9 || TimerBusy || stopwatchMode || dialRect.IsEmpty) return false;
            var center = new PointF(dialRect.X + dialRect.Width / 2, dialRect.Y + dialRect.Height / 2);
            double dx = point.X - center.X, dy = point.Y - center.Y;
            if (Math.Sqrt(dx * dx + dy * dy) > dialRect.Width / 2 + 6 * scale) return false;
            dialDragging = true;
            dialTurned = false;
            Capture = true;
            dialAngle = AngleAt(center, point);
            dialMinutes = (float)(PhaseSeconds() / 60);
            Render();
            return true;
        }

        /// Clockwise adds a minute a tick (a turn is an hour); it goes past the top as often as
        /// you like, up to CustomMax.
        void MoveDial(Point point)
        {
            var center = new PointF(dialRect.X + dialRect.Width / 2, dialRect.Y + dialRect.Height / 2);
            double dx = point.X - center.X, dy = point.Y - center.Y;
            if (Math.Sqrt(dx * dx + dy * dy) < 8 * scale) return; // too near the middle to tell
            double angle = AngleAt(center, point), delta = angle - dialAngle;
            if (delta > 180) delta -= 360;
            if (delta < -180) delta += 360;
            dialAngle = angle;
            dialMinutes = Math.Max(1, Math.Min(CustomMax, dialMinutes + (float)(delta / 6)));
            int minutes = (int)Math.Round(dialMinutes);
            if (timerPreset != CustomPreset || minutes != customMinutes) { dialTurned = true; SetCustomMinutes(minutes); }
        }

        void EndDial()
        {
            dialDragging = false;
            Capture = false;
            if (dialTurned) SaveCustom();
            Render();
        }

        void SetCustomMinutes(int minutes)
        {
            customMinutes = Math.Max(1, Math.Min(CustomMax, minutes));
            timerPreset = CustomPreset;
            timerTotal = timerLeft = PhaseSeconds();
            Render();
        }

        void SaveCustom()
        {
            Settings.Set("timerCustom", customMinutes.ToString());
            Settings.Set("timerPreset", timerPreset.ToString());
            Program.Log("timer: custom " + customMinutes + " min");
        }

        /// The wheel: over the dial (nothing running) a minute a notch; over the laps, a row.
        void OnTimerWheel(System.Windows.Forms.MouseEventArgs e)
        {
            if (!TimerOpen || dp < 0.9 || e.Delta == 0) return;
            int notches = e.Delta > 0 ? 1 : -1;
            if (!lapsRect.IsEmpty && lapsRect.Contains(e.Location))
            {
                lapScroll -= notches;
                Render(); // DrawLapList clamps it
                return;
            }
            var center = new PointF(dialRect.X + dialRect.Width / 2, dialRect.Y + dialRect.Height / 2);
            double dx = e.X - center.X, dy = e.Y - center.Y;
            if (TimerBusy || stopwatchMode || dialRect.IsEmpty || Math.Sqrt(dx * dx + dy * dy) > dialRect.Width / 2 + 6 * scale) return;
            SetCustomMinutes((int)Math.Round(PhaseSeconds() / 60) + notches);
            SaveCustom();
        }

        static string PresetName(int minutes)
        {
            if (minutes == 0) return "Pomodoro";
            if (minutes < 60) return minutes + " min";
            return (minutes / 60) + " h" + (minutes % 60 > 0 ? " " + minutes % 60 + " min" : "");
        }

        /// A preset: plain grey text, or the chosen one on a soft lighter pill. Returns its right edge.
        float Chip(string label, float x, float y, float height, bool selected, float alpha, Action action)
        {
            float s = scale;
            float width = Measure(label, fontSmall) + 2 * 10 * s;
            var rect = new RectangleF(x, y, width, height);
            if (selected)
                using (var path = RoundRect(rect, height / 2))
                using (var fill = new SolidBrush(Gray(48, alpha)))
                    cg.FillPath(fill, path);
            PutText(label, fontSmall, selected ? 245 : 135, alpha, (int)Math.Round(x + width / 2), (int)Math.Round(rect.Bottom), 0, true, (int)Math.Round(rect.Y));
            AddHit(rect, pt => { action(); Render(); }, "timer: " + label);
            return x + width;
        }

        /// A round button centered at (x + d/2, cy): tinted (the color over black, its glyph in
        /// the color) or plain dark grey.
        void RoundButton(string glyph, Color color, bool tinted, float x, float cy, float d, float alpha, Action action, string name)
        {
            var rect = new RectangleF(x, cy - d / 2, d, d);
            using (var fill = new SolidBrush(tinted ? Dim(color, alpha * 0.24f) : Gray(38, alpha)))
                cg.FillEllipse(fill, rect);
            // The play triangle sits a touch right of center to look centered.
            float nudge = glyph == IconStart ? 1.2f * scale : 0;
            PutColored(glyph, iconFont, color, alpha, (int)Math.Round(x + d / 2 + nudge), (int)Math.Round(rect.Bottom), 0, (int)Math.Round(rect.Y));
            AddHit(rect, pt => { action(); Render(); }, "timer: " + name);
        }
    }
}
