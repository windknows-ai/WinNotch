// Synced lyrics, from LRCLIB (lrclib.net, a free, open lyrics database): on unless turned off
// (the button in the music view, or Settings → Music). Windows' media sessions don't carry
// lyrics, so for each new track the title, artist, album and length are sent to lrclib.net
// (unless the AMLL database has the song timed word by word: WordLyrics.cs, which sends nothing
// about it); with that database's downloads, those are the only network requests WinNotch
// makes, and only while lyrics are on. What comes back (or that nothing did) is kept in
// %APPDATA%\WinNotch\lyrics, so a song is looked up once.
//
// Only time-synced lyrics are used: plain text can't follow the song.
//
// Shown in the music view (one line under the visualizer, scrolling right to left), on the
// Now Playing card, and if chosen, in place of the title in the header.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace WinNotch
{
    sealed class LyricLine
    {
        public double Time;   // seconds
        public string Text;
        // Only word-timed lyrics (WordLyrics.cs) have these:
        public double End;              // seconds; 0 when not known
        public LyricWord[] Words;       // the words (or syllables) and when each is sung
        public LyricWord[] Background;  // the backing vocals', sung over the line
        public string Translation;
        public bool Duet;               // sung by the other voice
    }

    static class LyricsSource
    {
        const string Api = "https://lrclib.net/api/";
        static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinNotch", "lyrics");
        const string NotFound = "#none";

        /// Looks the track up (cache first) on the thread pool; `done` gets the lines, or null
        /// if there are none, on that thread.
        public static void Find(string title, string artist, string album, double seconds, Action<LyricLine[]> done)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                LyricLine[] lines = null;
                try { lines = Lookup(title, artist, album, seconds); }
                catch (Exception e) { Program.Log("lyrics: " + e.Message); }
                done(lines);
            });
        }

        static LyricLine[] Lookup(string title, string artist, string album, double seconds)
        {
            // Timed word by word, when the AMLL database has the song (nothing about it is sent).
            var timed = WordLyrics.Find(title, artist, seconds);
            if (timed != null) return timed;

            // Cached per version: the same title and artist can be a studio take and a 90-second
            // live cut, with different lyrics timings. Without a length nothing is cached.
            int length = (int)Math.Round(seconds);
            string file = length > 0 ? Path.Combine(Folder, Hash(title + "\n" + artist + "\n" + length) + ".lrc") : null;
            if (file != null && File.Exists(file))
            {
                string cached = File.ReadAllText(file, Encoding.UTF8);
                // "Not found" is believed for 3 days; then it's asked again (lyrics get added).
                if (cached != NotFound)
                {
                    var lines = Parse(cached);
                    // Lyrics likely in another language are believed only if they were kept
                    // knowingly (nothing else was found); others were cached before that check.
                    if (Fits(lines, seconds) && InTitlesLanguage(lines, title)
                        && (cached.StartsWith(FallbackMark, StringComparison.Ordinal) || !OtherCjkLanguage(lines, title + " " + artist + " " + album)))
                        return lines;
                }
                else if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromDays(3)) return null;
            }

            Program.Log("lyrics: looking up \"" + title + "\" by \"" + artist + "\", " + Math.Round(seconds) + " s");
            string lrc = Fetch(title, artist, album, seconds);
            if (lrc == null) return null; // a network error: try again next time
            var found = lrc.Length > 0 ? Parse(lrc) : null;
            if (!Fits(found, seconds) || !InTitlesLanguage(found, title)) { found = null; lrc = ""; }
            if (file == null) return found;
            Directory.CreateDirectory(Folder);
            File.WriteAllText(file, lrc.Length > 0 ? lrc : NotFound, new UTF8Encoding(false));
            return found;
        }

        /// Lyrics for another version run past the end of this one: not these.
        static bool Fits(LyricLine[] lines, double seconds)
        {
            return lines != null && (seconds <= 0 || lines[lines.Length - 1].Time <= seconds + 10);
        }

        /// A song titled in Chinese, Japanese or Korean is sung in it: lyrics with little or none
        /// of that script are someone's translation (LRCLIB has English ones), not these.
        static bool InTitlesLanguage(LyricLine[] lines, string title)
        {
            if (lines == null || !HasCjk(title)) return true;
            int text = 0, cjk = 0;
            foreach (var line in lines)
            {
                if (line.Text.Length == 0) continue;
                text++;
                if (HasCjk(line.Text)) cjk++;
            }
            return text > 0 && cjk * 3 >= text;
        }

        /// Japanese lyrics for a song whose title, artist and album have no kana (or Korean ones
        /// without hangul, or the other way round): likely someone's version in another of these
        /// languages, as LRCLIB has a Japanese 老男孩 under the Chinese one's name and length.
        /// Such lyrics are used only when nothing else is found: a Japanese song can still have
        /// a title and artist in kanji and letters only.
        static bool OtherCjkLanguage(LyricLine[] lines, string names)
        {
            if (lines == null) return false;
            int text = 0, kana = 0, hangul = 0;
            foreach (var line in lines)
            {
                if (line.Text.Length == 0) continue;
                text++;
                if (HasKana(line.Text)) kana++;
                if (HasHangul(line.Text)) hangul++;
            }
            if (text == 0) return false;
            bool kanaNames = HasKana(names), hangulNames = HasHangul(names);
            return (!kanaNames && kana * 3 >= text) || (kanaNames && kana == 0)
                || (!hangulNames && hangul * 3 >= text) || (hangulNames && hangul == 0);
        }

        static bool HasKana(string text)
        {
            foreach (char c in text) if (c >= 0x3040 && c <= 0x30FF && c != 0x30FB) return true; // not the middle dot 「・」
            return false;
        }

        static bool HasHangul(string text)
        {
            foreach (char c in text) if ((c >= 0xAC00 && c <= 0xD7AF) || (c >= 0x1100 && c <= 0x11FF) || (c >= 0x3130 && c <= 0x318F)) return true;
            return false;
        }

        /// Marks cached lyrics kept although they're likely in another language (nothing else
        /// was found); the parser passes over it.
        const string FallbackMark = "[winnotch:other language]\n";

        /// Lines with words in them; an exact match with fewer is looked past.
        const int FullLines = 20;

        static int TextLines(LyricLine[] lines)
        {
            int count = 0;
            if (lines != null) foreach (var line in lines) if (line.Text.Length > 0) count++;
            return count;
        }

        static bool HasCjk(string text)
        {
            foreach (char c in text)
                if ((c >= 0x3040 && c <= 0x30FF) || (c >= 0x3400 && c <= 0x4DBF) || (c >= 0x4E00 && c <= 0x9FFF)
                    || (c >= 0xAC00 && c <= 0xD7AF) || (c >= 0xF900 && c <= 0xFAFF)) return true;
            return false;
        }

        /// The synced lyrics as LRC text; "" if LRCLIB has none; null on a network error.
        static string Fetch(string title, string artist, string album, double seconds)
        {
            var json = new JavaScriptSerializer();
            string names = title + " " + artist + " " + album;
            // An exact match first (it wants the length); a thin one (a few lines, some entries
            // are only the backing vocals) is kept only if the searches find nothing fuller, and
            // one likely in another language only if they find nothing at all.
            string thin = "", other = "";
            if (seconds > 0)
            {
                string exact = Get("get?track_name=" + Uri.EscapeDataString(title) + "&artist_name=" + Uri.EscapeDataString(artist)
                    + (album.Length > 0 ? "&album_name=" + Uri.EscapeDataString(album) : "")
                    + "&duration=" + Math.Round(seconds).ToString(CultureInfo.InvariantCulture));
                if (exact == null) return null;
                if (exact.Length > 0)
                {
                    var found = json.DeserializeObject(exact) as Dictionary<string, object>;
                    string synced = found != null && found.ContainsKey("syncedLyrics") ? found["syncedLyrics"] as string : null;
                    if (!string.IsNullOrEmpty(synced) && InTitlesLanguage(Parse(synced), title))
                    {
                        if (OtherCjkLanguage(Parse(synced), names)) other = synced;
                        else if (TextLines(Parse(synced)) >= FullLines) return synced;
                        else thin = synced;
                    }
                }
            }
            // ...then searches, from strict to loose; the length keeps the wrong version out.
            string clean = Clean(title);
            var queries = new List<string>();
            queries.Add("track_name=" + Uri.EscapeDataString(title) + "&artist_name=" + Uri.EscapeDataString(artist));
            if (clean != title) queries.Add("track_name=" + Uri.EscapeDataString(clean) + "&artist_name=" + Uri.EscapeDataString(artist));
            // Much of LRCLIB's Chinese is in traditional characters.
            string tClean = Traditional(clean), tArtist = Traditional(artist);
            if (tClean != clean || tArtist != artist)
                queries.Add("track_name=" + Uri.EscapeDataString(tClean) + "&artist_name=" + Uri.EscapeDataString(tArtist));
            // Free text finds entries with the fields mixed up; only with a length to check against.
            if (seconds > 0) queries.Add("q=" + Uri.EscapeDataString(clean + " " + artist));
            foreach (string query in queries)
            {
                string found = Search(json, query, seconds, title, names, ref other);
                if (found == null) return thin.Length > 0 ? thin : other.Length > 0 ? FallbackMark + other : null; // a network error
                if (found != "") return TextLines(Parse(found)) >= TextLines(Parse(thin)) ? found : thin;
            }
            return thin.Length > 0 ? thin : other.Length > 0 ? FallbackMark + other : "";
        }

        static readonly Regex Suffix = new Regex(@"\s*([\(\[（【][^\)\]）】]*[\)\]）】]|-\s*(live|remix|伴奏|现场|live version).*)\s*$", RegexOptions.IgnoreCase);

        /// The title without what players add after it: "(Live)", "（伴奏）", "[Remastered]", "- Live".
        internal static string Clean(string title)
        {
            string clean = title;
            for (int i = 0; i < 3; i++)
            {
                string next = Suffix.Replace(clean, "");
                if (next == clean || next.Trim().Length == 0) break;
                clean = next.Trim();
            }
            return clean;
        }

        /// The synced lyrics of the best search result in the title's language; "" if none; null
        /// on a network error. One likely in another language is passed over, kept in `other`
        /// (when that's still empty) in case nothing else is found.
        static string Search(JavaScriptSerializer json, string query, double seconds, string title, string names, ref string other)
        {
            string list = Get("search?" + query);
            if (list == null) return null;
            var results = list.Length > 0 ? json.DeserializeObject(list) as object[] : null;
            if (results == null) return "";
            // The fullest synced one, then the closest in length (within 5 s when it's known).
            string best = "";
            double bestGap = double.MaxValue;
            int bestLines = 0;
            foreach (var item in results)
            {
                var result = item as Dictionary<string, object>;
                if (result == null) continue;
                string synced = result.ContainsKey("syncedLyrics") ? result["syncedLyrics"] as string : null;
                if (string.IsNullOrEmpty(synced) || !InTitlesLanguage(Parse(synced), title)) continue;
                double length = 0;
                if (result.ContainsKey("duration") && result["duration"] != null)
                    length = Convert.ToDouble(result["duration"], CultureInfo.InvariantCulture);
                double gap = seconds > 0 && length > 0 ? Math.Abs(length - seconds) : 0;
                if (seconds > 0 && length > 0 && gap > 5) continue;
                if (OtherCjkLanguage(Parse(synced), names)) { if (other.Length == 0) other = synced; continue; }
                int lines = TextLines(Parse(synced));
                if (lines > bestLines || (lines == bestLines && gap < bestGap)) { bestLines = lines; bestGap = gap; best = synced; }
            }
            return best;
        }

        /// The body, "" for 404, null for anything else going wrong.
        static string Get(string path)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var request = (HttpWebRequest)WebRequest.Create(Api + path);
            request.UserAgent = "WinNotch/1.0";
            request.Timeout = 8000;
            request.ReadWriteTimeout = 8000;
            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    return reader.ReadToEnd();
            }
            catch (WebException e)
            {
                var response = e.Response as HttpWebResponse;
                if (response != null && response.StatusCode == HttpStatusCode.NotFound) return "";
                Program.Log("lyrics: " + e.Message);
                return null;
            }
        }

        static readonly Regex Stamp = new Regex(@"\[(\d+):(\d+(?:\.\d+)?)\]");
        static readonly Regex WordStamp = new Regex(@"<\d+:\d+(?:\.\d+)?>");

        /// LRC: "[01:23.45]text", several stamps per line allowed. Sorted by time. Enhanced
        /// LRC's per-word stamps ("<01:23.45>word") are dropped: only whole lines are shown.
        public static LyricLine[] Parse(string lrc)
        {
            var lines = new List<LyricLine>();
            foreach (string raw in lrc.Split('\n'))
            {
                var matches = Stamp.Matches(raw);
                if (matches.Count == 0) continue;
                var last = matches[matches.Count - 1];
                string text = WordStamp.Replace(raw.Substring(last.Index + last.Length), "").Trim();
                foreach (Match m in matches)
                {
                    double time = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60
                        + double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                    lines.Add(new LyricLine { Time = time, Text = text });
                }
            }
            lines.Sort((a, b) => a.Time.CompareTo(b.Time));
            return lines.Count > 0 ? lines.ToArray() : null;
        }

        /// Simplified Chinese in traditional characters (Windows' own mapping); other text unchanged.
        static string Traditional(string text)
        {
            try
            {
                var buffer = new StringBuilder(text.Length * 2 + 8);
                int n = LCMapStringEx("zh-CN", 0x04000000 /* LCMAP_TRADITIONAL_CHINESE */, text, text.Length, buffer, buffer.Capacity, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                return n > 0 ? buffer.ToString(0, n) : text;
            }
            catch { return text; }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern int LCMapStringEx(string locale, uint flags, string source, int sourceLength, StringBuilder destination, int destinationLength, IntPtr version, IntPtr reserved, IntPtr param);

        static string Hash(string text)
        {
            using (var sha = SHA1.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
                var sb = new StringBuilder();
                for (int i = 0; i < 10; i++) sb.Append(bytes[i].ToString("x2"));
                return sb.ToString();
            }
        }
    }

    sealed partial class NotchWindow
    {
        bool lyricsOn, lyricsInHeader;
        LyricLine[] lyrics;
        string lyricsKey;
        int lyricIndex = -1;
        double lyricChanged = -10;

        internal bool LyricsOn { get { return lyricsOn; } }
        internal bool LyricsInHeader { get { return lyricsInHeader; } }

        void LoadLyrics()
        {
            // On by default. "off" is turned off; so is the empty value older versions saved for it.
            string saved = Settings.Get("lyrics");
            lyricsOn = saved == null || saved == "on";
            lyricsInHeader = Settings.Get("lyricsHeader") == "on";
        }

        internal void SetLyrics(bool on)
        {
            lyricsOn = on;
            Settings.Set("lyrics", on ? "on" : "off");
            Program.Log("lyrics: " + (on ? "on" : "off"));
            lyricsKey = null;
            lyrics = null;
            if (on) UpdateLyrics();
            StartAnimation();
        }

        internal void SetLyricsInHeader(bool on)
        {
            lyricsInHeader = on;
            Settings.Set("lyricsHeader", on ? "on" : "");
            StartAnimation();
        }

        /// Title, artist and length: another version of a song (a live cut) is another track,
        /// and a length that arrives after the title starts a new lookup.
        static string TrackKey(MediaSource source)
        {
            return source.Title + "\n" + source.Artist + "\n" + Math.Round(source.Duration.TotalSeconds);
        }

        /// From OnMediaChanged: a new track looks its lyrics up.
        void UpdateLyrics()
        {
            if (!lyricsOn) return;
            var now = NowPlaying;
            if (now == null || !now.HasTrack) return;
            string key = TrackKey(now);
            if (key == lyricsKey) return;
            if (Program.MediaDemo)
            {
                // The made-up songs: the first has lyrics of its own, nothing is looked up.
                lyricsKey = key;
                lyrics = now.Id == "demo.music" ? DemoLyrics() : null;
                lyricIndex = -1;
                return;
            }
            lyricsKey = key;
            lyrics = null;
            lyricIndex = -1;
            // Players update the title first and the length and album a moment later: wait
            // for them to settle, then look up what's there.
            if (lyricsTimer == null)
            {
                lyricsTimer = new System.Windows.Forms.Timer { Interval = 1500 };
                lyricsTimer.Tick += delegate { lyricsTimer.Stop(); LookUpLyrics(); };
            }
            lyricsTimer.Stop();
            lyricsTimer.Start();
        }

        System.Windows.Forms.Timer lyricsTimer;

        void LookUpLyrics()
        {
            var now = NowPlaying;
            if (!lyricsOn || now == null || !now.HasTrack) return;
            string key = TrackKey(now);
            if (key != lyricsKey) return; // changed again: its own timer is coming
            string title = now.Title, artist = now.Artist, album = now.Album;
            LyricsSource.Find(title, artist, album, now.Duration.TotalSeconds, lines =>
            {
                try
                {
                    if (!IsHandleCreated || IsDisposed) return;
                    BeginInvoke((Action)(() =>
                    {
                        if (lyricsKey != key) return; // the track changed meanwhile
                        lyrics = lines;
                        lyricIndex = -1;
                        Program.Log("lyrics: " + (lines != null ? lines.Length + " lines" : "none"));
                        Render();
                    }));
                }
                catch { }
            });
        }

        /// The lyrics for what's shown, when they're on and found.
        LyricLine[] ShownLyrics
        {
            get
            {
                var now = NowPlaying;
                if (!lyricsOn || lyrics == null || now == null || !now.HasTrack) return null;
                return TrackKey(now) == lyricsKey ? lyrics : null;
            }
        }

        /// The line playing now (-1 before the first), noting when it changed for the animation.
        int CurrentLyric(LyricLine[] lines)
        {
            double t = NowPlaying.PositionNow.TotalSeconds + 0.25; // a touch early reads better
            int lo = 0, hi = lines.Length - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (lines[mid].Time <= t) { found = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            if (found != lyricIndex)
            {
                // A jump (seeking) doesn't slide; the next line in turn does.
                lyricChanged = found == lyricIndex + 1 ? Now : -10;
                lyricIndex = found;
            }
            return found;
        }

        /// The current line's text, for the header and the card; null between lines or without lyrics.
        string CurrentLyricText()
        {
            var lines = ShownLyrics;
            if (lines == null) return null;
            int i = CurrentLyric(lines);
            return i >= 0 && lines[i].Text.Length > 0 ? lines[i].Text : null;
        }

        // The lyrics laid out end to end on one long line, for the ticker: where each starts.
        LyricLine[] tickerLines;
        IntPtr tickerFont;
        float tickerScale;
        int[] tickerStarts;

        /// One line of lyrics in r, KTV style: every line of the song end to end, scrolling right
        /// to left so that each passes a point near the left as it's sung. The current line is
        /// bright, the one before and the ones to come dim, so the next is always in view.
        void DrawLyrics(RectangleF r, float alpha)
        {
            var lines = ShownLyrics;
            if (lines == null || lines.Length == 0) return;
            float s = scale;
            int n = lines.Length, gap = (int)Math.Round(40 * s);
            if (tickerLines != lines || tickerFont != fontLyric || tickerScale != s)
            {
                tickerStarts = new int[n + 1];
                for (int k = 0; k < n; k++) tickerStarts[k + 1] = tickerStarts[k] + Measure(LyricText(lines[k]), fontLyric) + gap;
                tickerLines = lines;
                tickerFont = fontLyric;
                tickerScale = s;
            }
            int[] starts = tickerStarts;

            // How far along the long line we are: the current line moves its own length (and the
            // gap) in the time until the next one starts. The last one goes at a reading pace;
            // before the first, it waits a little way in and then comes along at its speed.
            int current = CurrentLyric(lines);
            double t = NowPlaying.PositionNow.TotalSeconds + 0.25;
            double reading = 45 * s; // pixels a second
            double p;
            if (current < 0)
            {
                double speed = n > 1 ? (starts[1] - starts[0]) / Math.Max(0.5, lines[1].Time - lines[0].Time) : reading;
                p = Math.Max(-r.Width * 0.45, -(lines[0].Time - t) * speed);
            }
            else
            {
                int length = starts[current + 1] - starts[current];
                double span = current + 1 < n ? lines[current + 1].Time - lines[current].Time : length / reading;
                p = starts[current] + length * Math.Max(0, Math.Min(1, (t - lines[current].Time) / Math.Max(0.5, span)));
            }

            float e = EaseOut((Now - lyricChanged) / 0.35);
            int anchor = (int)Math.Round(r.X + r.Width * 0.2f);
            int top = (int)Math.Round(r.Y), bottom = (int)Math.Round(r.Bottom);
            int left = (int)Math.Floor(r.Left), right = (int)Math.Ceiling(r.Right);
            cg.Flush(FlushIntention.Sync);
            // What's behind the line at either end, for the soft edges: black in the music view,
            // the card's grey while it's grown over the charts.
            int middle = (top + bottom) / 2 + rowOffset;
            Color leftBack = ContentPixel(left, middle), rightBack = ContentPixel(right - 1, middle);
            int saved = Native.SaveDC(contentDc); // keeps the clip already set (the growing card's)
            Native.IntersectClipRect(contentDc, left, top + rowOffset, right, bottom + rowOffset);
            for (int k = 0; k < n; k++)
            {
                int x = anchor + (int)Math.Round(starts[k] - p);
                if (x >= right) break;
                if (x + starts[k + 1] - starts[k] - gap <= left) continue;
                // The current line brightens as it arrives; the one before dims as it leaves.
                int brightness = k == current ? (int)(120 + 135 * e) : k == current - 1 ? (int)(255 - 135 * e) : 120;
                PutText(LyricText(lines[k]), fontLyric, brightness, alpha, x, bottom, -1, true, top);
            }
            Native.RestoreDC(contentDc, saved);

            // Soft edges where the line runs out of room.
            int fade = (int)Math.Round(28 * s);
            using (var l = new LinearGradientBrush(new Rectangle(left - 1, top, fade + 1, bottom - top), leftBack, Color.FromArgb(0, leftBack), LinearGradientMode.Horizontal))
                cg.FillRectangle(l, left, top, fade, bottom - top);
            using (var rr = new LinearGradientBrush(new Rectangle(right - fade, top, fade + 1, bottom - top), Color.FromArgb(0, rightBack), rightBack, LinearGradientMode.Horizontal))
                cg.FillRectangle(rr, right - fade, top, fade, bottom - top);
        }

        /// A pixel of the content drawn so far (after a flush), opaque.
        Color ContentPixel(int x, int y)
        {
            if (x < 0 || y < 0 || x >= canvasW || y >= canvasH) return NotchBackground();
            int bgra = System.Runtime.InteropServices.Marshal.ReadInt32(contentBits, (y * canvasW + x) * 4);
            return Color.FromArgb(255, (bgra >> 16) & 0xFF, (bgra >> 8) & 0xFF, bgra & 0xFF);
        }

        static string LyricText(LyricLine line) { return line.Text.Length > 0 ? line.Text : "♪"; }
    }
}
