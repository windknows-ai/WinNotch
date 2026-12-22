// What makes the animations cheap: everything that stands still is drawn once, into a layer of
// its own, and a frame only puts the layers together (faded, moved, cut to the shape). Drawing a
// page from scratch takes longer than a fast display's frame lasts, putting it together a
// fraction of that.
//
//   header    the groups that only change with the readings, each at its place in the row; a
//             frame moves them from there (Media, the timer, the agents and the privacy lights
//             move on their own, and are drawn every frame)
//   page      the open page, at its full size; the charts card by card
//   music     the music view, but for its moving parts: the visualizer, the lyrics, the progress
//
// Anything that changes what's drawn calls Render (or StartAnimation), which marks the layers
// dirty (but for the music's: its key has everything it shows). While frames are running, only one dirty part is redrawn in each, so a new second's
// readings never hold a frame up. What a layer was drawn for is its key: when that changes (the
// size, the song), it's redrawn at once.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Text;

namespace WinNotch
{
    sealed partial class NotchWindow
    {
        sealed class Layer
        {
            public IntPtr Dc, Dib, Old, Bits;
            public Bitmap Image;
            public Graphics G;
            public string Key;
            public bool Dirty = true;
            public readonly List<KeyValuePair<RectangleF, Action<PointF>>> Hits = new List<KeyValuePair<RectangleF, Action<PointF>>>();
            public readonly List<string> HitNames = new List<string>();
        }

        /// A card's place in the page layer.
        sealed class CardLayer
        {
            public string Key;
            public bool Dirty = true;
            public RectangleF Rect;
            public readonly List<KeyValuePair<RectangleF, Action<PointF>>> Hits = new List<KeyValuePair<RectangleF, Action<PointF>>>();
            public readonly List<string> HitNames = new List<string>();
        }

        Layer headerLayer, pageLayer, musicLayer;
        readonly Dictionary<Group, CardLayer> cardLayers = new Dictionary<Group, CardLayer>();

        /// Which parts of the music view (and card) are being drawn: all of them, those that go
        /// into a layer, or those that move.
        enum Pass { All, Still, Moving }
        Pass pass = Pass.All;

        bool redrewOne;      // this frame has redrawn a dirty part: the next waits for the next frame
        bool redrawAll;      // draw everything that's dirty now (a snapshot, the first frame)
        bool partsLeft;      // something dirty was left for the next frame

        // MARK: Asking for a frame

        volatile bool redraw;      // one frame wanted
        volatile bool liveFrames;  // the visualizer is on screen: a frame for each the display shows

        /// Something that's drawn has changed: the next frame shows it. (However often it's asked
        /// for, once per frame of the display: a fast mouse asks a thousand times a second.)
        void Render()
        {
            MarkDirty();
            RedrawSoon();
        }

        /// Only a moving part has changed.
        void RedrawSoon()
        {
            if (animating) return;
            redraw = true;
            frameSignal.Set();
        }

        void MarkDirty()
        {
            if (headerLayer != null) headerLayer.Dirty = true;
            if (pageLayer != null) pageLayer.Dirty = true;
            foreach (var card in cardLayers) if (card.Key != Group.Media) card.Value.Dirty = true;
        }

        volatile bool stepping;
        readonly List<Func<double, bool>> frameSteps = new List<Func<double, bool>>();
        double lastStep;

        /// Runs with every frame the display shows (given the seconds since the last), until it
        /// returns false: for other windows' animations.
        internal void EachFrame(Func<double, bool> step)
        {
            if (frameSteps.Count == 0) lastStep = Now;
            frameSteps.Add(step);
            stepping = true;
            frameSignal.Set();
        }

        void StepOthers()
        {
            double dt = Math.Min(0.05, Now - lastStep);
            lastStep = Now;
            frameSteps.RemoveAll(step => !step(dt));
            stepping = frameSteps.Count > 0;
        }

        /// Draws and shows everything at once, up to date.
        void RenderAll()
        {
            MarkDirty();
            redrawAll = true;
            try { RenderNow(); }
            finally { redrawAll = false; }
        }

        /// Whether to redraw a layer (or a card) in this frame.
        bool Redraws(string key, string drawnKey, bool dirty)
        {
            if (key == drawnKey && !dirty) return false;
            if (key == drawnKey && redrewOne && !redrawAll) { partsLeft = true; return false; }
            redrewOne = true;
            return true;
        }

        // MARK: The layers

        Layer NewLayer()
        {
            var layer = new Layer { Dc = Native.CreateCompatibleDC(screenDc) };
            layer.Dib = CreateDib(out layer.Bits);
            layer.Old = Native.SelectObject(layer.Dc, layer.Dib);
            Native.SetBkMode(layer.Dc, 1); // TRANSPARENT
            layer.Image = new Bitmap(canvasW, canvasH, canvasW * 4, PixelFormat.Format32bppRgb, layer.Bits);
            layer.G = Graphics.FromImage(layer.Image);
            layer.G.SmoothingMode = SmoothingMode.AntiAlias;
            layer.G.PixelOffsetMode = PixelOffsetMode.HighQuality;
            return layer;
        }

        void CreateLayers()
        {
            headerLayer = NewLayer();
            pageLayer = NewLayer();
            musicLayer = NewLayer();
            cardLayers.Clear();
        }

        void DestroyLayers()
        {
            foreach (var layer in new[] { headerLayer, pageLayer, musicLayer })
            {
                if (layer == null) continue;
                layer.G.Dispose();
                layer.Image.Dispose();
                Native.SelectObject(layer.Dc, layer.Old);
                Native.DeleteDC(layer.Dc);
                Native.DeleteObject(layer.Dib);
            }
            headerLayer = pageLayer = musicLayer = null;
        }

        /// Everything drawn while `draw` runs goes into the layer (cleared there first).
        void DrawInto(Layer layer, Rectangle area, Pass parts, Action draw)
        {
            long began = System.Diagnostics.Stopwatch.GetTimestamp();
            cg.Flush(FlushIntention.Sync);
            layer.G.Flush(FlushIntention.Sync);
            Native.PatBlt(layer.Dc, area.X, area.Y, area.Width, area.Height, 0x42); // BLACKNESS
            Native.GdiFlush();
            var g = cg;
            IntPtr dc = contentDc, bits = contentBits;
            var before = pass;
            int offset = rowOffset;
            cg = layer.G;
            contentDc = layer.Dc;
            contentBits = layer.Bits;
            pass = parts;
            rowOffset = 0;
            try { draw(); }
            finally
            {
                cg.Flush(FlushIntention.Sync);
                Native.GdiFlush();
                cg = g;
                contentDc = dc;
                contentBits = bits;
                pass = before;
                rowOffset = offset;
                Took(layer == headerLayer ? "(header layer)" : layer == musicLayer ? "(music layer)" : "(page layer)", began);
            }
        }

        /// Puts part of a layer into the frame, faded (everything's on black: fading is blending
        /// into it), moved by (dx, dy). `add`: over what's there, black being see-through.
        void Put(Layer layer, Rectangle from, int dx, int dy, float alpha, bool add = false)
        {
            // Windows refuses to blend from beyond the bitmap.
            var bounds = new Rectangle(0, 0, canvasW, canvasH);
            from.Intersect(bounds);
            var to = Rectangle.Intersect(new Rectangle(from.X + dx, from.Y + dy, from.Width, from.Height), bounds);
            if (to.Width <= 0 || to.Height <= 0) return;
            int a = (int)Math.Round(255 * Clamp01(alpha));
            if (a <= 0) return;
            cg.Flush(FlushIntention.Sync);
            if (a == 255)
                Native.BitBlt(contentDc, to.X, to.Y, to.Width, to.Height, layer.Dc, to.X - dx, to.Y - dy, add ? 0x00EE0086 : 0x00CC0020); // SRCPAINT, SRCCOPY
            else
                Native.AlphaBlend(contentDc, to.X, to.Y, to.Width, to.Height, layer.Dc, to.X - dx, to.Y - dy, to.Width, to.Height,
                    new Native.BLENDFUNCTION { SourceConstantAlpha = (byte)a });
            Native.GdiFlush();
        }

        static Rectangle Outer(RectangleF r)
        {
            return Rectangle.FromLTRB((int)Math.Floor(r.Left), (int)Math.Floor(r.Top), (int)Math.Ceiling(r.Right), (int)Math.Ceiling(r.Bottom));
        }

        // MARK: Header

        /// Groups with something in them that moves by itself.
        static bool MovesAlone(Group group)
        {
            return group == Group.Media || group == Group.Timer || group == Group.Agent || group == Group.Privacy;
        }

        readonly StringBuilder keyText = new StringBuilder();

        /// The header's groups and clock.
        void DrawHeader(int center, int bottom, float alpha)
        {
            int full = (int)Math.Floor(RowHeight * scale); // a row, fully open
            bool layered = NotchBackground().ToArgb() == Color.Black.ToArgb();
            bool clock = Shows(Item.Clock);
            if (layered)
            {
                keyText.Clear();
                keyText.Append(surfaceVersion).Append(' ').Append(scale).Append(' ').Append((long)shown).Append(' ').Append((int)meterStyle).Append(' ').Append(clock ? (int)Math.Round(clockTarget) : -1);
                foreach (var pair in groupTarget)
                    keyText.Append(' ').Append((int)pair.Key).Append(':').Append((int)Math.Round(pair.Value)).Append(',').Append(groupW[pair.Key]).Append(lowerRow.Contains(pair.Key) ? "v" : "");
                string key = keyText.ToString();
                if (Redraws(key, headerLayer.Key, headerLayer.Dirty))
                {
                    headerLayer.Key = key;
                    headerLayer.Dirty = false;
                    DrawInto(headerLayer, new Rectangle(0, 0, canvasW, Math.Min(canvasH, 2 * full + 2)), Pass.All, delegate
                    {
                        foreach (var pair in groupTarget)
                        {
                            if (MovesAlone(pair.Key)) continue;
                            SetRowOffset(pair.Key);
                            DrawGroup(pair.Key, center + (int)Math.Round(pair.Value), full, 1, true);
                            ClearRowOffset();
                        }
                        if (clock) DrawClock(center + (int)Math.Round(clockTarget), full, 1);
                    });
                }
                // Half open, a row's middle is higher up.
                int up = (full - bottom) / 2, margin = (int)Math.Round(ItemGap * scale / 2);
                foreach (var pair in groupX)
                {
                    float target;
                    if (MovesAlone(pair.Key) || !groupTarget.TryGetValue(pair.Key, out target) || (lift > 0 && pair.Key == dragGroup)) continue;
                    int row = TwoRows && lowerRow.Contains(pair.Key) ? (int)Math.Round(RowHeight * scale) : 0, at = center + (int)Math.Round(target);
                    Put(headerLayer, new Rectangle(at - margin, row + up, groupW[pair.Key] + 2 * margin, bottom), (int)Math.Round(pair.Value) - (int)Math.Round(target), -up, alpha, true);
                }
                if (clock)
                {
                    int half = ClockWidth() / 2 + margin, at = center + (int)Math.Round(clockTarget);
                    Put(headerLayer, new Rectangle(at - half, up, 2 * half, bottom), (int)Math.Round(clockX) - (int)Math.Round(clockTarget), -up, alpha, true);
                }
            }
            foreach (var pair in groupX)
            {
                if ((layered && !MovesAlone(pair.Key)) || (lift > 0 && pair.Key == dragGroup)) continue;
                SetRowOffset(pair.Key);
                DrawGroup(pair.Key, center + (int)Math.Round(pair.Value), bottom, alpha, true);
                ClearRowOffset();
            }
            if (clock && !layered) DrawClock(center + (int)Math.Round(clockX), bottom, alpha);
        }

        // MARK: Pages

        void ClearHits()
        {
            detailHits.Clear();
            detailHitNames.Clear();
        }

        void KeepHits(List<KeyValuePair<RectangleF, Action<PointF>>> hits, List<string> names)
        {
            hits.Clear();
            hits.AddRange(detailHits);
            names.Clear();
            names.AddRange(detailHitNames);
        }

        void UseHits(List<KeyValuePair<RectangleF, Action<PointF>>> hits, List<string> names)
        {
            detailHits.AddRange(hits);
            detailHitNames.AddRange(names);
        }

        /// The open page. It's laid out at the open size, so nothing slides while the shape grows
        /// or shrinks: it's revealed (the copy to the window clips it to the shape). While it's
        /// opening and nothing of it shows yet, it's got ready.
        void DrawPage(float alpha)
        {
            ClearHits();
            if (alpha <= 0 && dTarget < 0.5) return;
            float s = scale, w = detailWTarget * s, x0 = (canvasW - w) / 2f, rt = NotchTop * s;
            if (NotchBackground().ToArgb() != Color.Black.ToArgb())
            {
                // Over a pulsing alert: straight into the frame.
                if (alpha <= 0) return;
                float h = (NotchH + DetailHeight) * s;
                DrawPageNow(x0, w, h, rt, alpha);
                return;
            }
            // The layers are drawn below a header at rest; while a row comes or goes, they move.
            float rows = rowsOut;
            int dy = (int)Math.Round((rows - Rows) * RowHeight * s);
            rowsOut = Rows;
            try
            {
                float h = (NotchH + DetailHeight) * s;
                string place = surfaceVersion + " " + s + " " + x0 + " " + rowsOut + " ";
                if (detailPage == DetailPage.Music) PutMusic(MusicArea(x0, w, h, rt), place, false, alpha, dy);
                else if (detailPage == DetailPage.Charts) PutCharts(x0, w, rt, place, alpha, dy);
                else
                {
                    string key = place + detailPage + " " + h;
                    if (Redraws(key, pageLayer.Key, pageLayer.Dirty))
                    {
                        pageLayer.Key = key;
                        pageLayer.Dirty = false;
                        cardLayers.Clear(); // they were there
                        DrawInto(pageLayer, new Rectangle(0, 0, canvasW, canvasH), Pass.All, () => DrawPageNow(x0, w, h, rt, 1));
                        KeepHits(pageLayer.Hits, pageLayer.HitNames);
                        ClearHits();
                    }
                    if (alpha <= 0) return;
                    int top = (int)Math.Floor(NotchH * s);
                    Put(pageLayer, Rectangle.FromLTRB((int)Math.Floor(x0 + rt), top, (int)Math.Ceiling(x0 + w - rt), (int)Math.Ceiling(h)), 0, dy, alpha);
                    UseHits(pageLayer.Hits, pageLayer.HitNames);
                }
            }
            finally { rowsOut = rows; }
        }

        void DrawPageNow(float x0, float w, float h, float rt, float alpha)
        {
            if (detailPage == DetailPage.Shelf) DrawShelf(x0, w, h, rt, alpha);
            else if (detailPage == DetailPage.Timer) DrawTimer(x0, w, h, rt, alpha);
            else if (detailPage == DetailPage.Mixer) DrawMixer(x0, w, h, rt, alpha);
            else if (detailPage == DetailPage.Agents) DrawAgents(x0, w, h, rt, alpha);
            else if (detailPage == DetailPage.Music) DrawMusicPanel(MusicArea(x0, w, h, rt), alpha, false);
            else DrawDetail(x0, w, h, rt, alpha);
        }

        // MARK: Music

        /// All that the still parts of the music view and card show.
        string MusicKey()
        {
            var now = NowPlaying;
            keyText.Clear();
            keyText.Append((int)visualizer).Append(lyricsOn ? 'l' : ' ').Append(ShownLyrics != null ? 'L' : ' ');
            if (audio != null) keyText.Append(audio.OutputMuted ? 'm' : ' ').Append((int)Math.Round((volumeDragging ? volumeFraction : audio.Volume) * 1000));
            foreach (var source in MediaSources)
                keyText.Append('\n').Append(source.Id).Append(source.Playing ? '>' : '|').Append(source.Art == null ? 0 : RuntimeHelpers.GetHashCode(source.Art));
            if (now != null)
                keyText.Append('\n').Append(now.Id).Append('\n').Append(now.Title).Append('\n').Append(now.Artist).Append('\n').Append(now.Album).Append('\n')
                    .Append(now.CanPrevious).Append(now.CanNext).Append(now.CanPlayPause).Append(now.Duration > TimeSpan.Zero).Append(now.AppIcon != null).Append(now.Accent.ToArgb());
            return keyText.ToString();
        }

        /// Draws the music view's still parts into their layer, if they've changed.
        void ReadyMusic(RectangleF area, string place, bool expanded, RectangleF card)
        {
            string key = place + (expanded ? "card " : "page ") + area + MusicKey();
            if (!Redraws(key, musicLayer.Key, musicLayer.Dirty)) return;
            musicLayer.Key = key;
            musicLayer.Dirty = false;
            var before = new List<KeyValuePair<RectangleF, Action<PointF>>>(detailHits);
            var names = new List<string>(detailHitNames);
            ClearHits();
            DrawInto(musicLayer, new Rectangle(0, 0, canvasW, canvasH), Pass.Still, delegate
            {
                if (expanded) FillCard(card, (DetailBottom - CardInset) * scale, 1);
                DrawMusicPanel(area, 1, expanded);
            });
            KeepHits(musicLayer.Hits, musicLayer.HitNames);
            ClearHits();
            UseHits(before, names);
        }

        void PutMusic(RectangleF area, string place, bool expanded, float alpha, int dy)
        {
            ReadyMusic(area, place, expanded, area);
            if (alpha <= 0) return;
            // With the cover's glow around it.
            float glow = 24 * scale;
            Put(musicLayer, Outer(RectangleF.Inflate(area, glow, glow)), 0, dy, alpha);
            UseHits(musicLayer.Hits, musicLayer.HitNames);
            area.Offset(0, dy);
            Moving(() => DrawMusicPanel(area, alpha, expanded));
        }

        void Moving(Action draw)
        {
            long began = System.Diagnostics.Stopwatch.GetTimestamp();
            pass = Pass.Moving;
            try { draw(); }
            finally { pass = Pass.All; Took("(moving)", began); }
        }

        // MARK: Charts

        void PutCharts(float x0, float w, float rt, string place, float alpha, int dy)
        {
            float s = scale;
            var cards = CardGroups();
            if (cards.Count == 0) return;
            float left = x0 + rt + CardInset * s, right = x0 + w - rt - CardInset * s;
            float top = NotchH * s + 2 * s, bottom = (NotchH + DetailH - CardInset) * s;
            if (right - left < 40 * s) return;
            float gap = CardGap * s, cardW = (right - left - (cards.Count - 1) * gap) / cards.Count;
            cardRects.Clear();
            for (int i = 0; i < cards.Count; i++)
                cardRects.Add(new KeyValuePair<Group, RectangleF>(cards[i], new RectangleF(left + i * (cardW + gap), top, cardW, bottom - top)));
            bool media = cards.Contains(Group.Media);
            float grown = media ? expandMix : 0, e = EaseInOut(grown);

            if (grown < 1)
            {
                pageLayer.Key = null; // it isn't another page's any more
                string mediaKey = null;
                foreach (var pair in cardRects)
                {
                    CardLayer card;
                    if (!cardLayers.TryGetValue(pair.Key, out card)) cardLayers[pair.Key] = card = new CardLayer();
                    string key = place + pair.Value + chartRange;
                    if (pair.Key == Group.Media) key += mediaKey ?? (mediaKey = MusicKey() + (NowPlaying != null && NowPlaying.Playing ? CurrentLyricText() : null));
                    // Not showing yet: a card a frame, and the rest once they do.
                    if (alpha <= 0 && key != card.Key && redrewOne && !redrawAll) { partsLeft = true; continue; }
                    if (!Redraws(key, card.Key, card.Dirty)) continue;
                    card.Key = key;
                    card.Dirty = false;
                    card.Rect = pair.Value;
                    var group = pair.Key;
                    var rect = pair.Value;
                    ClearHits();
                    DrawInto(pageLayer, Outer(RectangleF.Inflate(rect, 1, 1)), Pass.Still, () => DrawCard(group, rect, 1));
                    KeepHits(card.Hits, card.HitNames);
                    ClearHits();
                }
            }
            var full = RectangleF.FromLTRB(left, top, right, (NotchH + ExpandedH - CardInset) * s);
            var panel = RectangleF.Inflate(full, -12 * s, -12 * s);
            if (media && (musicExpanded || grown > 0)) ReadyMusic(panel, place, true, full);
            if (alpha <= 0) return;

            if (grown <= 0) PutCards(cards, top, bottom, alpha, dy);
            else if (grown >= 1)
            {
                Put(musicLayer, Outer(full), 0, dy, alpha);
                panel.Offset(0, dy);
                Moving(() => DrawMusicPanel(panel, alpha, true));
            }
            else PutExpanding(e, full, panel, alpha, dy);

            if (grown > 0 && musicExpanded) UseHits(musicLayer.Hits, musicLayer.HitNames);
            else foreach (var pair in cardRects) UseHits(cardLayers[pair.Key].Hits, cardLayers[pair.Key].HitNames);
        }

        /// The cards side by side; one that's being dragged in front, the others around the slot
        /// it would drop into.
        void PutCards(List<Group> cards, float top, float bottom, float alpha, int dy)
        {
            float s = scale;
            bool lifted = cardDragging && cards.Contains(cardDragGroup);
            int slot = 0;
            foreach (var g in cards)
            {
                if (lifted && g == cardDragGroup) continue;
                if (lifted && slot == cardDropIndex) slot++;
                PutCard(g, cardRects[slot++].Value.X, 0, lifted ? alpha * 0.85f : alpha, dy, false);
            }
            if (!lifted) return;
            PutCard(cardDragGroup, cardDragX, -3 * s, alpha, dy, true);
            var rect = new RectangleF(cardDragX, top - 3 * s + dy, cardRects[0].Value.Width, bottom - top);
            using (var ring = new Pen(Gray(90, alpha), 1.5f * s))
            using (var path = RoundRect(RectangleF.Inflate(rect, 1.5f * s, 1.5f * s), (DetailBottom - CardInset) * s + 1.5f * s))
                cg.DrawPath(ring, path);
        }

        void PutCard(Group group, float x, float up, float alpha, int dy, bool rounded)
        {
            var card = cardLayers[group].Rect;
            var from = Outer(card);
            int dx = (int)Math.Round(x - card.X), down = dy + (int)Math.Round(up);
            if (rounded) ClipRounded(new RectangleF(card.X + dx, card.Y + down, card.Width, card.Height), (DetailBottom - CardInset) * scale);
            Put(pageLayer, from, dx, down, alpha);
            if (rounded) Native.SelectClipRgn(contentDc, IntPtr.Zero);
            if (group != Group.Media) return;
            card.Offset(dx, down);
            Moving(() => DrawMediaCard(card, alpha));
        }

        void ClipRounded(RectangleF r, float radius)
        {
            cg.Flush(FlushIntention.Sync);
            var o = Outer(r);
            int d = (int)Math.Round(2 * radius);
            IntPtr region = Native.CreateRoundRectRgn(o.Left, o.Top, o.Right + 1, o.Bottom + 1, d, d);
            Native.SelectClipRgn(contentDc, region);
            Native.DeleteObject(region);
        }

        /// The music card growing over the others (or shrinking back): they fade, its rectangle
        /// grows to the whole row, and its small layout gives way to the full one, laid out at its
        /// final size and revealed by the growing card.
        void PutExpanding(float e, RectangleF full, RectangleF panel, float alpha, int dy)
        {
            float s = scale, radius = (DetailBottom - CardInset) * s;
            float others = alpha * Clamp01(1 - e * 1.8f);
            foreach (var pair in cardRects)
                if (pair.Key != Group.Media && others > 0.01f) PutCard(pair.Key, pair.Value.X, 0, others, dy, false);
            var from = cardLayers[Group.Media].Rect;
            var card = RectangleF.FromLTRB(Lerp(from.Left, full.Left, e), full.Top + dy, Lerp(from.Right, full.Right, e), Lerp(from.Bottom, full.Bottom, e) + dy);
            FillCard(card, radius, alpha);

            float small = alpha * Clamp01(1 - e * 2.2f), large = alpha * Clamp01((e - 0.45f) / 0.55f);
            cg.SetClip(card);
            pixelClip = Rectangle.Round(card);
            if (small > 0.01f)
            {
                var at = from;
                at.Offset(0, dy);
                // Without its corners and edge: it's all one card.
                ClipRounded(RectangleF.Inflate(at, -2, -2), radius);
                Put(pageLayer, Outer(from), 0, dy, small);
                cg.Flush(FlushIntention.Sync);
                Moving(() => DrawMediaCard(at, small));
            }
            ClipRounded(RectangleF.Inflate(card, -1, -1), radius);
            if (large > 0.01f)
            {
                Put(musicLayer, Outer(full), 0, dy, large);
                var at = panel;
                at.Offset(0, dy);
                Moving(() => DrawMusicPanel(at, large, true));
            }
            cg.Flush(FlushIntention.Sync);
            cg.ResetClip();
            pixelClip = Rectangle.Empty;
            Native.SelectClipRgn(contentDc, IntPtr.Zero);
        }
    }
}
