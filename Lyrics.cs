// Synced lyrics, from LRCLIB (lrclib.net, a free, open lyrics database), when turned on in
// Settings → Music. Windows' media sessions don't carry lyrics, so for each new track the
// title, artist, album and length are sent to lrclib.net; that's the only network request
// WinNotch makes, and only while lyrics are on. What comes back (or that nothing did) is kept in
// %APPDATA%\WinNotch\lyrics, so a song is looked up once.
//
// Only time-synced lyrics are used: plain text can't follow the song.
//
// Shown in the music view (scrolling, over the visualizer), on the Now Playing card, and if
// chosen, in place of the title in the header.

using System;
using System.Collections.Generic;
using System.Drawing;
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
                    if (Fits(lines, seconds)) return lines;
                }
                else if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromDays(3)) return null;
            }

            Program.Log("lyrics: looking up \"" + title + "\" by \"" + artist + "\", " + Math.Round(seconds) + " s");
            string lrc = Fetch(title, artist, album, seconds);
            if (lrc == null) return null; // a network error: try again next time
            var found = lrc.Length > 0 ? Parse(lrc) : null;
            if (!Fits(found, seconds)) { found = null; lrc = ""; }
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

        /// The synced lyrics as LRC text; "" if LRCLIB has none; null on a network error.
        static string Fetch(string title, string artist, string album, double seconds)
        {
            var json = new JavaScriptSerializer();
            // An exact match first (it wants the length)...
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
                    if (!string.IsNullOrEmpty(synced)) return synced;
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
                string found = Search(json, query, seconds);
                if (found != "") return found; // lyrics, or null for a network error
            }
            return "";
        }

        static readonly Regex Suffix = new Regex(@"\s*([\(\[（【][^\)\]）】]*[\)\]）】]|-\s*(live|remix|伴奏|现场|live version).*)\s*$", RegexOptions.IgnoreCase);

        /// The title without what players add after it: "(Live)", "（伴奏）", "[Remastered]", "- Live".
        static string Clean(string title)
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

        /// The synced lyrics of the best search result; "" if none; null on a network error.
        static string Search(JavaScriptSerializer json, string query, double seconds)
        {
            string list = Get("search?" + query);
            if (list == null) return null;
            var results = list.Length > 0 ? json.DeserializeObject(list) as object[] : null;
            if (results == null) return "";
            // The synced one closest in length (within 5 s when the length is known).
            string best = "";
            double bestGap = double.MaxValue;
            foreach (var item in results)
            {
                var result = item as Dictionary<string, object>;
                if (result == null) continue;
                string synced = result.ContainsKey("syncedLyrics") ? result["syncedLyrics"] as string : null;
                if (string.IsNullOrEmpty(synced)) continue;
                double length = 0;
                if (result.ContainsKey("duration") && result["duration"] != null)
                    length = Convert.ToDouble(result["duration"], CultureInfo.InvariantCulture);
                double gap = seconds > 0 && length > 0 ? Math.Abs(length - seconds) : 0;
                if (seconds > 0 && length > 0 && gap > 5) continue;
                if (gap < bestGap) { bestGap = gap; best = synced; }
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
        bool lyricsMissing;           // looked up for lyricsKey and none found (or none reachable)
        string lyricsKey;
        int lyricIndex = -1;
        double lyricChanged = -10;

        internal bool LyricsOn { get { return lyricsOn; } }
        internal bool LyricsInHeader { get { return lyricsInHeader; } }

        void LoadLyrics()
        {
            lyricsOn = Settings.Get("lyrics") == "on";
            lyricsInHeader = Settings.Get("lyricsHeader") == "on";
        }

        internal void SetLyrics(bool on)
        {
            lyricsOn = on;
            Settings.Set("lyrics", on ? "on" : "");
            Program.Log("lyrics: " + (on ? "on" : "off"));
            lyricsKey = null;
            lyrics = null;
            lyricsMissing = false;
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
                lyricsMissing = lyrics == null;
                lyricIndex = -1;
                return;
            }
            lyricsKey = key;
            lyrics = null;
            lyricsMissing = false;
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
                        lyricsMissing = lines == null;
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

        /// Lyrics are on, but none were found for the song playing.
        bool LyricsMissing
        {
            get
            {
                var now = NowPlaying;
                return lyricsOn && lyricsMissing && now != null && now.HasTrack && TrackKey(now) == lyricsKey;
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

        /// Three lines centered in r: the one before (dim), the current one, the next one (dim).
        /// When a new line starts they slide up into place. With none found, a dim line says so.
        void DrawLyrics(RectangleF r, float alpha)
        {
            var lines = ShownLyrics;
            float s = scale;
            if (lines == null)
            {
                if (!LyricsMissing) return;
                int center = (int)Math.Round(r.Y + r.Height / 2), h = (int)Math.Round(10 * s);
                PutText(Fit("Lyrics aren't available for this song right now", fontLabel, (int)Math.Round(r.Width)), fontLabel, 120, alpha,
                    (int)Math.Round(r.X + r.Width / 2), center + h, 0, true, center - h);
                return;
            }
            int current = CurrentLyric(lines);
            float e = EaseOut((Now - lyricChanged) / 0.35);
            float step = 27 * s, mid = r.Y + r.Height / 2;
            int width = (int)Math.Round(r.Width);
            for (int k = current - 2; k <= current + 2; k++)
            {
                if (k < 0 || k >= lines.Length) continue;
                float y = mid + (k - current) * step + (1 - e) * step;
                if (y < r.Y - step / 2 || y > r.Bottom + step / 2) continue;
                bool isCurrent = k == current;
                bool wasCurrent = k == current - 1;
                // The current line brightens as it arrives; the one before dims as it leaves.
                int brightness = isCurrent ? (int)(150 + 105 * e) : wasCurrent ? (int)(255 - 105 * e) : 150;
                float fade = Math.Max(0, 1 - Math.Abs(y - mid) / (step * 3f));
                string text = lines[k].Text.Length > 0 ? lines[k].Text : "♪";
                var font = isCurrent ? fontBody : fontLabel;
                int half = (int)Math.Round(10 * s);
                PutText(Fit(text, font, width), font, brightness, alpha * fade, (int)Math.Round(r.X + r.Width / 2),
                    (int)Math.Round(y) + half, 0, true, (int)Math.Round(y) - half);
            }
        }
    }
}
