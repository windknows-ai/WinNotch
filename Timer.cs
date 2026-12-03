// The timer: a countdown (5 minutes to an hour) or Pomodoro (25 minutes of focus, then a
// 5-minute break, a 15-minute one after every fourth). It has a page of its own in the detail
// view (right-click → Timer, or click the timer in the header). While it runs or is paused,
// a Timer group at the left of the header shows what's left. When a phase ends there's a
// chime and an activity; Pomodoro goes straight on into the next phase.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;

namespace WinNotch
{
    sealed partial class NotchWindow
    {
        const float TimerH = 106f, TimerW = 560f;
        const string IconTimer = ""; // Stopwatch

        /// Minutes for each preset; 0 is Pomodoro.
        static readonly int[] TimerPresets = { 0, 5, 10, 15, 30, 60 };
        const int FocusMinutes = 25, ShortBreakMinutes = 5, LongBreakMinutes = 15, FocusRounds = 4;
        static readonly Color FocusColor = Color.FromArgb(255, 99, 82), BreakColor = Color.FromArgb(52, 199, 150);

        int timerPreset;              // index into TimerPresets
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

        bool Pomodoro { get { return TimerPresets[timerPreset] == 0; } }
        bool TimerOpen { get { return detailPage == DetailPage.Timer && dTarget > 0.5; } }
        double TimerLeft { get { return timerRunning ? Math.Max(0, timerEnd - Now) : timerLeft; } }

        void LoadTimer()
        {
            int preset;
            if (int.TryParse(Settings.Get("timerPreset"), out preset) && preset >= 0 && preset < TimerPresets.Length) timerPreset = preset;
            timerTotal = timerLeft = PhaseSeconds();
            timerTick = new System.Windows.Forms.Timer { Interval = 200 };
            timerTick.Tick += delegate { TickTimer(); };
        }

        /// The current phase's full length.
        double PhaseSeconds()
        {
            if (!Pomodoro) return TimerPresets[timerPreset] * 60;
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

        static string Clock(double seconds)
        {
            int total = (int)Math.Ceiling(seconds - 0.001);
            if (total >= 3600) return (total / 3600) + ":" + (total / 60 % 60).ToString("00") + ":" + (total % 60).ToString("00");
            return (total / 60).ToString("00") + ":" + (total % 60).ToString("00");
        }

        // MARK: Control

        void StartTimer()
        {
            if (!timerActive)
            {
                timerActive = true;
                timerTotal = timerLeft = PhaseSeconds();
                UpdateTargetWidth(); // the Timer group joins the header
            }
            timerEnd = Now + timerLeft;
            timerRunning = true;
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
            timerTick.Stop();
            pomodoroBreak = false;
            focusDone = 0;
            timerTotal = timerLeft = PhaseSeconds();
            if (was) UpdateTargetWidth();
            StartAnimation();
        }

        void SetTimerPreset(int index)
        {
            if (index == timerPreset && !timerActive) return;
            timerPreset = index;
            Settings.Set("timerPreset", index.ToString());
            ResetTimer();
        }

        void TickTimer()
        {
            if (!timerRunning) return;
            if (TimerLeft <= 0) { PhaseEnded(true); return; }
            int second = (int)Math.Ceiling(TimerLeft);
            if (second != timerShownSecond) { timerShownSecond = second; Render(); }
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

        /// The Timer group in the header: a ring of what's left, and the time.
        int DrawTimerGroup(int x, int bottom, float alpha, bool draw)
        {
            float s = scale;
            int d = (int)Math.Round(15 * s);
            int start = x;
            if (draw)
            {
                float stroke = 2.2f * s;
                var ring = new RectangleF(x + stroke / 2, (bottom - d) / 2f + stroke / 2, d - stroke, d - stroke);
                using (var track = new Pen(Gray(44, alpha), stroke)) cg.DrawEllipse(track, ring);
                float left = (float)(timerTotal > 0 ? TimerLeft / timerTotal : 0);
                if (left > 0.003f)
                    using (var pen = new Pen(Dim(PhaseColor, alpha * (timerRunning ? 1 : 0.55f)), stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        cg.DrawArc(pen, ring, -90, 360 * left);
            }
            Ink(x + d);
            x += d + (int)Math.Round(7 * s);
            x = Slot(Clock(TimerLeft), TimerLeft >= 3600 ? "8:88:88" : "88:88", x, bottom, alpha, draw, fontValue, timerRunning ? 255 : 150);
            if (draw) AddHeaderHit(new RectangleF(start, rowOffset, x - start, bottom), pt => { if (TimerOpen) CloseTimer(); else OpenTimer(true); });
            return x;
        }

        /// The timer page: a large ring with the time, the presets, and the controls.
        void DrawTimer(float x0, float w, float h, float rt, float alpha)
        {
            float s = scale;
            float left = x0 + rt + 16 * s, right = x0 + w - rt - 16 * s;
            float top = NotchH * s + 4 * s, bottom = h - 12 * s;
            if (right - left < 200 * s || bottom - top < 60 * s) return;

            // The ring and the buttons beside it, together in the middle of the page.
            float d = bottom - top - 2 * s;
            float presetsW = 6 * s * (TimerPresets.Length - 1);
            foreach (int minutes in TimerPresets) presetsW += Measure(PresetName(minutes), fontSmall) + 24 * s;
            left = Math.Max(left, x0 + (w - (d + 22 * s + presetsW)) / 2);
            var ring = new RectangleF(left, top + 1 * s, d, d);
            float stroke = 5f * s;
            var inner = RectangleF.Inflate(ring, -stroke / 2, -stroke / 2);
            using (var track = new Pen(Gray(36, alpha), stroke)) cg.DrawEllipse(track, inner);
            float part = (float)(timerTotal > 0 ? TimerLeft / timerTotal : 1);
            if (part > 0.003f)
                using (var pen = new Pen(Dim(PhaseColor, alpha * (timerActive && !timerRunning ? 0.55f : 1)), stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    cg.DrawArc(pen, inner, -90, 360 * part);
            int cx = (int)Math.Round(ring.X + d / 2), cy = (int)Math.Round(ring.Y + d / 2);
            PutText(Clock(TimerLeft), fontTitle, timerActive && !timerRunning ? 170 : 255, alpha, cx, cy + (int)Math.Round(4 * s), 0, true, cy - (int)Math.Round(18 * s));
            PutText(PhaseName, fontSmall, 130, alpha, cx, cy + (int)Math.Round(20 * s), 0, true, cy + (int)Math.Round(4 * s));

            // Presets, then the controls under them.
            float x = ring.Right + 22 * s;
            float rowH = 24 * s, row1 = top + 8 * s, row2 = bottom - 30 * s;
            for (int i = 0; i < TimerPresets.Length; i++)
            {
                int index = i;
                x = Pill(PresetName(TimerPresets[i]), x, row1, rowH, i == timerPreset, alpha, () => SetTimerPreset(index)) + 6 * s;
            }

            x = ring.Right + 22 * s;
            string primary = timerRunning ? "Pause" : timerActive ? "Resume" : "Start";
            x = Pill(primary, x, row2, 28 * s, true, alpha, () => { if (timerRunning) PauseTimer(); else StartTimer(); }, 26) + 8 * s;
            if (timerActive)
            {
                x = Pill("Reset", x, row2, 28 * s, false, alpha, ResetTimer, 18) + 8 * s;
                if (Pomodoro) Pill("Skip", x, row2, 28 * s, false, alpha, () => PhaseEnded(false), 18);
            }
        }

        static string PresetName(int minutes)
        {
            return minutes == 0 ? "Pomodoro" : minutes >= 60 ? (minutes / 60) + " h" : minutes + " min";
        }

        /// A rounded button: filled white with dark text (selected or primary), or outlined.
        /// Returns its right edge.
        float Pill(string label, float x, float y, float height, bool filled, float alpha, Action action, float padding = 12)
        {
            float s = scale;
            float width = Measure(label, fontSmall) + 2 * padding * s;
            var rect = new RectangleF(x, y, width, height);
            using (var path = RoundRect(rect, height / 2))
            {
                if (filled) using (var fill = new SolidBrush(Gray(236, alpha))) cg.FillPath(fill, path);
                else using (var pen = new Pen(Gray(64, alpha), 1f * s)) cg.DrawPath(pen, path);
            }
            PutText(label, fontSmall, filled ? 0 : 200, alpha, (int)Math.Round(x + width / 2), (int)Math.Round(rect.Bottom), 0, true, (int)Math.Round(rect.Y));
            AddHit(rect, pt => { action(); Render(); }, "timer: " + label);
            return x + width;
        }
    }
}
