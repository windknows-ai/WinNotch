// The music view: Now Playing on a page of its own below the header, opened with a click on the
// header's Media item (closes again when the pointer leaves, like the charts) or with the music
// shortcut (stays until pressed again).
//
// With the charts open, Now Playing is one of the cards: a small cover, the title, a strip of the
// visualizer and the controls. A click on it grows it over the whole row of charts into the full
// music view (a button in its corner shrinks it back).
//
// Laid out after Bubble's player: a large cover with the app's icon on it; title, artist and
// album; a thin progress bar with elapsed and remaining time; large solid transport controls;
// a volume bar; and, when several apps have media, a column of their covers to switch between.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace WinNotch
{
    enum DetailPage { Charts, Music, Shelf, Timer, Mixer, Agents }

    sealed partial class NotchWindow
    {
        const float MusicH = 160f, MusicW = 600f, MusicVisW = 820f;
        const float ExpandedH = 172f; // the charts' height with the music card grown over them

        DetailPage detailPage = DetailPage.Charts;
        DetailPage? pendingPage;
        bool pendingPin;
        /// Opened by the shortcut: stays until it's pressed again.
        bool musicPinned;
        bool volumeDragging, musicTestShown;
        RectangleF volumeBar;
        float volumeFraction;
        /// The music card grown over the charts, and how far along that is (0..1).
        bool musicExpanded;
        float expandMix;
        double visNameUntil;

        bool musicOpen { get { return detailPage == DetailPage.Music && dTarget > 0.5; } }
        /// The full music view is open: its own page, or the card grown over the charts.
        bool MusicFull { get { return musicOpen || (detailPage == DetailPage.Charts && musicExpanded && dTarget > 0.5); } }
        bool MusicShowing
        {
            get
            {
                bool open = dTarget > 0.5 || dp > 0.05;
                return open && (detailPage == DetailPage.Music || (musicExpanded && expandMix > 0.5f));
            }
        }
        float DetailHeight
        {
            get
            {
                return detailPage == DetailPage.Music ? MusicH : detailPage == DetailPage.Shelf ? ShelfH
                    : detailPage == DetailPage.Timer ? TimerHeight
                    : detailPage == DetailPage.Mixer ? Math.Max(mixerHeight, 2 * MixerRowH)
                    : detailPage == DetailPage.Agents ? Math.Max(agentsHeight, AgentRowH + 14)
                    : Lerp(DetailH, ExpandedH, EaseInOut(expandMix));
            }
        }
        float MusicWidth { get { return visualizer != VisualizerStyle.Off ? MusicVisW : MusicW; } }
        /// Whether the open detail stays when the pointer leaves.
        bool KeepDetail
        {
            get
            {
                if (detailPage == DetailPage.Shelf) return shelfPinned || fileDragOver;
                if (PageHeld) return true; // pinned from the header
                // Opened from the menu, it waits for the pointer; once the pointer has been on
                // it, it closes when the pointer leaves, like the charts.
                if (detailPage == DetailPage.Timer) return timerPinned && !timerVisited;
                if (detailPage == DetailPage.Mixer) return (mixerPinned && !mixerVisited) || mixerDragging >= 0;
                if (detailPage == DetailPage.Agents) return agentsPinned && !agentsVisited;
                if (ImmersiveUp) return detailPage == DetailPage.Music && musicPinned; // folded under the full screen view
                if (mode == NotchMode.AlwaysMusic) return true;
                return detailPage == DetailPage.Music ? musicPinned
                    : mode == NotchMode.AlwaysDetail || (musicExpanded && musicPinned);
            }
        }

        static float EaseInOut(float t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return t < 0.5f ? 4 * t * t * t : 1 - (float)Math.Pow(-2 * t + 2, 3) / 2;
        }

        /// pinned: from the shortcut (stays); otherwise from a click (closes when left).
        void OpenMusic(bool pinned)
        {
            if (musicOpen) { musicPinned |= pinned; return; }
            // The charts are open with a Now Playing card: grow it over them.
            if (detailPage == DetailPage.Charts && dTarget > 0.5 && !pendingPage.HasValue && CardGroups().Contains(Group.Media))
            {
                musicPinned |= pinned;
                ExpandMusic();
                return;
            }
            if (dTarget > 0.5 || dp > 0.05)
            {
                // The charts are open: fold them away first, then open the music view.
                pendingPage = DetailPage.Music;
                pendingPin = pinned;
                SetDetail(false);
                return;
            }
            detailPage = DetailPage.Music;
            musicPinned = pinned;
            UpdateTargetWidth();
            SetDetail(true);
            Evaluate();
            Program.Log("music: open" + (pinned ? " (pinned)" : ""));
        }

        void CloseMusic()
        {
            if (detailPage == DetailPage.Charts && musicExpanded)
            {
                CollapseMusic();
                return;
            }
            musicPinned = false;
            if (musicOpen) SetDetail(false);
            Evaluate();
            Program.Log("music: closed");
        }

        /// The second shortcut.
        void ToggleMusic()
        {
            // In Always open with music, the music key closes it by going back to your default mode.
            if (mode == NotchMode.AlwaysMusic)
            {
                SetMode(defaultMode, true);
                Evaluate();
                return;
            }
            if (MusicFull) CloseMusic();
            else OpenMusic(true);
        }

        /// From Frame: once the detail has folded away, switch pages (and open the next one).
        void SettlePages()
        {
            if (dTarget > 0.5 || dp > 0.02) return;
            // Folded away: the next time the charts open, they open as charts.
            if (musicExpanded || expandMix > 0)
            {
                musicExpanded = false;
                expandMix = 0;
                if (detailPage == DetailPage.Charts) musicPinned = false;
            }
            pageHeld = false; // folded away: whatever comes next opens unpinned
            if (pendingPage.HasValue)
            {
                detailPage = pendingPage.Value;
                if (detailPage == DetailPage.Shelf) shelfPinned = pendingPin;
                else if (detailPage == DetailPage.Timer) timerPinned = pendingPin;
                else if (detailPage == DetailPage.Mixer) { mixerPinned = pendingPin; hovering = true; StartMixerTick(); }
                else if (detailPage == DetailPage.Agents) { agentsPinned = pendingPin; hovering = true; }
                else musicPinned = pendingPin;
                pendingPage = null;
                UpdateTargetWidth();
                SetDetail(true);
            }
            else if (detailPage != DetailPage.Charts)
            {
                detailPage = DetailPage.Charts;
                musicPinned = shelfPinned = timerPinned = mixerPinned = agentsPinned = false;
                UpdateTargetWidth();
            }
        }

        void ExpandMusic()
        {
            if (musicExpanded) return;
            musicExpanded = true;
            cardPressing = cardDragging = false;
            Program.Log("music: expanded over the charts" + (musicPinned ? " (pinned)" : ""));
            StartAnimation();
        }

        void CollapseMusic()
        {
            if (!musicExpanded) return;
            musicExpanded = false;
            musicPinned = false;
            Program.Log("music: back to the charts");
            StartAnimation();
        }

        /// From Frame: grows or shrinks the music card (0.4 s). True when settled.
        bool StepExpand(double dt)
        {
            float goal = musicExpanded ? 1 : 0;
            float step = (float)(dt / 0.4);
            expandMix = goal > expandMix ? Math.Min(goal, expandMix + step) : Math.Max(goal, expandMix - step);
            return expandMix == goal;
        }

        // MARK: Drawing

        /// Where the music page's panel is: inside the notch's straight sides.
        RectangleF MusicArea(float x0, float w, float h, float rt)
        {
            float s = scale;
            return RectangleF.FromLTRB(x0 + rt + 16 * s, NotchH * s + 6 * s, x0 + w - rt - 16 * s, h - 16 * s);
        }

        /// The full music view in a rectangle: cover, text and controls, the visualizer to their
        /// right when there's room, and the other players' covers at the far right. `expanded`:
        /// grown over the charts (it gets a button back to them). Drawn in two parts, the still one
        /// kept in a layer (see Layers.cs).
        void DrawMusicPanel(RectangleF area, float alpha, bool expanded)
        {
            bool still = pass != Pass.Moving, moving = pass != Pass.Still;
            float s = scale;
            var now = NowPlaying;
            float top = area.Top, bottom = area.Bottom, left = area.Left, right = area.Right;
            float panel = bottom - top;
            if (panel < 40 * s || right - left < 200 * s) return;

            // Cover, with the player's icon in its corner, glowing softly in its own color.
            float cover = panel;
            if (still && now != null && now.Art != null) DrawGlow(new RectangleF(left, top, cover, cover), 12 * s, now.Accent, alpha);
            if (still) DrawCover(now, left, top, cover, 12 * s, alpha);
            if (still && now != null)
            {
                string appId = now.AppId;
                AddHit(new RectangleF(left, top, cover, cover), pt => MediaWatcher.Activate(appId), "cover");
            }
            if (still && now != null && now.AppIcon != null)
            {
                float badge = 22 * s, bx = left + cover - badge - 5 * s, by = top + cover - badge - 5 * s;
                using (var path = RoundRect(new RectangleF(bx, by, badge, badge), 6 * s))
                {
                    using (var brush = new TextureBrush(ScaledIcon(now.AppIcon, (int)Math.Round(badge))))
                    {
                        brush.TranslateTransform(bx, by);
                        cg.FillPath(brush, path);
                    }
                    using (var ring = new Pen(Color.FromArgb((int)(140 * alpha), 0, 0, 0), 1.4f * s)) cg.DrawPath(ring, path);
                }
            }

            // Back to the charts: a small round button with a grid, in the top right corner.
            float column = right, columnTop = top;
            if (expanded)
            {
                float b = 26 * s, bx = right - b, by = top;
                if (still) using (var fill = new SolidBrush(Gray(44, alpha))) cg.FillEllipse(fill, bx, by, b, b);
                if (still) using (var ink = new SolidBrush(Gray(215, alpha)))
                {
                    float q = 4.6f * s, g = 2.2f * s, ox = bx + b / 2 - q - g / 2, oy = by + b / 2 - q - g / 2;
                    for (int i = 0; i < 4; i++)
                        using (var sq = RoundRect(new RectangleF(ox + (i % 2) * (q + g), oy + (i / 2) * (q + g), q, q), 1.2f * s))
                            cg.FillPath(ink, sq);
                }
                AddHit(new RectangleF(bx - 4 * s, by - 4 * s, b + 8 * s, b + 8 * s), pt => CollapseMusic(), "charts");
                column = right - b - 14 * s;
                columnTop = top + b + 8 * s;
            }

            // Other players: a column of their covers at the right.
            var sources = MediaSources;
            if (sources.Count > 1)
            {
                float chip = 30 * s, gap = 7 * s;
                float cx0 = expanded ? right - (26 * s + chip) / 2 : right - chip;
                if (!expanded) column = right - chip - 14 * s;
                float cy = columnTop;
                int most = (int)((bottom - columnTop + gap) / (chip + gap));
                for (int i = 0; still && i < Math.Min(most, sources.Count); i++)
                {
                    var source = sources[i];
                    bool shown = now != null && source.Id == now.Id;
                    float cx = cx0;
                    DrawCover(source, cx, cy, chip, 7 * s, alpha * (shown ? 1 : 0.75f));
                    if (shown)
                        using (var ring = new Pen(Dim(Color.White, alpha), 1.6f * s))
                        using (var path = RoundRect(new RectangleF(cx - 2.5f * s, cy - 2.5f * s, chip + 5 * s, chip + 5 * s), 9 * s))
                            cg.DrawPath(ring, path);
                    if (source.Playing)
                        using (var dot = new SolidBrush(Dim(Green, alpha)))
                            cg.FillEllipse(dot, cx + chip - 5 * s, cy + chip - 5 * s, 7 * s, 7 * s);
                    string id = source.Id;
                    AddHit(new RectangleF(cx, cy, chip, chip), pt => { selectedMedia = id; Render(); }, "source:" + id);
                    cy += chip + gap;
                }
            }

            int x = (int)Math.Round(left + cover + 20 * s), end = (int)Math.Round(column);
            int room = end - x;

            // The visualizer (and the lyrics over it) take the room right of the text, when
            // there's enough of it.
            const float TextW = 330f, VisGap = 28f;
            float visW = room - (TextW + VisGap) * s;
            bool withLyrics = ShownLyrics != null;
            if ((visualizer != VisualizerStyle.Off || withLyrics) && visW >= 140 * s)
            {
                var vis = new RectangleF(x + (TextW + VisGap) * s, top + 8 * s, visW, panel - 16 * s);
                if (withLyrics)
                {
                    // One line of lyrics along the bottom, level with the volume; the visualizer above.
                    float lineH = 24 * s, lineY = bottom - 4 * s - lineH / 2;
                    if (moving) DrawLyrics(new RectangleF(vis.X, lineY, vis.Width, lineH), alpha);
                    vis = RectangleF.FromLTRB(vis.Left, vis.Top, vis.Right, lineY - 8 * s);
                }
                long began = System.Diagnostics.Stopwatch.GetTimestamp();
                if (moving) DrawVisualizer(vis, now != null ? now.Accent : Color.White, alpha, now != null && now.Playing);
                Took("(visualizer)", began);
                // Full screen: a small round button in the visualizer's top right corner.
                float fb = 22 * s, fx = vis.Right - fb, fy = vis.Y - 6 * s;
                if (moving && Now < visNameUntil)
                {
                    // The style's name, for a moment after a click changed it.
                    float fade = (float)Math.Min(1, (visNameUntil - Now) / 0.4);
                    PutText(VisualizerName(visualizer), fontSmall, 200, alpha * fade, (int)Math.Round(fx - 8 * s),
                        (int)Math.Round(vis.Y + 2 * s), 1, true, (int)Math.Round(vis.Y - 14 * s));
                }
                AddHit(vis, pt => { CycleVisualizer(); visNameUntil = Now + 1.4; }, "visualizer");
                if (moving)
                {
                    cg.Flush(FlushIntention.Sync);
                    Native.GdiFlush();
                    FillBox(fx, fy, fb, fb, fb / 2, Bgra(Gray(36, alpha)));
                    // Four corners (as DrawCorners draws them), each two short strokes.
                    float t = 1.4f * s, reach = 5 * s, arm = reach * 0.5f + t;
                    uint ink = Bgra(Gray(215, alpha));
                    for (int i = 0; i < 4; i++)
                    {
                        bool atRight = i % 2 == 1, low = i > 1;
                        float cornerX = fx + fb / 2 + (atRight ? reach : -reach), cornerY = fy + fb / 2 + (low ? reach : -reach);
                        FillBox(atRight ? cornerX + t / 2 - arm : cornerX - t / 2, cornerY - t / 2, arm, t, t / 2, ink);
                        FillBox(cornerX - t / 2, low ? cornerY + t / 2 - arm : cornerY - t / 2, t, arm, t / 2, ink);
                    }
                }
                AddHit(new RectangleF(fx - 4 * s, fy - 4 * s, fb + 8 * s, fb + 8 * s), pt => OpenImmersive(), "immersive");
                end = x + (int)Math.Round(TextW * s);
                room = end - x;
            }

            if (now == null || !now.HasTrack)
            {
                if (!still) return;
                PutText(now == null ? "Nothing playing" : now.AppName, fontTitle, 170, alpha, x, (int)Math.Round(top + 30 * s), -1, true, (int)Math.Round(top));
                PutText("Play something in any app and it shows up here.", fontLabel, 150, alpha, x, (int)Math.Round(top + 52 * s), -1, true, (int)Math.Round(top + 30 * s));
                return;
            }

            // Title, artist, album.
            int y = (int)Math.Round(top - 2 * s);
            if (still) PutText(Fit(now.Title, fontTitle, room), fontTitle, 255, alpha, x, y + (int)Math.Round(24 * s), -1, true, y);
            y += (int)Math.Round(24 * s);
            if (still) PutText(Fit(now.Artist, fontBody, room), fontBody, 205, alpha, x, y + (int)Math.Round(19 * s), -1, true, y);
            y += (int)Math.Round(19 * s);
            if (still && now.Album.Length > 0 && now.Album != now.Title)
                PutText(Fit(now.Album, fontLabel, room), fontLabel, 158, alpha, x, y + (int)Math.Round(16 * s), -1, true, y);

            // Progress: a thin bar, elapsed below left, remaining below right.
            float barY = top + 72 * s, barH = Math.Max(3, (float)Math.Round(4 * s));
            var duration = now.Duration;
            bool timed = duration > TimeSpan.Zero;
            float fraction = timed ? (float)(now.PositionNow.TotalSeconds / duration.TotalSeconds) : 0;
            if (seeking || Now < seekShownUntil) fraction = seekFraction;
            fraction = Math.Max(0, Math.Min(1, fraction));
            if (still)
                using (var track = new SolidBrush(Gray(55, alpha)))
                using (var path = RoundRect(new RectangleF(x, barY, room, barH), barH / 2)) cg.FillPath(track, path);
            if (moving && timed && fraction > 0)
            {
                cg.Flush(FlushIntention.Sync);
                Native.GdiFlush();
                FillBox(x, barY, Math.Max(barH, room * fraction), barH, barH / 2, Bgra(Dim(Color.FromArgb(235, 235, 235), alpha)));
            }
            if (moving && timed)
            {
                int timesTop = (int)Math.Round(barY + barH + 4 * s), timesBottom = timesTop + (int)Math.Round(15 * s);
                var position = TimeSpan.FromSeconds(fraction * duration.TotalSeconds);
                PutText(Clock(position), fontSmall, 158, alpha, x, timesBottom, -1, true, timesTop);
                PutText("-" + Clock(duration - position), fontSmall, 158, alpha, end, timesBottom, 1, true, timesTop);
            }
            // Draggable whenever there's a length: some players (QQ Music) say they can't seek and
            // then do. One that really can't just keeps playing where it was.
            if (timed)
            {
                seekBar = new RectangleF(x, barY, room, barH);
                AddHit(new RectangleF(x - 6 * s, barY - 8 * s, room + 12 * s, barH + 16 * s), BeginSeek, "seek");
            }

            if (!still) return;
            // Transport: large solid shapes, centered under the text.
            float controlsY = top + 112 * s, center = x + room / 2f;
            Transport(TransportKind.Previous, center - 58 * s, controlsY, 15 * s, now.CanPrevious, alpha, () => media.Previous(now.Id));
            Transport(now.Playing ? TransportKind.Pause : TransportKind.Play, center, controlsY, 19 * s, now.CanPlayPause, alpha, () => TogglePlay(NowPlaying));
            Transport(TransportKind.Next, center + 58 * s, controlsY, 15 * s, now.CanNext, alpha, () => media.Next(now.Id));

            // Volume, along the bottom.
            float volY = bottom - 4 * s;
            float level = volumeDragging ? volumeFraction : audio != null ? audio.Volume : 0;
            bool muted = audio != null && audio.OutputMuted;
            PutColored(muted ? IconMute : VolumeIcon(level), iconFont, Color.FromArgb(160, 160, 160), alpha, x + (int)Math.Round(8 * s), (int)Math.Round(volY + 8 * s), 0, (int)Math.Round(volY - 8 * s));
            float vx = x + 24 * s, vw = Math.Min(150 * s, room - 24 * s), vh = Math.Max(3, (float)Math.Round(4 * s));
            using (var track = new SolidBrush(Gray(55, alpha)))
            using (var path = RoundRect(new RectangleF(vx, volY - vh / 2, vw, vh), vh / 2)) cg.FillPath(track, path);
            if (level > 0.005f && !muted)
                using (var fill = new SolidBrush(Dim(Color.FromArgb(200, 200, 200), alpha)))
                using (var path = RoundRect(new RectangleF(vx, volY - vh / 2, Math.Max(vh, vw * level), vh), vh / 2)) cg.FillPath(fill, path);
            volumeBar = new RectangleF(vx, volY - vh / 2, vw, vh);
            AddHit(new RectangleF(x - 4 * s, volY - 12 * s, 24 * s, 24 * s), pt => OpenMixer(true), "speaker"); // the mixer
            if (audio != null) AddHit(new RectangleF(vx - 6 * s, volY - 10 * s, vw + 12 * s, 20 * s), BeginVolume, "volume");

            // Lyrics on or off, at the row's right end: lit on a soft disc when on, dim when off.
            float lb = 26 * s, lx = end - lb, ly = volY - lb / 2;
            if (lx > vx + vw + 12 * s)
            {
                if (lyricsOn)
                    using (var disc = new SolidBrush(Gray(44, alpha))) cg.FillEllipse(disc, lx, ly, lb, lb);
                PutColored(IconLyrics, iconFont, lyricsOn ? Color.FromArgb(240, 240, 240) : Color.FromArgb(145, 145, 145), alpha,
                    (int)Math.Round(lx + lb / 2), (int)Math.Round(ly + lb / 2 + 8 * s), 0, (int)Math.Round(ly + lb / 2 - 8 * s));
                AddHit(new RectangleF(lx - 4 * s, ly - 4 * s, lb + 8 * s, lb + 8 * s), pt => SetLyrics(!lyricsOn), "lyrics");
            }
        }

        const string IconLyrics = ""; // lines of text with a note: the same in Fluent and MDL2

        /// The Now Playing card among the charts: a small cover with the title and artist, a strip
        /// of the visualizer (or the progress, with it off) and the controls. A click on it (not on
        /// a button) grows it into the full music view; see OnCardRelease.
        void DrawMediaCard(RectangleF r, float alpha)
        {
            bool still = pass != Pass.Moving, moving = pass != Pass.Still;
            float s = scale, pad = CardPad * s;
            var now = NowPlaying;
            float cover = 34 * s, cx = r.X + pad, cy = r.Y + pad;
            if (still) DrawCover(now, cx, cy, cover, 7 * s, alpha);
            // Grow button in the top right corner: one short diagonal stroke.
            float gs = 9 * s, gx = r.Right - pad - gs - 2 * s, gy = cy + 3 * s;
            if (still)
                using (var pen = new Pen(Gray(150, alpha), Math.Max(1.4f, 1.6f * s)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    cg.DrawLine(pen, gx, gy + gs, gx + gs, gy);
            AddHit(new RectangleF(gx - 8 * s, gy - 8 * s, gs + 16 * s, gs + 16 * s), pt => ExpandMusic(), "grow");

            int x = (int)Math.Round(cx + cover + 9 * s), right = (int)Math.Round(gx - 8 * s);
            int room = right - x;
            bool hasTrack = now != null && now.HasTrack;
            int titleTop = (int)Math.Round(cy - 2 * s), titleBottom = titleTop + (int)Math.Round(19 * s);
            int lineBottom = titleBottom + (int)Math.Round(16 * s);
            if (!still) { }
            else if (!hasTrack)
            {
                PutText(Fit(now == null ? "Nothing playing" : now.AppName, fontBody, room), fontBody, 170, alpha, x, titleBottom, -1, true, titleTop);
                PutText(Fit("Click for the music view", fontLabel, room), fontLabel, 150, alpha, x, lineBottom, -1, true, titleBottom);
            }
            else
            {
                // The second line: the current lyric while there's one, else the artist.
                string line = now.Playing ? CurrentLyricText() : null;
                PutText(Fit(now.Title, fontBody, room), fontBody, 250, alpha, x, titleBottom, -1, true, titleTop);
                PutText(Fit(line ?? now.Artist, fontLabel, room), fontLabel, line != null ? 200 : 150, alpha, x, lineBottom, -1, true, titleBottom);
            }

            // The controls along the bottom, the visualizer between them and the title.
            float controlsY = r.Bottom - pad - 9 * s;
            float stripTop = cy + cover + 6 * s, stripBottom = controlsY - 14 * s;
            var strip = new RectangleF(cx, stripTop, r.Right - pad - cx, stripBottom - stripTop);
            if (!moving) { }
            else if (visualizer != VisualizerStyle.Off && strip.Height >= 8 * s)
                DrawVisualizer(strip, now != null ? now.Accent : Color.White, alpha, now != null && now.Playing);
            else if (hasTrack && now.Duration > TimeSpan.Zero)
            {
                float fraction = Math.Max(0, Math.Min(1, (float)(now.PositionNow.TotalSeconds / now.Duration.TotalSeconds)));
                float bh = Math.Max(2, (float)Math.Round(3 * s)), by = strip.Y + strip.Height / 2 - bh / 2;
                using (var track = new SolidBrush(Gray(55, alpha)))
                using (var path = RoundRect(new RectangleF(strip.X, by, strip.Width, bh), bh / 2)) cg.FillPath(track, path);
                using (var fill = new SolidBrush(Dim(Color.FromArgb(225, 225, 225), alpha)))
                using (var path = RoundRect(new RectangleF(strip.X, by, Math.Max(bh, strip.Width * fraction), bh), bh / 2)) cg.FillPath(fill, path);
            }
            if (!hasTrack || !still) return;
            float center = r.X + r.Width / 2, spacing = Math.Min(40 * s, (r.Width - 2 * pad) / 3.2f);
            Transport(TransportKind.Previous, center - spacing, controlsY, 10 * s, now.CanPrevious, alpha, () => media.Previous(now.Id), 16);
            Transport(now.Playing ? TransportKind.Pause : TransportKind.Play, center, controlsY, 13 * s, now.CanPlayPause, alpha, () => TogglePlay(NowPlaying), 16);
            Transport(TransportKind.Next, center + spacing, controlsY, 10 * s, now.CanNext, alpha, () => media.Next(now.Id), 16);
        }

        /// The charts while the music card grows over them (or shrinks back): the other cards
        /// fade, the card's rectangle grows to the whole row, and its small layout gives way to
        /// the full one, which is laid out at its final size and revealed by the growing card.
        void DrawExpanding(List<Group> cards, float left, float top, float right, float bottom, float cardW, float gap, float alpha)
        {
            float s = scale, e = EaseInOut(expandMix);
            float radius = (DetailBottom - CardInset) * s;
            var from = RectangleF.Empty;
            float others = alpha * Clamp01(1 - e * 1.8f);
            for (int i = 0; i < cards.Count; i++)
            {
                var rect = new RectangleF(left + i * (cardW + gap), top, cardW, bottom - top);
                if (cards[i] == Group.Media) from = rect;
                else if (others > 0.01f) DrawCard(cards[i], rect, others);
            }
            var full = RectangleF.FromLTRB(left, top, right, (NotchH + ExpandedH - CardInset) * s);
            var card = RectangleF.FromLTRB(Lerp(from.Left, full.Left, e), top, Lerp(from.Right, full.Right, e), bottom);
            FillCard(card, radius, alpha);

            // The contents, clipped to the growing card.
            cg.Flush(FlushIntention.Sync);
            cg.SetClip(card);
            pixelClip = Rectangle.Round(card);
            Native.IntersectClipRect(contentDc, (int)Math.Floor(card.Left), (int)Math.Floor(card.Top), (int)Math.Ceiling(card.Right), (int)Math.Ceiling(card.Bottom));
            float small = alpha * Clamp01(1 - e * 2.2f), large = alpha * Clamp01((e - 0.45f) / 0.55f);
            if (small > 0.01f) DrawMediaCard(from, small);
            if (large > 0.01f) DrawMusicPanel(RectangleF.Inflate(full, -12 * s, -12 * s), large, true);
            cg.Flush(FlushIntention.Sync);
            cg.ResetClip();
            pixelClip = Rectangle.Empty;
            Native.SelectClipRgn(contentDc, IntPtr.Zero);
        }

        /// A soft halo of color around a rectangle: faint layers, each a little larger, so it
        /// builds up near the edge and fades out away from it.
        void DrawGlow(RectangleF r, float radius, Color color, float alpha)
        {
            float s = scale;
            const int layers = 14;
            using (var brush = new SolidBrush(Color.Black))
                for (int i = layers; i >= 1; i--)
                {
                    float grow = i * 1.5f * s;
                    brush.Color = Color.FromArgb((int)(4.5f * alpha), color);
                    using (var path = RoundRect(RectangleF.Inflate(r, grow, grow), radius + grow)) cg.FillPath(brush, path);
                }
        }

        enum TransportKind { Previous, Play, Pause, Next }

        /// Previous, play, pause and next as filled shapes (crisper than glyphs at this size).
        void Transport(TransportKind kind, float cx, float cy, float size, bool enabled, float alpha, Action action, float reach = 22)
        {
            float s = scale;
            DrawTransport(kind, cx, cy, size, enabled ? Dim(Color.FromArgb(245, 245, 245), alpha) : Gray(80, alpha));
            if (enabled)
            {
                float target = reach * s;
                AddHit(new RectangleF(cx - target, cy - target, 2 * target, 2 * target), pt => action(),
                    kind == TransportKind.Previous ? "previous" : kind == TransportKind.Next ? "next" : "playpause");
            }
        }

        /// Just the shape (the header's small controls use it too, so both match).
        void DrawTransport(TransportKind kind, float cx, float cy, float size, Color color)
        {
            float s = scale;
            using (var brush = new SolidBrush(color))
            {
                float h = size, half = h / 2;
                switch (kind)
                {
                    case TransportKind.Play:
                        FillTriangle(brush, cx - h * 0.38f, cy, h, true);
                        break;
                    case TransportKind.Pause:
                    {
                        float bw = h * 0.3f, gap = h * 0.24f;
                        using (var left = RoundRect(new RectangleF(cx - gap / 2 - bw, cy - half, bw, h), 1.6f * s)) cg.FillPath(brush, left);
                        using (var right = RoundRect(new RectangleF(cx + gap / 2, cy - half, bw, h), 1.6f * s)) cg.FillPath(brush, right);
                        break;
                    }
                    case TransportKind.Next:
                        FillTriangle(brush, cx - h * 0.78f, cy, h, true);
                        FillTriangle(brush, cx - h * 0.02f, cy, h, true);
                        break;
                    default:
                        FillTriangle(brush, cx + h * 0.78f, cy, h, false);
                        FillTriangle(brush, cx + h * 0.02f, cy, h, false);
                        break;
                }
            }
        }

        /// A triangle of height h with its flat side at x (pointing right), or its tip at x
        /// (pointing left), slightly rounded.
        void FillTriangle(Brush brush, float x, float cy, float h, bool right)
        {
            float w = h * 0.82f;
            var points = right
                ? new[] { new PointF(x, cy - h / 2), new PointF(x + w, cy), new PointF(x, cy + h / 2) }
                : new[] { new PointF(x, cy - h / 2), new PointF(x - w, cy), new PointF(x, cy + h / 2) };
            using (var path = new GraphicsPath())
            {
                path.AddPolygon(points);
                using (var pen = new Pen(brush, 1.6f * scale) { LineJoin = LineJoin.Round })
                {
                    cg.FillPath(brush, path);
                    cg.DrawPath(pen, path); // softens the corners
                }
            }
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

        // MARK: Clicks and drags

        readonly List<string> detailHitNames = new List<string>();
        string loggedHits;

        void AddHit(RectangleF rect, Action<PointF> action, string name)
        {
            if (pass == Pass.Moving) return; // kept with the still parts
            detailHits.Add(new KeyValuePair<RectangleF, Action<PointF>>(rect, action));
            if (!Program.Debug) return;
            // Logged once per layout, so tests know where each clickable part is.
            detailHitNames.Add(name + "@" + (int)(rect.X + rect.Width / 2) + "," + (int)(rect.Y + rect.Height / 2));
            if (name != "volume") return;
            string all = string.Join(" ", detailHitNames.ToArray());
            if (all == loggedHits) return;
            loggedHits = all;
            Program.Log("hits: " + all);
        }

        /// A press in the open detail or music view. True if it landed on something.
        bool OnDetailPress(Point point)
        {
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
                && now.Artist == original.Artist && now.Album == original.Album && now.Duration > TimeSpan.Zero)
            {
                var position = TimeSpan.FromSeconds(seekFraction * now.Duration.TotalSeconds);
                Program.Log("media: seek to " + Clock(position));
                if (Program.MediaDemo) { now.Position = position; now.Read = DateTime.UtcNow; }
                else media.Seek(now.Id, position);
                seekShownUntil = Now + 1.5; // until the player reports the new position
            }
        }

        void BeginVolume(PointF point)
        {
            volumeDragging = true;
            Capture = true;
            MoveVolume(point.X);
        }

        void MoveVolume(float x)
        {
            volumeFraction = volumeBar.Width > 0 ? Math.Max(0, Math.Min(1, (x - volumeBar.X) / volumeBar.Width)) : 0;
            if (audio != null) audio.SetVolume(volumeFraction);
            Render();
        }

        void EndVolume()
        {
            volumeDragging = false;
            Capture = false;
            Program.Log("music: volume " + Math.Round(volumeFraction * 100) + "%");
        }
    }
}
