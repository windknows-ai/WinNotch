// Now Playing in the notch:
//
//   * Header item ("Media"): cover, title (scrolling when it doesn't fit), previous / play-pause /
//     next, and four level bars that move with what's coming out of the speakers. A click on the
//     cover or title opens the music view; a long press drags the item like any other group.
//   * A live activity when the track changes: the cover scales in, the new title slides up as the
//     old one slides away, and a thin line in the cover's color shows how far the track is.
//   * The music view (MusicView.cs): its own panel, opened from the header item or Ctrl+Alt+M.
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
        string selectedMedia;        // picked in the music view; null follows Windows' current session
        string lastTrackKey, lastTrackPlayer;
        bool mediaPrimed;
        List<MediaSource> demoSources;

        // Title scrolling and level bars.
        string marqueeText;
        double marqueeStart;
        readonly float[] levels = new float[4];

        // Clicks: regions recorded as things draw (the music view, the header's media buttons).
        readonly List<KeyValuePair<RectangleF, Action<PointF>>> detailHits = new List<KeyValuePair<RectangleF, Action<PointF>>>();
        readonly List<KeyValuePair<RectangleF, Action<PointF>>> headerHits = new List<KeyValuePair<RectangleF, Action<PointF>>>();
        MediaSource seekSource;
        bool seeking;
        RectangleF seekBar;
        float seekFraction;
        double seekShownUntil;

        const float MediaTitleW = 118f;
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

        /// What the notch shows: the source picked in the music view, else the one Windows' media
        /// keys control, else whichever is playing, else any with a track.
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
            if (now != null && now.HasTrack)
            {
                string track = now.Title + "\n" + now.Artist;
                // A new track in the same player always counts, whatever its state at this
                // instant (players pass through "changing" or "paused" while they switch, which
                // used to hide the popup). Another player counts once it's actually playing.
                bool samePlayer = now.Id == lastTrackPlayer;
                bool changed = samePlayer ? track != lastTrackKey : now.Playing;
                if (changed && mediaPrimed && LiveOn(LiveKind.Media) && !MusicShowing)
                {
                    Program.Log("media: track changed (" + (samePlayer ? "same player" : "another player") + ")");
                    ShowSongActivity(now);
                }
                if (samePlayer || now.Playing || lastTrackPlayer == null)
                {
                    lastTrackPlayer = now.Id;
                    lastTrackKey = track;
                }
            }
            mediaPrimed = true;
            UpdateLyrics();
            if (seeking) return;
            if (p > 0.5) Render();
        }

        // MARK: Animation

        /// Whether anything Now Playing draws is on screen and moving.
        bool MediaAnimating()
        {
            if (ImmersiveUp) return true;
            var now = NowPlaying;
            bool open = p > 0.9;
            bool headerShows = open && Shows(Item.Media) && (IslandMode || activityMix < 1) && dp < 0.05;
            bool musicShows = MusicShowing && dp > 0.5;
            bool cardShows = detailPage == DetailPage.Charts && dp > 0.5 && Shows(Item.Media);
            bool songShows = open && activity != null && activity.Key == "song" && (activityMix > 0 || islandMix > 0);
            if (!headerShows && !musicShows && !cardShows && !songShows) return false;
            bool playing = now != null && now.Playing;
            bool scrolling = headerShows && marqueeText != null && Measure(marqueeText, fontValue) > MediaTitleW * scale;
            // The Now Playing card without a visualizer only changes once a second (its progress),
            // and the charts redraw that often anyway: no frames needed for it.
            bool moving = headerShows || musicShows || songShows || (cardShows && visualizer != VisualizerStyle.Off);
            return (playing && moving) || scrolling || seeking || volumeDragging || (headerShows && LevelsMoving())
                || VisualizerMoving() || Now < visNameUntil;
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
            if (!needed && spectrum.Running) spectrum.Stop();
            // The visualizer moves with every frame the display shows; the rest is fine at 30 fps.
            bool live = needed && visualizerDrawn && !ImmersiveUp && visualizer != VisualizerStyle.Off;
            if (live != liveFrames)
            {
                liveFrames = live;
                if (live) frameSignal.Set();
            }
            if (live) needed = false;
            int interval = ImmersiveUp ? 16 : 33;
            if (mediaTimer.Interval != interval) mediaTimer.Interval = interval;
            if (needed != mediaTimer.Enabled) mediaTimer.Enabled = needed;
        }

        double lastMediaStep;

        void MediaFrame()
        {
            StepMedia();
            RedrawSoon();
        }

        void StepMedia()
        {
            double dt = Math.Max(0, Math.Min(0.1, Now - lastMediaStep));
            lastMediaStep = Now;
            float quick = 1 - (float)Math.Pow(1 - 0.55, dt * 30), slow = 1 - (float)Math.Pow(1 - 0.18, dt * 30);
            // Level bars follow the output's peak: quick up, slower down.
            var now = NowPlaying;
            bool playing = now != null && now.Playing;
            float peak = playing ? (Program.MediaDemo ? 0.55f + 0.35f * (float)Math.Sin(Now * 7.3) : audio != null ? audio.Peak() : 0) : 0;
            for (int i = 0; i < levels.Length; i++)
            {
                double wobble = 0.55 + 0.45 * Math.Sin(Now * (6.1 + i * 2.3) + i * 1.7);
                float goal = playing ? (float)Math.Min(1, Math.Pow(peak, 0.6) * wobble * 1.25) : 0;
                float k = goal > levels[i] ? quick : slow;
                levels[i] += (goal - levels[i]) * k;
            }
            StepVisualizer(playing, dt);
            PumpImmersive();
        }

        // MARK: Header item

        /// Cover, title, transport buttons and level bars, in fixed widths so nothing around them
        /// shifts. The buttons work with a click; the cover and title open the music view.
        int DrawMediaGroup(int x, int bottom, float alpha, bool draw)
        {
            float s = scale;
            var now = NowPlaying;
            // On a capsule in the cover's color: fuller while it plays, nearly grey when paused.
            bool track = now != null && now.HasTrack;
            var capsule = CapsuleColor(Group.Media, track ? now.Accent : Color.FromArgb(120, 120, 120), track && now.Playing ? 0.22f : track ? 0.12f : 0.06f);
            int pad = (int)Math.Round(CapsulePad * s);
            if (draw) DrawCapsule(x, DrawMediaGroup(x, bottom, alpha, false), bottom, capsule, alpha);
            x += (int)Math.Round(7 * s);
            int cover = (int)Math.Round(18 * s);
            if (draw) DrawCover(now, x, (bottom - cover) / 2f, cover, 5f * s, alpha);
            x += cover + (int)Math.Round(8 * s);

            int slot = (int)Math.Round(MediaTitleW * s);
            string title = now == null || !now.HasTrack ? "Not playing" : now.Title;
            // The current lyric line in place of the title, if chosen (the title between lines).
            string line = lyricsInHeader && now != null && now.Playing ? CurrentLyricText() : null;
            if (line != null) title = line;
            if (draw)
            {
                bool idle = now == null || !now.HasTrack;
                // (A short click on the cover or title opens the music view: see OnRelease. It
                // isn't taken on press, so a long press can still drag the item.)
                DrawScrolling(title, idle ? fontLabel : fontValue, idle ? 150 : 250, alpha, x, slot, bottom, Dim(capsule, alpha));
            }
            else Ink(x + Math.Min(slot, Measure(title, fontValue)));
            x += slot + (int)Math.Round(6 * s);

            // Previous, play-pause, next: small glyphs, each with a generous target.
            int step = (int)Math.Round(22 * s);
            bool hasTrack = now != null && now.HasTrack;
            var kinds = new[] { TransportKind.Previous, now != null && now.Playing ? TransportKind.Pause : TransportKind.Play, TransportKind.Next };
            for (int i = 0; i < 3; i++)
            {
                int center = x + step / 2;
                bool enabled = hasTrack && (i == 0 ? now.CanPrevious : i == 2 ? now.CanNext : now.CanPlayPause);
                if (draw)
                {
                    // Filled shapes like the music view's, a little smaller for skip than play.
                    float size = (i == 1 ? 10.5f : 8.5f) * s;
                    DrawTransport(kinds[i], center, bottom / 2f, size, enabled ? Dim(Color.FromArgb(232, 232, 232), alpha) : Gray(95, alpha));
                    if (enabled)
                    {
                        int which = i;
                        AddHeaderHit(new RectangleF(x, rowOffset, step, bottom), pt =>
                        {
                            var source = NowPlaying;
                            if (source == null) return;
                            if (which == 0) media.Previous(source.Id);
                            else if (which == 2) media.Next(source.Id);
                            else TogglePlay(source);
                        });
                    }
                }
                x += step;
            }
            x += (int)Math.Round(6 * s);

            int barsW = (int)Math.Round(17 * s);
            if (draw) DrawLevels(x, bottom, barsW, (int)Math.Round(14 * s), now != null ? now.Accent : Color.White, alpha, now != null && now.Playing);
            Ink(x + barsW + pad);
            return x + barsW + pad;
        }

        void AddHeaderHit(RectangleF rect, Action<PointF> action)
        {
            headerHits.Add(new KeyValuePair<RectangleF, Action<PointF>>(rect, action));
        }

        /// A press on the open notch's header. True if it landed on a button.
        bool OnHeaderPress(Point point)
        {
            for (int i = headerHits.Count - 1; i >= 0; i--)
                if (headerHits[i].Key.Contains(point))
                {
                    headerHits[i].Value(point);
                    StartAnimation();
                    return true;
                }
            return false;
        }

        /// Text in a fixed slot; if it's too long it scrolls (after a pause at the start), with
        /// soft edges where it's cut off (into the color behind it).
        void DrawScrolling(string text, IntPtr font, int brightness, float alpha, int x, int slot, int bottom, Color background)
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

            // Fade the cut edges into the background (within the capsule's height).
            int fade = (int)Math.Round(14 * s), top = (int)Math.Ceiling(CapsuleInset * s) + 1, height = bottom - 2 * top;
            FadeEdge(x + slot - fade, top + rowOffset, fade, height, background, false);
            if (offset > 0) FadeEdge(x, top + rowOffset, fade, height, background, true);
        }

        void DrawLevels(float x, float bottom, float width, float height, Color color, float alpha, bool playing, float top = 0)
        {
            float s = scale;
            float barW = Math.Max(2, (float)Math.Round(2.6 * s)), gap = (width - 4 * barW) / 3;
            float min = Math.Max(2, (float)Math.Round(2.5 * s));
            cg.Flush(FlushIntention.Sync);
            Native.GdiFlush();
            uint ink = Bgra(Dim(playing ? color : Color.FromArgb(120, 120, 120), alpha));
            for (int i = 0; i < 4; i++)
            {
                float h = min + (height - min) * Math.Max(0, Math.Min(1, levels[i]));
                FillBox(x + i * (barW + gap), rowOffset + top + (bottom - top - h) / 2f, barW, h, barW / 2, ink);
            }
        }

        /// The cover in a rounded square, or a music note when there's none.
        void DrawCover(MediaSource source, float x, float y, float size, float radius, float alpha)
        {
            if (size < 2) return;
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
                        brush.ScaleTransform(size / scaled.Width, size / scaled.Height);
                        cg.FillPath(brush, path);
                    }
                    if (alpha < 1)
                        using (var veil = new SolidBrush(Color.FromArgb((int)(255 * (1 - alpha)), NotchBackground())))
                            cg.FillPath(veil, path);
                }
                else
                {
                    using (var fill = new SolidBrush(Gray(44, alpha))) cg.FillPath(fill, path);
                    PutColored(IconMusic, size > 40 * scale ? mediaIconFont : iconFont, Color.FromArgb(150, 150, 150), alpha,
                        (int)Math.Round(x + size / 2), (int)Math.Round(y + size) - rowOffset, 0, (int)Math.Round(y) - rowOffset);
                }
            }
        }

        readonly Dictionary<string, Bitmap> scaledArts = new Dictionary<string, Bitmap>();
        Bitmap scaledArtsFor;

        /// The cover at a pixel size, cached per size for the current cover.
        Bitmap ScaledArt(Bitmap art, int size)
        {
            if (art != scaledArtsFor)
            {
                foreach (var old in scaledArts.Values) old.Dispose();
                scaledArts.Clear();
                scaledArtsFor = art;
            }
            size = Math.Max(1, size);
            string key = size.ToString();
            Bitmap scaled;
            if (scaledArts.TryGetValue(key, out scaled)) return scaled;
            scaled = new Bitmap(size, size);
            using (var g = Graphics.FromImage(scaled))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(art, 0, 0, size, size);
            }
            if (scaledArts.Count > 6) { foreach (var old in scaledArts.Values) old.Dispose(); scaledArts.Clear(); }
            scaledArts[key] = scaled;
            return scaled;
        }

        // MARK: Song-change activity

        /// The track that was on screen in the last song popup, so a quick skip can animate from it.
        string songShownTitle, songShownArtist;
        Bitmap songShownArt;

        void ShowSongActivity(MediaSource source)
        {
            float s = scale;
            // If a song popup is already up (skipping quickly), the old track slides away.
            bool replacing = activity != null && activity.Key == "song" && ActivityVisible;
            string fromTitle = replacing ? songShownTitle : null, fromArtist = songShownArtist;
            Bitmap fromArt = songShownArt;
            string id = source.Id, title = source.Title, artist = source.Artist;
            songShownTitle = title;
            songShownArtist = artist;
            songShownArt = source.Art;

            // Room for the title and the artist, up to a point (the rest is the cover, the bars and the ends).
            float words = (Measure(title, fontValue) + (artist.Length > 0 ? Measure(artist, fontLabel) : 0)) / s;
            var popup = new Activity { Key = "song", Priority = 1, Duration = 3.4, Realtime = true, AnimateFor = 0.7, Width = Math.Max(300, Math.Min(480, words + 136)) };
            popup.Draw = (l, r, b, a) =>
            {
                // The live session if it's still the same track (its cover may arrive late).
                var live = NowPlaying;
                var shown = live != null && live.Id == id && live.Title == title ? live : source;
                if (shown.Art != null) songShownArt = shown.Art;
                DrawSongPopup(shown, fromTitle, fromArtist, fromArt, Now - popup.Started, l, r, b, a);
            };
            ShowActivity(popup);
        }

        static float EaseOut(double t) { t = Math.Max(0, Math.Min(1, t)); return (float)(1 - Math.Pow(1 - t, 3)); }
        /// Ease-out with a little overshoot, for the cover's pop.
        static float EaseBack(double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            double c = 1.6, u = t - 1;
            return (float)(1 + (c + 1) * u * u * u + c * u * u);
        }

        void DrawSongPopup(MediaSource now, string fromTitle, string fromArtist, Bitmap fromArt, double t, int l, int r, int b, float a)
        {
            float s = scale;
            int coverSize = (int)Math.Round(24 * s);
            float coverX = l + 2 * s, coverY = (b - coverSize) / 2f;

            // Cover: pops in from 60% with a slight overshoot.
            float pop = EaseBack(t / 0.42);
            float size = coverSize * (0.6f + 0.4f * pop);
            DrawCover(now, coverX + (coverSize - size) / 2, coverY + (coverSize - size) / 2, size, 6 * s * size / coverSize, a * Math.Min(1, (float)(t / 0.15)));

            int textX = l + coverSize + (int)Math.Round(12 * s);
            int barsW = (int)Math.Round(17 * s);
            int barsX = r - barsW - (int)Math.Round(4 * s);
            int whole = barsX - (int)Math.Round(12 * s) - textX;
            // A long title leaves some of it to the artist: who it is matters as much.
            int room = now.Artist.Length == 0 ? whole : whole - (int)Math.Round(8 * s) - Math.Min(Measure(now.Artist, fontLabel), whole * 2 / 5);

            // Text: the new track rises into place (title first, then the artist); a previous one
            // rises out above it.
            cg.Flush(FlushIntention.Sync);
            Native.IntersectClipRect(contentDc, textX, rowOffset, barsX - (int)Math.Round(6 * s), b + rowOffset);
            float rise = 9 * s;
            if (fromTitle != null && t < 0.3)
            {
                float out1 = EaseOut(t / 0.28);
                DrawSongLine(fromTitle, fromArtist, textX, room, b, (int)Math.Round(-rise * out1), a * (1 - out1));
            }
            float in1 = EaseOut((t - 0.06) / 0.38);
            DrawSongLine(now.Title, null, textX, room, b, (int)Math.Round(rise * (1 - in1)), a * in1);
            Native.SelectClipRgn(contentDc, IntPtr.Zero);
            float in2 = EaseOut((t - 0.16) / 0.38);
            int titleEnd = textX + Math.Min(room, Measure(Fit(now.Title, fontValue, room), fontValue));
            int artistRoom = barsX - (int)Math.Round(12 * s) - titleEnd - (int)Math.Round(8 * s);
            if (now.Artist.Length > 0 && artistRoom > Measure("…", fontLabel) * 3)
            {
                cg.Flush(FlushIntention.Sync);
                Native.IntersectClipRect(contentDc, textX, rowOffset, barsX - (int)Math.Round(6 * s), b + rowOffset);
                PutText(Fit(now.Artist, fontLabel, artistRoom), fontLabel, 165, a * in2, titleEnd + (int)Math.Round(8 * s), b + (int)Math.Round(rise * (1 - in2)), -1, true, (int)Math.Round(rise * (1 - in2)));
                Native.SelectClipRgn(contentDc, IntPtr.Zero);
            }

            // Level bars, and a thin progress line along the bottom in the cover's color.
            DrawLevels(barsX, b, barsW, (int)Math.Round(14 * s), now.Accent, a * EaseOut((t - 0.2) / 0.3), now.Playing);
            if (now.Duration > TimeSpan.Zero)
            {
                float fraction = (float)Math.Max(0, Math.Min(1, now.PositionNow.TotalSeconds / now.Duration.TotalSeconds));
                float lineY = b - 2.2f * s, lineW = (r - textX) * EaseOut((t - 0.25) / 0.4);
                using (var track = new SolidBrush(Gray(38, a))) cg.FillRectangle(track, textX, lineY, lineW, 1.4f * s);
                using (var fill = new SolidBrush(Dim(now.Accent, a))) cg.FillRectangle(fill, textX, lineY, lineW * fraction, 1.4f * s);
            }
        }

        void DrawSongLine(string title, string artist, int x, int room, int bottom, int dy, float alpha)
        {
            if (alpha <= 0.01f) return;
            PutText(Fit(title, fontValue, room), fontValue, 255, alpha, x, bottom + dy, -1, true, dy);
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

        static string Clock(TimeSpan t)
        {
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            return t.TotalHours >= 1 ? ((int)t.TotalHours) + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00")
                : ((int)t.TotalMinutes) + ":" + t.Seconds.ToString("00");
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
            var art2 = new Bitmap(256, 256);
            using (var g = Graphics.FromImage(art2))
            {
                using (var bg = new LinearGradientBrush(new Rectangle(0, 0, 256, 256), Color.FromArgb(20, 70, 80), Color.FromArgb(120, 200, 170), 120f))
                    g.FillRectangle(bg, 0, 0, 256, 256);
                using (var cup = new SolidBrush(Color.FromArgb(240, 230, 210))) g.FillRectangle(cup, 86, 110, 84, 70);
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
                Art = art2, Accent = Color.FromArgb(110, 210, 180),
                Playing = false, Duration = TimeSpan.FromMinutes(42), Position = TimeSpan.FromMinutes(12), Read = DateTime.UtcNow,
                CanPlayPause = true,
            };
            return new List<MediaSource> { music, video };
        }
    }
}
