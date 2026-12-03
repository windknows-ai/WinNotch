// Now Playing in the notch:
//
//   * Header item ("Media"): the cover, the title (scrolling when it doesn't fit) and four level
//     bars that move with what's actually coming out of the speakers. A short click on it plays
//     or pauses; a long press drags it like any other group.
//   * A live activity when the track changes: cover, title and artist for a few seconds.
//   * A detail card: large cover (click to bring the player forward), title, artist · album,
//     progress (draggable when the player allows seeking), previous / play-pause / next, and
//     when several apps have media, a chip for each to pick which one the card controls.
//
// Scrolling, level bars and progress animate at 30 fps from their own timer, and only while
// they're on screen and something plays; the rest of the time Now Playing costs nothing.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace WinNotch
{
    sealed partial class NotchWindow
    {
        readonly MediaWatcher media = new MediaWatcher();
        readonly Timer mediaTimer = new Timer { Interval = 33 };
        string selectedMedia;        // picked in the detail card; null follows Windows' current session
        string lastTrackKey;
        bool mediaPrimed;
        List<MediaSource> demoSources;

        // Title scrolling and level bars.
        string marqueeText;
        double marqueeStart;
        readonly float[] levels = new float[4];

        // Clicks in the detail view: regions recorded as the cards draw.
        readonly List<KeyValuePair<RectangleF, Action<PointF>>> detailHits = new List<KeyValuePair<RectangleF, Action<PointF>>>();
        MediaSource seekSource;
        bool seeking;
        RectangleF seekBar;
        float seekFraction;
        double seekShownUntil;

        const float MediaTitleW = 140f, MediaCardMinW = 340f;
        const string IconMusic = "", IconPlay = "", IconPause = "", IconPrevious = "", IconNext = "";

        void StartMedia()
        {
            if (Program.MediaDemo) demoSources = DemoSources();
            media.Changed += OnMediaChanged;
            media.Start(action =>
            {
                try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); } catch { }
            });
            mediaTimer.Tick += delegate { MediaFrame(); };
        }

        List<MediaSource> MediaSources { get { return demoSources ?? media.Sources; } }

        /// What the notch shows: the source picked in the card, else the one Windows' media keys
        /// control, else whichever is playing, else any with a track.
        MediaSource NowPlaying
        {
            get
            {
                var sources = MediaSources;
                MediaSource current = null, playing = null, any = null;
                foreach (var source in sources)
                {
                    if (source.Id == selectedMedia) return source;
                    if (source.Id == media.CurrentId) current = source;
                    if (playing == null && source.Playing) playing = source;
                    if (any == null && source.HasTrack) any = source;
                }
                return current ?? playing ?? any ?? (sources.Count > 0 ? sources[0] : null);
            }
        }

        void OnMediaChanged()
        {
            var now = NowPlaying;
            string key = now != null && now.HasTrack ? now.Id + "\n" + now.Title + "\n" + now.Artist : null;
            if (key != null && key != lastTrackKey)
            {
                // A new track (not the first look at what was already playing, and not a pause).
                if (mediaPrimed && now.Playing && LiveOn(LiveKind.Media)) ShowSongActivity(now);
                lastTrackKey = key;
            }
            mediaPrimed = true;
            if (seeking) return;
            if (p > 0.5 && !animating) Render();
        }

        // MARK: Animation

        /// Whether anything Now Playing draws is on screen and moving.
        bool MediaAnimating()
        {
            var now = NowPlaying;
            bool open = p > 0.9;
            bool headerShows = open && Shows(Item.Media) && activityMix < 1 && dp < 0.05;
            bool cardShows = dp > 0.5 && Shows(Item.Media);
            bool songShows = open && activity != null && activity.Key == "song" && activityMix > 0;
            if (!headerShows && !cardShows && !songShows) return false;
            bool playing = now != null && now.Playing;
            bool scrolling = headerShows && marqueeText != null && Measure(marqueeText, fontValue) > MediaTitleW * scale;
            return playing || scrolling || seeking || LevelsMoving();
        }

        bool LevelsMoving()
        {
            foreach (float level in levels) if (level > 0.02f) return true;
            return false;
        }

        /// From Poll: runs the 30 fps timer only while it's needed.
        void UpdateMediaTimer()
        {
            bool needed = MediaAnimating();
            if (needed != mediaTimer.Enabled) mediaTimer.Enabled = needed;
        }

        void MediaFrame()
        {
            // Level bars follow the output's peak: quick up, slower down.
            var now = NowPlaying;
            bool playing = now != null && now.Playing;
            float peak = playing ? (Program.MediaDemo ? 0.55f + 0.35f * (float)Math.Sin(Now * 7.3) : audio != null ? audio.Peak() : 0) : 0;
            for (int i = 0; i < levels.Length; i++)
            {
                double wobble = 0.55 + 0.45 * Math.Sin(Now * (6.1 + i * 2.3) + i * 1.7);
                float goal = playing ? (float)Math.Min(1, Math.Pow(peak, 0.6) * wobble * 1.25) : 0;
                float k = goal > levels[i] ? 0.55f : 0.18f;
                levels[i] += (goal - levels[i]) * k;
            }
            if (!animating) Render();
        }

        // MARK: Header item

        /// Cover, title and level bars, in fixed widths so nothing around them shifts.
        int DrawMediaGroup(int x, int bottom, float alpha, bool draw)
        {
            float s = scale;
            var now = NowPlaying;
            int cover = (int)Math.Round(20 * s);
            if (draw) DrawCover(now, x, (bottom - cover) / 2f, cover, 4.5f * s, alpha);
            x += cover + (int)Math.Round(8 * s);

            int slot = (int)Math.Round(MediaTitleW * s);
            string title = now == null || !now.HasTrack ? "Not playing" : now.Title;
            if (draw)
            {
                bool idle = now == null || !now.HasTrack;
                DrawScrolling(title, idle ? fontLabel : fontValue, idle ? 140 : 255, alpha, x, slot, bottom);
            }
            else Ink(x + Math.Min(slot, Measure(title, fontValue)));
            x += slot + (int)Math.Round(8 * s);

            int barsW = (int)Math.Round(17 * s);
            if (draw) DrawLevels(x, bottom, barsW, (int)Math.Round(14 * s), now != null ? now.Accent : Color.White, alpha, now != null && now.Playing);
            Ink(x + barsW);
            return x + barsW;
        }

        /// Text in a fixed slot; if it's too long it scrolls (after a pause at the start), with
        /// soft edges where it's cut off.
        void DrawScrolling(string text, IntPtr font, int brightness, float alpha, int x, int slot, int bottom)
        {
            float s = scale;
            if (text != marqueeText) { marqueeText = text; marqueeStart = Now; }
            int width = Measure(text, font);
            if (width <= slot)
            {
                PutText(text, font, brightness, alpha, x, bottom, -1, true);
                return;
            }
            int gap = (int)Math.Round(36 * s);
            double cycle = (width + gap) / (30.0 * s);          // seconds to scroll one loop at 30 DIP/s
            double t = (Now - marqueeStart) % (cycle + 2.0);    // 2 s resting at the start of each loop
            int offset = t < 2.0 ? 0 : (int)Math.Round((t - 2.0) / cycle * (width + gap));

            cg.Flush(FlushIntention.Sync);
            Native.IntersectClipRect(contentDc, x, rowOffset, x + slot, bottom + rowOffset);
            PutText(text, font, brightness, alpha, x - offset, bottom, -1, true);
            if (offset > 0) PutText(text, font, brightness, alpha, x - offset + width + gap, bottom, -1, true);
            Native.SelectClipRgn(contentDc, IntPtr.Zero);

            // Fade the cut edges into the background.
            int fade = (int)Math.Round(14 * s);
            var background = NotchBackground();
            using (var right = new LinearGradientBrush(new Rectangle(x + slot - fade, 0, fade + 1, bottom), Color.FromArgb(0, background), background, LinearGradientMode.Horizontal))
                cg.FillRectangle(right, x + slot - fade, 0, fade, bottom);
            if (offset > 0)
                using (var left = new LinearGradientBrush(new Rectangle(x - 1, 0, fade + 1, bottom), background, Color.FromArgb(0, background), LinearGradientMode.Horizontal))
                    cg.FillRectangle(left, x, 0, fade, bottom);
        }

        void DrawLevels(int x, int bottom, int width, int height, Color color, float alpha, bool playing)
        {
            float s = scale;
            float barW = Math.Max(2, (float)Math.Round(2.6 * s)), gap = (width - 4 * barW) / 3;
            float min = Math.Max(2, (float)Math.Round(2.5 * s));
            using (var brush = new SolidBrush(Dim(playing ? color : Color.FromArgb(120, 120, 120), alpha)))
                for (int i = 0; i < 4; i++)
                {
                    float h = min + (height - min) * Math.Max(0, Math.Min(1, levels[i]));
                    using (var path = RoundRect(new RectangleF(x + i * (barW + gap), (bottom - h) / 2f, barW, h), barW / 2))
                        cg.FillPath(brush, path);
                }
        }

        /// The cover in a rounded square, or a music note when there's none.
        void DrawCover(MediaSource source, float x, float y, float size, float radius, float alpha)
        {
            var rect = new RectangleF(x, y, size, size);
            using (var path = RoundRect(rect, radius))
            {
                var art = source != null ? source.Art : null;
                if (art != null)
                {
                    var scaled = ScaledArt(art, (int)Math.Round(size));
                    using (var brush = new TextureBrush(scaled))
                    {
                        brush.TranslateTransform(x, y);
                        cg.FillPath(brush, path);
                    }
                    if (alpha < 1)
                        using (var veil = new SolidBrush(Color.FromArgb((int)(255 * (1 - alpha)), NotchBackground())))
                            cg.FillPath(veil, path);
                }
                else
                {
                    using (var fill = new SolidBrush(Gray(44, alpha))) cg.FillPath(fill, path);
                    PutColored(IconMusic, iconFont, Color.FromArgb(150, 150, 150), alpha, (int)Math.Round(x + size / 2), (int)Math.Round(y + size), 0, (int)Math.Round(y));
                }
            }
        }

        Bitmap scaledArtSource, scaledArt;
        Bitmap scaledArtSource2, scaledArt2;

        /// The cover at a pixel size, cached (two sizes: header/activity and card).
        Bitmap ScaledArt(Bitmap art, int size)
        {
            if (scaledArtSource == art && scaledArt != null && scaledArt.Width == size) return scaledArt;
            if (scaledArtSource2 == art && scaledArt2 != null && scaledArt2.Width == size) return scaledArt2;
            var scaled = new Bitmap(size, size);
            using (var g = Graphics.FromImage(scaled))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(art, 0, 0, size, size);
            }
            // Keep the newest two.
            if (scaledArt2 != null) scaledArt2.Dispose();
            scaledArtSource2 = scaledArtSource;
            scaledArt2 = scaledArt;
            scaledArtSource = art;
            scaledArt = scaled;
            return scaled;
        }

        // MARK: Song-change activity

        void ShowSongActivity(MediaSource source)
        {
            float s = scale;
            string title = source.Title, artist = source.Artist;
            float text = Math.Max(Measure(title, fontValue), Measure(artist, fontLabel)) / s;
            ShowActivity(new Activity
            {
                Key = "song", Priority = 1, Duration = 3.2, Realtime = true,
                Width = Math.Max(260, Math.Min(460, text + 120)),
                Draw = (l, r, b, a) =>
                {
                    int cover = (int)Math.Round(24 * s);
                    int x = l + (int)Math.Round(2 * s);
                    DrawCover(source, x, (b - cover) / 2f, cover, 5.5f * s, a);
                    x += cover + (int)Math.Round(10 * s);
                    int barsW = (int)Math.Round(17 * s);
                    int barsX = r - barsW - (int)Math.Round(4 * s);
                    DrawLevels(barsX, b, barsW, (int)Math.Round(14 * s), source.Accent, a, source.Playing);
                    // Title, then the artist in grey; whatever doesn't fit is cut short.
                    int room = barsX - (int)Math.Round(10 * s) - x;
                    string t = Fit(title, fontValue, room);
                    int end = PutText(t, fontValue, 255, a, x, b, -1, true);
                    if (artist.Length > 0 && t == title)
                    {
                        int left = barsX - (int)Math.Round(10 * s) - end - (int)Math.Round(8 * s);
                        if (left > Measure("…", fontLabel) * 3)
                            PutText(Fit(artist, fontLabel, left), fontLabel, 150, a, end + (int)Math.Round(8 * s), b, -1, true);
                    }
                },
            });
        }

        /// The text, cut short with an ellipsis to fit width.
        string Fit(string text, IntPtr font, int width)
        {
            if (Measure(text, font) <= width) return text;
            for (int n = text.Length - 1; n > 0; n--)
            {
                string cut = text.Substring(0, n).TrimEnd() + "…";
                if (Measure(cut, font) <= width) return cut;
            }
            return "";
        }

        // MARK: Detail card

        void DrawMediaCard(RectangleF r, float alpha)
        {
            float s = scale, pad = CardPad * s;
            var now = NowPlaying;
            float cover = r.Height - 2 * pad;
            float cx = r.X + pad, cy = r.Y + pad;
            DrawCover(now, cx, cy, cover, 8 * s, alpha);
            if (now != null) AddHit(new RectangleF(cx, cy, cover, cover), pt => MediaWatcher.Activate(now.AppId), "cover");

            int x = (int)Math.Round(cx + cover + 12 * s), right = (int)Math.Round(r.Right - pad);
            if (now == null || !now.HasTrack)
            {
                PutText(now == null ? "Nothing playing" : now.AppName, fontValue, 160, alpha, x, (int)Math.Round(r.Y + r.Height / 2), -1, true, (int)Math.Round(r.Y));
                DrawSourceChips(right, (int)Math.Round(r.Y + pad), alpha);
                return;
            }

            // Title (and source chips beside it), then artist · album.
            int chipsLeft = DrawSourceChips(right, (int)Math.Round(r.Y + pad), alpha);
            int titleTop = (int)Math.Round(r.Y + pad - 2 * s), titleBottom = titleTop + (int)Math.Round(22 * s);
            PutText(Fit(now.Title, fontTime, chipsLeft - (int)Math.Round(8 * s) - x), fontTime, 255, alpha, x, titleBottom, -1, true, titleTop);
            string by = now.Artist + (now.Album.Length > 0 && now.Album != now.Title ? "  ·  " + now.Album : "");
            int byBottom = titleBottom + (int)Math.Round(17 * s);
            PutText(Fit(by, fontLabel, right - x), fontLabel, 150, alpha, x, byBottom, -1, true, titleBottom);

            // Progress: elapsed, bar, total.
            int barTop = byBottom + (int)Math.Round(8 * s), barBottom = barTop + (int)Math.Round(16 * s);
            var duration = now.Duration;
            bool timed = duration > TimeSpan.Zero;
            float fraction = timed ? (float)(now.PositionNow.TotalSeconds / duration.TotalSeconds) : 0;
            if (seeking || Now < seekShownUntil) fraction = seekFraction;
            string elapsed = timed ? Clock(TimeSpan.FromSeconds(fraction * duration.TotalSeconds)) : "";
            string total = timed ? Clock(duration) : "";
            int timeW = Measure("88:88", fontLabel);
            PutText(elapsed, fontLabel, 150, alpha, x + timeW, barBottom, 1, true, barTop);
            PutText(total, fontLabel, 150, alpha, right, barBottom, 1, true, barTop);
            float bx = x + timeW + 8 * s, bw = right - timeW - 8 * s - bx;
            float bh = Math.Max(3, (float)Math.Round(4 * s)), by2 = (barTop + barBottom) / 2f - bh / 2;
            using (var track = new SolidBrush(Gray(60, alpha)))
            using (var path = RoundRect(new RectangleF(bx, by2, bw, bh), bh / 2)) cg.FillPath(track, path);
            if (timed && fraction > 0)
                using (var fill = new SolidBrush(Dim(now.CanSeek ? now.Accent : Color.FromArgb(200, 200, 200), alpha)))
                using (var path = RoundRect(new RectangleF(bx, by2, Math.Max(bh, bw * Math.Min(1, fraction)), bh), bh / 2)) cg.FillPath(fill, path);
            if (timed && now.CanSeek)
            {
                // A knob shows it can be dragged.
                float knob = 10 * s, kx = bx + bw * Math.Min(1, fraction);
                using (var dot = new SolidBrush(Dim(Color.White, alpha)))
                    cg.FillEllipse(dot, kx - knob / 2, by2 + bh / 2 - knob / 2, knob, knob);
                seekBar = new RectangleF(bx, by2, bw, bh);
                AddHit(new RectangleF(bx - 6 * s, barTop, bw + 12 * s, barBottom - barTop), BeginSeek, "seek");
            }

            // Buttons.
            int buttonsTop = barBottom + (int)Math.Round(4 * s), buttonsBottom = (int)Math.Round(r.Bottom - pad + 2 * s);
            int center = (x + right) / 2, spacing = (int)Math.Round(46 * s);
            MediaButton(IconPrevious, center - spacing, buttonsTop, buttonsBottom, now.CanPrevious, alpha, () => media.Previous(now.Id));
            MediaButton(now.Playing ? IconPause : IconPlay, center, buttonsTop, buttonsBottom, now.CanPlayPause, alpha, () => TogglePlay(now));
            MediaButton(IconNext, center + spacing, buttonsTop, buttonsBottom, now.CanNext, alpha, () => media.Next(now.Id));
        }

        void MediaButton(string glyph, int center, int top, int bottom, bool enabled, float alpha, Action action)
        {
            float s = scale;
            PutColored(glyph, mediaIconFont, enabled ? Color.White : Color.FromArgb(90, 90, 90), alpha, center, bottom, 0, top);
            if (enabled)
            {
                int half = (int)Math.Round(18 * s);
                AddHit(new RectangleF(center - half, top, 2 * half, bottom - top), pt => action(),
                    glyph == IconPrevious ? "previous" : glyph == IconNext ? "next" : "playpause");
            }
        }

        /// A chip per app with media when there's more than one; the shown one is ringed.
        /// Returns where they start (or `right` when there are none).
        int DrawSourceChips(int right, int top, float alpha)
        {
            var sources = MediaSources;
            if (sources.Count < 2) return right;
            float s = scale;
            int size = (int)Math.Round(18 * s), gap = (int)Math.Round(6 * s);
            var shown = NowPlaying;
            int x = right;
            for (int i = sources.Count - 1; i >= 0; i--)
            {
                var source = sources[i];
                x -= size;
                var rect = new RectangleF(x, top, size, size);
                using (var path = RoundRect(rect, 5 * s))
                {
                    if (source.AppIcon != null)
                    {
                        using (var brush = new TextureBrush(ScaledIcon(source.AppIcon, size)))
                        {
                            brush.TranslateTransform(x, top);
                            cg.FillPath(brush, path);
                        }
                    }
                    else
                    {
                        using (var fill = new SolidBrush(Gray(60, alpha))) cg.FillPath(fill, path);
                        PutText(source.AppName.Length > 0 ? source.AppName.Substring(0, 1).ToUpperInvariant() : "?", fontLabel, 230, alpha, x + size / 2, top + size, 0, true, top);
                    }
                    bool isShown = shown != null && source.Id == shown.Id;
                    using (var ring = new Pen(isShown ? Dim(Color.White, alpha) : Gray(70, alpha), isShown ? 1.6f * s : 1f))
                        cg.DrawPath(ring, path);
                }
                if (source.Playing)
                    using (var dot = new SolidBrush(Dim(Green, alpha)))
                        cg.FillEllipse(dot, x + size - 5 * s, top + size - 5 * s, 6 * s, 6 * s);
                string id = source.Id;
                AddHit(rect, pt => { selectedMedia = id; Render(); }, "source:" + id);
                x -= gap;
            }
            return x;
        }

        readonly Dictionary<Bitmap, Bitmap> scaledIcons = new Dictionary<Bitmap, Bitmap>();

        Bitmap ScaledIcon(Bitmap icon, int size)
        {
            Bitmap scaled;
            if (scaledIcons.TryGetValue(icon, out scaled) && scaled.Width == size) return scaled;
            scaled = new Bitmap(size, size);
            using (var g = Graphics.FromImage(scaled))
            {
                g.Clear(Color.FromArgb(44, 44, 44));
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(icon, 0, 0, size, size);
            }
            scaledIcons[icon] = scaled;
            return scaled;
        }

        static string Clock(TimeSpan t)
        {
            return t.TotalHours >= 1 ? ((int)t.TotalHours) + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00")
                : ((int)t.TotalMinutes) + ":" + t.Seconds.ToString("00");
        }

        // MARK: Clicks

        readonly List<string> detailHitNames = new List<string>();
        string loggedHits;

        void AddHit(RectangleF rect, Action<PointF> action, string name)
        {
            detailHits.Add(new KeyValuePair<RectangleF, Action<PointF>>(rect, action));
            if (!Program.Debug) return;
            // Logged once per layout, so tests know where each clickable part is.
            detailHitNames.Add(name + "@" + (int)(rect.X + rect.Width / 2) + "," + (int)(rect.Y + rect.Height / 2));
            if (name != "next") return;
            string all = string.Join(" ", detailHitNames.ToArray());
            if (all == loggedHits) return;
            loggedHits = all;
            Program.Log("hits: " + all);
        }

        /// A press in the open detail view. True if it landed on something.
        bool OnDetailPress(Point point)
        {
            Program.Log("detail: press at " + point + ", " + detailHits.Count + " clickable parts");
            for (int i = detailHits.Count - 1; i >= 0; i--)
                if (detailHits[i].Key.Contains(point))
                {
                    detailHits[i].Value(point);
                    StartAnimation();
                    return true;
                }
            return false;
        }

        void BeginSeek(PointF point)
        {
            seekSource = NowPlaying;
            seeking = true;
            Capture = true;
            MoveSeek(point.X);
        }

        void MoveSeek(float x)
        {
            seekFraction = seekBar.Width > 0 ? Math.Max(0, Math.Min(1, (x - seekBar.X) / seekBar.Width)) : 0;
            Render();
        }

        void EndSeek()
        {
            seeking = false;
            Capture = false;
            var now = NowPlaying;
            var original = seekSource;
            seekSource = null;
            if (now != null && original != null && now.Id == original.Id && now.Title == original.Title
                && now.Artist == original.Artist && now.Album == original.Album && now.CanSeek && now.Duration > TimeSpan.Zero)
            {
                var position = TimeSpan.FromSeconds(seekFraction * now.Duration.TotalSeconds);
                Program.Log("media: seek to " + Clock(position));
                if (Program.MediaDemo) { now.Position = position; now.Read = DateTime.UtcNow; }
                else media.Seek(now.Id, position);
                seekShownUntil = Now + 1.5; // until the player reports the new position
            }
        }

        void TogglePlay(MediaSource source)
        {
            if (source == null || !source.CanPlayPause) return;
            Program.Log("media: play/pause " + source.AppId + (source.Playing ? " (was playing)" : " (was paused)"));
            if (Program.MediaDemo) { source.Playing = !source.Playing; Render(); return; }
            media.TogglePlayPause(source.Id);
            source.Playing = !source.Playing; // shown at once; the player's own report follows
            Render();
        }

        // MARK: Demo (--media-demo: made-up sources, for screenshots)

        static List<MediaSource> DemoSources()
        {
            var art = new Bitmap(256, 256);
            using (var g = Graphics.FromImage(art))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var sky = new LinearGradientBrush(new Rectangle(0, 0, 256, 256), Color.FromArgb(58, 28, 113), Color.FromArgb(233, 102, 75), 60f))
                    g.FillRectangle(sky, 0, 0, 256, 256);
                using (var sun = new SolidBrush(Color.FromArgb(255, 204, 92))) g.FillEllipse(sun, 78, 70, 100, 100);
                using (var hills = new SolidBrush(Color.FromArgb(34, 18, 64)))
                    g.FillPolygon(hills, new[] { new Point(0, 256), new Point(0, 180), new Point(70, 150), new Point(140, 190), new Point(210, 140), new Point(256, 165), new Point(256, 256) });
            }
            var music = new MediaSource
            {
                Id = "demo.music", AppId = "demo.music", AppName = "Music",
                Title = "Midnight Drive Through the City Lights", Artist = "Neon Avenue", Album = "Night Shift",
                Art = art, Accent = Color.FromArgb(255, 150, 90), Playing = true,
                Position = TimeSpan.FromSeconds(83), Duration = TimeSpan.FromSeconds(214), Read = DateTime.UtcNow,
                CanPlayPause = true, CanNext = true, CanPrevious = true, CanSeek = true,
            };
            var video = new MediaSource
            {
                Id = "demo.video", AppId = "demo.video", AppName = "Browser", Title = "Coffee shop jazz", Artist = "Lo-fi radio",
                Playing = false, Duration = TimeSpan.FromMinutes(42), Position = TimeSpan.FromMinutes(12), Read = DateTime.UtcNow,
                CanPlayPause = true,
            };
            return new List<MediaSource> { music, video };
        }
    }
}
