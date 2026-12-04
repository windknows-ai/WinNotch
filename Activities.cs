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
        /// Seconds of entrance animation after it's shown (frames keep coming until then).
        public double AnimateFor;
        /// Pointing at it doesn't open the notch: it stays, its clock waits, and what it drew
        /// with AddActivityHit can be clicked (a screenshot to drag out, the volume to adjust).
        public bool Interactive;

        internal double Started; // when ShowActivity put it up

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

        float islandMix;             // 0: no island, 1: the island fully out (linear; eased when drawn)

        /// In the always-open modes the header stays put: activities show in a small island
        /// that comes out below the notch instead of taking its place.
        bool IslandMode { get { return AlwaysOpen; } }

        bool ActivityVisible
        {
            get
            {
                if (activity == null || dragging || menu.Visible) return false;
                if (IslandMode) return true;
                return (!hovering || activity.Interactive) && !pressing && dTarget < 0.5 && dp < 0.05;
            }
        }

        /// An interactive activity is up and the pointer is on it.
        bool OnInteractiveActivity { get { return ActivityVisible && activity.Interactive && hovering; } }

        readonly List<KeyValuePair<RectangleF, Action<PointF>>> activityHits = new List<KeyValuePair<RectangleF, Action<PointF>>>();

        /// A clickable part of an interactive activity, recorded as it's drawn.
        void AddActivityHit(RectangleF rect, Action<PointF> action)
        {
            activityHits.Add(new KeyValuePair<RectangleF, Action<PointF>>(rect, action));
        }

        /// A press on an interactive activity in the notch. True if it landed on something.
        bool OnActivityPress(Point point)
        {
            if (!ActivityVisible || !activity.Interactive || activityMix < 0.9f || IslandMode) return false;
            for (int i = activityHits.Count - 1; i >= 0; i--)
                if (activityHits[i].Key.Contains(point))
                {
                    activityHits[i].Value(point);
                    StartAnimation();
                    return true;
                }
            return false;
        }

        internal void ShowActivity(Activity next)
        {
            activities.RemoveAll(a => a.Key == next.Key);
            next.Shown = 0;
            next.Started = Now;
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
            if (visible && p > 0.9 && !OnInteractiveActivity) activity.Shown += dt; // waits while it's pointed at
            foreach (var a in activities)
                if (a.Realtime && !(visible && a == activity && p > 0.9)) a.Shown += dt;
            if (activities.RemoveAll(a => a.Duration > 0 && a.Shown >= a.Duration) > 0)
            {
                if (Program.Debug) Program.Log("activity: done (hovering " + hovering + ", visible " + visible + ")");
                RefreshActivity();
            }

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
            bool visible = ActivityVisible;
            float goal = visible && !IslandMode ? 1 : 0;
            float islandGoal = visible && IslandMode && p > 0.9 ? 1 : 0;
            float islandStep = (float)(dt / 0.32);
            islandMix = islandGoal > islandMix ? Math.Min(islandGoal, islandMix + islandStep) : Math.Max(islandGoal, islandMix - islandStep);
            if (target > 0.5 ? p < 0.02 : p < 0.0005)
                activityMix = goal; // closed: nothing on screen to crossfade from
            else if (target > 0.5)
            {
                // Open: switch between the header and the activity at a steady pace (0.22 s):
                // the first half fades one out, the second fades the other in (see DrawContent).
                float step = (float)(dt / 0.22);
                activityMix = goal > activityMix ? Math.Min(goal, activityMix + step) : Math.Max(goal, activityMix - step);
            }
            // Closing: keep showing what was there, fading out with the shape, rather than
            // flashing the header up inside a shrinking notch.
            if (activityMix == 0 && islandMix == 0 && activity == null) fadingActivity = null;
            // A tinted activity pulses, and one with an entrance plays it out: frames keep coming.
            bool moving = (goal == 1 || islandGoal == 1) && (activity.Tint != Color.Empty || Now - activity.Started < activity.AnimateFor);
            return activityMix == goal && islandMix == islandGoal && !moving;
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

        /// The island's fill: black, or pulsing toward an alert's tint (the notch stays black).
        Color IslandBackground()
        {
            var shown = activity ?? fadingActivity;
            if (shown == null || shown.Tint == Color.Empty || islandMix <= 0) return Color.Black;
            double pulse = 0.55 + 0.45 * Math.Sin(Now * 2 * Math.PI / 1.4);
            float k = (float)(0.42 * pulse) * islandMix;
            return Color.FromArgb((int)(shown.Tint.R * k), (int)(shown.Tint.G * k), (int)(shown.Tint.B * k));
        }

        const float IslandH = 30f; // DIPs below the notch, when fully out

        /// Where the island is this frame, given the notch's shape (pixels). Empty when it's in.
        /// It grows out of the notch's bottom edge, its top corners flaring into it the way the
        /// notch flares into the top of the screen.
        RectangleF IslandRect(float x0, float w, float h, float rt, float rb, out float irt, out float irb)
        {
            irt = irb = 0;
            var shown = activity ?? fadingActivity;
            if (islandMix <= 0.001f || shown == null) return RectangleF.Empty;
            float s = scale, e = islandMix * islandMix * (3 - 2 * islandMix);
            float full = Math.Min(shown.Width * s, w - 2 * (rt + rb));
            if (full < 40 * s) return RectangleF.Empty;
            float iw = full * (0.6f + 0.4f * e), ih = IslandH * s * e;
            irt = Math.Min(NotchTop * s, ih / 2);
            irb = Math.Max(0, Math.Min(NotchBottom * s, ih - irt));
            return new RectangleF(x0 + (w - iw) / 2, h, iw, ih);
        }

        void DrawActivity(int left, int right, int bottom, float alpha)
        {
            var shown = activity ?? fadingActivity;
            activityHits.Clear();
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
