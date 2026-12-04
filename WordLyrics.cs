// Word-timed lyrics, from the AMLL TTML Database (github.com/amll-dev/amll-ttml-db, lyrics
// timed word by word by its contributors): looked at before LRCLIB, and used when it has the
// song. Nothing about the song is sent to find it: the database's index (every song's title,
// artists and file, about 0.5 MB) is downloaded from GitHub at most once a day, matched here,
// and only the matched song's file is then downloaded (once; it's kept). All of it lives in
// %APPDATA%\WinNotch\lyrics\amll.
//
// The files are TTML: <p begin end> a line, <span begin end> a word or syllable in it, with
// the backing vocals (ttm:role="x-bg"), a translation ("x-translation") and which voice sings
// it (ttm:agent) where the file has them.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Xml;

namespace WinNotch
{
    sealed class LyricWord
    {
        public double Start, End; // seconds
        public string Text;       // with the space after it, if any
    }

    static class WordLyrics
    {
        const string Repo = "https://raw.githubusercontent.com/amll-dev/amll-ttml-db/refs/heads/main/";
        static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinNotch", "lyrics", "amll");
        static readonly string IndexFile = Path.Combine(Folder, "index.jsonl");
        static readonly Regex FileName = new Regex(@"^[\w.-]+\.ttml$");

        sealed class Entry
        {
            public string[] Names, Artists; // as matched: see Key
            public string File;
        }

        static readonly object gate = new object();
        static List<Entry> index;
        static DateTime indexRead, indexTried;

        /// The lines, word-timed, if the database has this song (and the file fits its length);
        /// otherwise null. Runs on a worker thread.
        public static LyricLine[] Find(string title, string artist, double seconds)
        {
            try
            {
                var entries = Index();
                if (entries == null) return null;
                string name = Key(title), clean = Key(LyricsSource.Clean(title));
                string[] by = ArtistKeys(new object[] { artist });
                if (by.Length == 0 || (name.Length == 0 && clean.Length == 0)) return null;
                // Newest first: a song resubmitted (timings fixed) is listed again further down.
                int tried = 0;
                for (int i = entries.Count - 1; i >= 0 && tried < 3; i--)
                {
                    var e = entries[i];
                    if (!Matches(e, name, clean, by)) continue;
                    tried++;
                    string ttml = File(e.File);
                    if (ttml == null) continue;
                    var lines = Parse(ttml);
                    if (lines == null) continue;
                    // Another version's timings (a live cut, a radio edit) run past this one's end.
                    if (seconds > 0 && lines[lines.Length - 1].Time > seconds + 3) continue;
                    Program.Log("lyrics: word-timed, from the AMLL database (" + lines.Length + " lines)");
                    return lines;
                }
            }
            catch (Exception ex) { Program.Log("lyrics: AMLL: " + ex.Message); }
            return null;
        }

        static bool Matches(Entry e, string name, string clean, string[] by)
        {
            bool titled = false;
            foreach (string n in e.Names) if (n.Length > 0 && (n == name || n == clean)) { titled = true; break; }
            if (!titled) return false;
            // One artist in common is enough, or one's name in the other's (a shortened name).
            foreach (string a in e.Artists)
                foreach (string b in by)
                    if (a == b || (b.Length >= 2 && a.Contains(b)) || (a.Length >= 2 && b.Contains(a))) return true;
            return false;
        }

        /// Several artists come joined in one string, in many ways ("A, B", "A、B", "A / B",
        /// "A feat. B", "A & B"): each on its own, and the whole as well.
        static readonly Regex ArtistSplit = new Regex(@"\s*(?:,|，|、|/|／|&|＆|;|；|\||\s+(?:feat\.?|ft\.?|featuring|with|x|×|and)\s+)\s*", RegexOptions.IgnoreCase);

        static string[] ArtistKeys(object[] values)
        {
            var keys = new List<string>();
            foreach (var v in values)
            {
                var s = v as string;
                if (string.IsNullOrEmpty(s)) continue;
                string whole = Key(s);
                if (whole.Length > 0 && !keys.Contains(whole)) keys.Add(whole);
                foreach (string part in ArtistSplit.Split(s))
                {
                    string k = Key(part);
                    if (k.Length > 0 && !keys.Contains(k)) keys.Add(k);
                }
            }
            return keys.ToArray();
        }

        /// For matching: lower case, simplified Chinese, full-width letters made plain, and only
        /// letters and digits (so "Don't Stop" and "dont stop" match).
        static string Key(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string s = Simplified(text.Normalize(NormalizationForm.FormKC)).ToLowerInvariant();
            var b = new StringBuilder(s.Length);
            foreach (char c in s) if (char.IsLetterOrDigit(c)) b.Append(c);
            return b.ToString();
        }

        static string Simplified(string text)
        {
            try
            {
                var buffer = new StringBuilder(text.Length * 2 + 8);
                int n = LCMapStringEx("zh-CN", 0x02000000 /* LCMAP_SIMPLIFIED_CHINESE */, text, text.Length, buffer, buffer.Capacity, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                return n > 0 ? buffer.ToString(0, n) : text;
            }
            catch { return text; }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern int LCMapStringEx(string locale, uint flags, string source, int sourceLength, StringBuilder destination, int destinationLength, IntPtr version, IntPtr reserved, IntPtr param);

        // MARK: The index and the files

        /// The index, downloaded again when a day old (the old one used if that fails), read
        /// again when the file changes.
        static List<Entry> Index()
        {
            lock (gate)
            {
                var age = System.IO.File.Exists(IndexFile) ? DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(IndexFile) : TimeSpan.MaxValue;
                // A failed download isn't tried again for an hour.
                if (age > TimeSpan.FromDays(1) && DateTime.UtcNow - indexTried > TimeSpan.FromHours(1))
                {
                    indexTried = DateTime.UtcNow;
                    string text = Get(Repo + "metadata/raw-lyrics-index.jsonl");
                    if (!string.IsNullOrEmpty(text))
                    {
                        Directory.CreateDirectory(Folder);
                        string temp = IndexFile + ".new";
                        System.IO.File.WriteAllText(temp, text, new UTF8Encoding(false));
                        if (System.IO.File.Exists(IndexFile)) System.IO.File.Delete(IndexFile);
                        System.IO.File.Move(temp, IndexFile);
                    }
                    else if (System.IO.File.Exists(IndexFile)) System.IO.File.SetLastWriteTimeUtc(IndexFile, DateTime.UtcNow.AddHours(-23)); // try again in an hour
                }
                if (!System.IO.File.Exists(IndexFile)) return null;
                var written = System.IO.File.GetLastWriteTimeUtc(IndexFile);
                if (index != null && written == indexRead) return index;
                index = ReadIndex(System.IO.File.ReadAllLines(IndexFile, Encoding.UTF8));
                indexRead = written;
                Program.Log("lyrics: AMLL index, " + index.Count + " files");
                return index;
            }
        }

        /// One JSON object a line: {"metadata":[["musicName",["…"]],["artists",["…","…"]],…],"rawLyricFile":"….ttml"}.
        static List<Entry> ReadIndex(string[] lines)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var list = new List<Entry>(lines.Length);
            foreach (string line in lines)
            {
                if (line.Trim().Length == 0) continue;
                try
                {
                    var row = json.DeserializeObject(line) as Dictionary<string, object>;
                    if (row == null || !row.ContainsKey("rawLyricFile") || !row.ContainsKey("metadata")) continue;
                    string file = row["rawLyricFile"] as string;
                    if (file == null || !FileName.IsMatch(file)) continue;
                    string[] names = new string[0], artists = new string[0];
                    var meta = row["metadata"] as object[];
                    if (meta == null) continue;
                    foreach (var pair in meta)
                    {
                        var kv = pair as object[];
                        if (kv == null || kv.Length < 2) continue;
                        var values = kv[1] as object[];
                        if (values == null) continue;
                        if ((kv[0] as string) == "musicName") names = Keys(values);
                        else if ((kv[0] as string) == "artists") artists = ArtistKeys(values);
                    }
                    if (names.Length > 0 && artists.Length > 0) list.Add(new Entry { Names = names, Artists = artists, File = file });
                }
                catch { }
            }
            return list;
        }

        static string[] Keys(object[] values)
        {
            var keys = new List<string>();
            foreach (var v in values)
            {
                var s = v as string;
                if (s == null) continue;
                keys.Add(Key(s));
                string clean = Key(LyricsSource.Clean(s));
                if (clean != keys[keys.Count - 1]) keys.Add(clean);
            }
            return keys.ToArray();
        }

        /// A song's file: kept once downloaded (a resubmission is a new file).
        static string File(string name)
        {
            string path = Path.Combine(Folder, name);
            if (System.IO.File.Exists(path)) return System.IO.File.ReadAllText(path, Encoding.UTF8);
            string text = Get(Repo + "raw-lyrics/" + name);
            if (string.IsNullOrEmpty(text)) return null;
            Directory.CreateDirectory(Folder);
            System.IO.File.WriteAllText(path, text, new UTF8Encoding(false));
            return text;
        }

        static string Get(string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "WinNotch/1.0";
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            request.Timeout = 10000;
            request.ReadWriteTimeout = 15000;
            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    return reader.ReadToEnd();
            }
            catch (WebException e)
            {
                Program.Log("lyrics: AMLL: " + e.Message);
                return null;
            }
        }

        // MARK: TTML

        const string MetaNs = "http://www.w3.org/ns/ttml#metadata";

        public static LyricLine[] Parse(string ttml)
        {
            var doc = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using (var reader = XmlReader.Create(new StringReader(ttml), settings)) doc.Load(reader);

            // Which voices are groups (a chorus): those aren't the other singer of a duet.
            var groups = new HashSet<string>();
            foreach (XmlElement agent in doc.GetElementsByTagName("agent", MetaNs))
                if (agent.GetAttribute("type") == "group") groups.Add(agent.GetAttribute("id", "http://www.w3.org/XML/1998/namespace"));

            var lines = new List<LyricLine>();
            string lead = null;
            // By name alone: some files put the lines in no namespace (<div xmlns="">).
            foreach (XmlElement p in doc.GetElementsByTagName("p"))
            {
                var words = new List<LyricWord>();
                var backing = new List<LyricWord>();
                string translation = null;
                foreach (XmlNode node in p.ChildNodes) Collect(node, words, backing, ref translation);
                Tidy(words, false);
                Tidy(backing, true);
                if (words.Count == 0 && backing.Count == 0) continue;
                double begin = Clock(p.GetAttribute("begin")), end = Clock(p.GetAttribute("end"));
                var first = words.Count > 0 ? words : backing;
                if (double.IsNaN(begin)) begin = first[0].Start;
                if (double.IsNaN(end)) end = first[first.Count - 1].End;
                string voice = p.GetAttribute("agent", MetaNs);
                if (lead == null && voice.Length > 0 && !groups.Contains(voice)) lead = voice;
                var line = new LyricLine
                {
                    Time = begin,
                    End = double.IsNaN(end) ? 0 : end,
                    Text = Join(words.Count > 0 ? words : backing),
                    Words = words.Count > 0 ? words.ToArray() : backing.ToArray(),
                    Background = words.Count > 0 && backing.Count > 0 ? backing.ToArray() : null,
                    Translation = string.IsNullOrEmpty(translation) ? null : translation,
                    Duet = voice.Length > 0 && lead != null && voice != lead && !groups.Contains(voice),
                };
                // Words without times of their own take the line's.
                foreach (var list in new[] { line.Words, line.Background })
                    if (list != null)
                        foreach (var w in list)
                        {
                            if (double.IsNaN(w.Start)) w.Start = begin;
                            if (double.IsNaN(w.End)) w.End = Math.Max(w.Start, line.End);
                        }
                lines.Add(line);
            }
            lines.Sort((a, b) => a.Time.CompareTo(b.Time));
            return lines.Count > 0 ? lines.ToArray() : null;
        }

        static void Collect(XmlNode node, List<LyricWord> words, List<LyricWord> backing, ref string translation)
        {
            if (node.NodeType == XmlNodeType.Text || node.NodeType == XmlNodeType.Whitespace || node.NodeType == XmlNodeType.SignificantWhitespace)
            {
                string text = node.Value;
                if (text.Trim().Length == 0)
                {
                    // The space between two words belongs to the first.
                    if (words.Count > 0 && !words[words.Count - 1].Text.EndsWith(" ")) words[words.Count - 1].Text += " ";
                }
                else words.Add(new LyricWord { Start = double.NaN, End = double.NaN, Text = text });
                return;
            }
            var span = node as XmlElement;
            if (span == null) return;
            string role = span.GetAttribute("role", MetaNs);
            if (role == "x-translation") { if (translation == null) translation = span.InnerText.Trim(); return; }
            if (role == "x-roman" || role.StartsWith("x-roman")) return;
            if (role == "x-bg")
            {
                string none = null;
                foreach (XmlNode child in span.ChildNodes) Collect(child, backing, backing, ref none);
                return;
            }
            if (span.HasAttribute("begin"))
            {
                words.Add(new LyricWord { Start = Clock(span.GetAttribute("begin")), End = Clock(span.GetAttribute("end")), Text = span.InnerText });
                return;
            }
            foreach (XmlNode child in span.ChildNodes) Collect(child, words, backing, ref translation);
        }

        static readonly Regex Spaces = new Regex(@"\s+");

        /// Runs of white space made single spaces, none at the ends; the backing vocals' brackets
        /// dropped (they're shown apart anyway).
        static void Tidy(List<LyricWord> words, bool backing)
        {
            foreach (var w in words) w.Text = Spaces.Replace(w.Text, " ");
            while (words.Count > 0 && words[0].Text.Trim().Length == 0) words.RemoveAt(0);
            while (words.Count > 0 && words[words.Count - 1].Text.Trim().Length == 0) words.RemoveAt(words.Count - 1);
            if (words.Count == 0) return;
            words[0].Text = words[0].Text.TrimStart();
            words[words.Count - 1].Text = words[words.Count - 1].Text.TrimEnd();
            if (backing)
            {
                var a = words[0];
                if (a.Text.StartsWith("(") || a.Text.StartsWith("（")) a.Text = a.Text.Substring(1);
                var z = words[words.Count - 1];
                if (z.Text.EndsWith(")") || z.Text.EndsWith("）")) z.Text = z.Text.Substring(0, z.Text.Length - 1);
                words.RemoveAll(w => w.Text.Length == 0);
            }
        }

        static string Join(List<LyricWord> words)
        {
            var b = new StringBuilder();
            foreach (var w in words) b.Append(w.Text);
            return b.ToString().Trim();
        }

        /// "12.345", "1:02.345", "01:02:03.4", "12.3s": seconds; NaN if there's none.
        static double Clock(string value)
        {
            if (string.IsNullOrEmpty(value)) return double.NaN;
            string v = value.Trim();
            if (v.EndsWith("ms")) { double ms; return double.TryParse(v.Substring(0, v.Length - 2), NumberStyles.Float, CultureInfo.InvariantCulture, out ms) ? ms / 1000 : double.NaN; }
            if (v.EndsWith("s")) v = v.Substring(0, v.Length - 1);
            double t = 0;
            foreach (string part in v.Split(':'))
            {
                double x;
                if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return double.NaN;
                t = t * 60 + x;
            }
            return t;
        }
    }
}
