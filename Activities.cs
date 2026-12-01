// Live activities: something the notch shows on its own for a moment (a volume change, a
// charger plugged in, a song starting...), the way the Dynamic Island does.
//
// The notch opens (or, already open, morphs) to the activity's width, crossfades from its
// usual header to the activity, and after the activity's time goes back. The highest-priority
// activity wins; one with the same key replaces the last (pressing volume-up five times updates
// one popup rather than queueing five). Pointing at the notch, the menu, a drag or the detail
// view take precedence; the activity's time only runs while it's actually on screen.

using System;
using System.Collections.Generic;
using System.Drawing;

namespace WinNotch
{
    sealed class Activity
    {
        /// A newer activity with the same key replaces this one.
        public string Key;
        /// Of everything waiting, the highest priority is shown (the newest among equals).
        public int Priority;
        /// Seconds on screen; 0 keeps it until it's dismissed.
        public double Duration = 3;
        /// The notch's width while it's shown, in DIPs.
        public float Width = 240;
        /// Draws it into the content buffer: (left, right, bottom, alpha), in pixels.
        public Action<int, int, int, float> Draw;
        /// Its clock runs even while it can't be seen (pointer on the notch, menu open), so a
        /// volume change from a while ago never pops up late.
        public bool Realtime;
        /// Alerts: the notch's background pulses toward this color while it's shown.
        public Color Tint = Color.Empty;

        internal double Shown; // seconds on screen so far
    }

    sealed partial class NotchWindow
    {
        readonly List<Activity> activities = new List<Activity>();
        Activity activity;           // the one to show
        Activity fadingActivity;     // the last one drawn, kept while it fades out
        float activityMix;           // 0: the usual header, 1: the activity (eased)
        double lastActivityTick = -1;
        bool activityWasVisible;

        bool ActivityVisible
        {
            get
            {
                return activity != null && !hovering && !pressing && !dragging && !menu.Visible
                    && dTarget < 0.5 && dp < 0.05;
            }
        }

        internal void ShowActivity(Activity next)
        {
            activities.RemoveAll(a => a.Key == next.Key);
            next.Shown = 0;
            if (Program.ActivityTest != null) next.Duration *= 3; // long enough to look at
            activities.Add(next);
            RefreshActivity();
            StartAnimation(); // its content may have changed even if it's the same one
        }

        internal void DismissActivity(string key)
        {
            if (activities.RemoveAll(a => a.Key == key) > 0) RefreshActivity();
        }

        void RefreshActivity()
        {
            Activity best = null;
            foreach (var a in activities)
                if (best == null || a.Priority >= best.Priority) best = a;
            if (best == activity) return;
            activity = best;
            if (best != null) fadingActivity = best;
            UpdateTargetWidth();
            Evaluate();
            StartAnimation();
        }

        /// From Poll: runs the shown activity's clock (only while it's visible) and lets
        /// finished ones go.
        void TickActivities(double now)
        {
            double dt = lastActivityTick < 0 ? 0 : now - lastActivityTick;
            lastActivityTick = now;
            bool visible = ActivityVisible;
            if (visible && p > 0.9) activity.Shown += dt;
            foreach (var a in activities)
                if (a.Realtime && !(visible && a == activity && p > 0.9)) a.Shown += dt;
            if (activities.RemoveAll(a => a.Duration > 0 && a.Shown >= a.Duration) > 0) RefreshActivity();

            visible = ActivityVisible;
            if (visible != activityWasVisible)
            {
                activityWasVisible = visible;
                UpdateTargetWidth(); // the notch takes the activity's width, or gives it back
                StartAnimation();
            }
        }

        /// Eases the crossfade between the header and the activity. True when settled.
        bool StepActivity(double dt)
        {
            float goal = ActivityVisible ? 1 : 0;
            if (target > 0.5 ? p < 0.02 : p < 0.0005)
                activityMix = goal; // closed: nothing on screen to crossfade from
            else if (target > 0.5)
            {
                // Open: crossfade between the header and the activity.
                activityMix += (goal - activityMix) * (float)(1 - Math.Exp(-dt / 0.06));
                if (Math.Abs(goal - activityMix) < 0.01f) activityMix = goal;
            }
            // Closing: keep showing what was there, fading out with the shape, rather than
            // flashing the header up inside a shrinking notch.
            if (activityMix == 0 && activity == null) fadingActivity = null;
            // A tinted activity pulses, so frames keep coming while it's on screen.
            bool pulsing = goal == 1 && activity.Tint != Color.Empty;
            return activityMix == goal && !pulsing;
        }

        /// The notch's fill: black, or pulsing toward an alert's tint while one is shown.
        Color NotchBackground()
        {
            var shown = activity ?? fadingActivity;
            if (shown == null || shown.Tint == Color.Empty || activityMix <= 0) return Color.Black;
            double pulse = 0.55 + 0.45 * Math.Sin(Now * 2 * Math.PI / 1.4);
            float k = (float)(0.42 * pulse) * activityMix;
            return Color.FromArgb((int)(shown.Tint.R * k), (int)(shown.Tint.G * k), (int)(shown.Tint.B * k));
        }

        void DrawActivity(int left, int right, int bottom, float alpha)
        {
            var shown = activity ?? fadingActivity;
            if (shown != null && shown.Draw != null && alpha > 0) shown.Draw(left, right, bottom, alpha);
        }

        /// A plain message: a title, and an optional grey detail after it, centered.
        internal void ShowMessage(string key, string title, string detail, double seconds = 2.5)
        {
            float s = scale, gap = 10 * s;
            float content = Measure(title, fontValue) + (detail != null ? gap + Measure(detail, fontLabel) : 0);
            ShowActivity(new Activity
            {
                Key = key,
                Priority = 1,
                Duration = seconds,
                Width = content / s + 2 * (NotchTop + WingPad) + 8,
                Draw = (left, right, bottom, alpha) =>
                {
                    int width = Measure(title, fontValue) + (detail != null ? (int)gap + Measure(detail, fontLabel) : 0);
                    int x = (left + right - width) / 2;
                    x = PutText(title, fontValue, 255, alpha, x, bottom, -1, true);
                    if (detail != null) PutText(detail, fontLabel, 150, alpha, x + (int)gap, bottom, -1, true);
                },
            });
        }
    }
}
