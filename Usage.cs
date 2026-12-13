// How much of the week's limit Codex and Claude Code have used, for the two rings in the notch.
//
//   * Codex writes its limits into every session it records (%USERPROFILE%\.codex\sessions\
//     yyyy\mm\dd\rollout-*.jsonl, "rate_limits" on its token counts): the weekly window is the
//     one 10080 minutes long. Read from the newest sessions, at most every half minute.
//   * Claude Code keeps no limits on disk, but sends them back with every reply: while its ring
//     is on, WinNotch asks it "hi" in the background every few minutes (see Ask) and keeps the
//     figures in %LOCALAPPDATA%\WinNotch\claude-usage.json.
//     It also hands them to a status line command, which updates between asks. When
//     you tick its ring and Claude Code has no status line yet, WinNotch becomes it
//     (`WinNotch.exe --status-line`, see AgentHook.InstallStatusLine): each time Claude Code
//     updates it, the 5-hour and 7-day figures are kept in %LOCALAPPDATA%\WinNotch\
//     claude-usage.json (numbers only), and it prints a short line back. Petoken's status line
//     keeps the same figures in its own folder, so with that one in place it's read instead.
//
//   * Gemini in Antigravity: while Antigravity runs, its local service says how much of the
//     weekly limit is left (see ReadGemini); the last answer is kept for when it's closed.
//
// Once a window's reset time has passed, a new week has begun whose use isn't known yet: the
// ring shows a dash until Codex or Claude Code next reports.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace WinNotch
{
    static class AgentUsage
    {
        public const string StatusArg = "--status-line";

        static string Home { get { return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); } }
        static string LocalData { get { return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); } }
        static string CodexSessions { get { return Path.Combine(Home, @".codex\sessions"); } }
        internal static string ClaudeFile { get { return Path.Combine(LocalData, @"WinNotch\claude-usage.json"); } }
        static string PetokenDir { get { return Path.Combine(LocalData, @"CodexWisp\claude-status"); } }

        public static bool CodexInstalled { get { return Directory.Exists(CodexSessions); } }

        /// This week's share used, 0..1; NaN while unknown.
        public static volatile float CodexWeek = float.NaN, ClaudeWeek = float.NaN, GeminiWeek = float.NaN;

        static int busy;
        static double lastAt = double.NegativeInfinity;

        /// Reads both again in the background if the last read is older than maxAge seconds.
        public static void Refresh(double maxAge)
        {
            double now = Environment.TickCount / 1000.0;
            if (now - lastAt < maxAge && !double.IsInfinity(lastAt)) return;
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            lastAt = now;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    if (Program.Script != null)
                    {
                        // Playing a script: made-up figures, never yours.
                        CodexWeek = 0.42f;
                        ClaudeWeek = 0.67f;
                        GeminiWeek = 0.23f;
                        return;
                    }
                    CodexWeek = ReadCodex();
                    ClaudeWeek = ReadClaude();
                    if (AntigravityInstalled) GeminiWeek = ReadGemini();
                }
                catch (Exception e) { Program.Log("usage: " + e.Message); }
                finally { Interlocked.Exchange(ref busy, 0); }
            });
        }

        // MARK: Codex

        static float ReadCodex()
        {
            if (!CodexInstalled) return float.NaN;
            // The sessions of the last eight days, newest first.
            var files = new List<FileInfo>();
            for (int d = 0; d <= 8; d++)
            {
                var day = DateTime.Now.AddDays(-d);
                var dir = new DirectoryInfo(Path.Combine(CodexSessions, day.ToString("yyyy", CultureInfo.InvariantCulture),
                    day.ToString("MM", CultureInfo.InvariantCulture), day.ToString("dd", CultureInfo.InvariantCulture)));
                try { if (dir.Exists) files.AddRange(dir.GetFiles("*.jsonl")); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            files.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            for (int i = 0; i < files.Count && i < 12; i++)
            {
                float week = CodexWeekIn(files[i].FullName);
                if (!float.IsNaN(week)) return week;
            }
            return float.NaN;
        }

        /// The weekly figure from the last line of a session that has one, or NaN.
        static float CodexWeekIn(string path)
        {
            string tail;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long start = Math.Max(0, stream.Length - 512 * 1024);
                    stream.Position = start;
                    var bytes = new byte[stream.Length - start];
                    int read = 0;
                    while (read < bytes.Length)
                    {
                        int n = stream.Read(bytes, read, bytes.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    tail = Encoding.UTF8.GetString(bytes, 0, read);
                }
            }
            catch (IOException) { return float.NaN; }
            catch (UnauthorizedAccessException) { return float.NaN; }

            string[] lines = tail.Split('\n');
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string line = lines[i];
                if (line.IndexOf("\"rate_limits\":{", StringComparison.Ordinal) < 0) continue;
                Dictionary<string, object> entry;
                try { entry = json.DeserializeObject(line) as Dictionary<string, object>; }
                catch { continue; } // the first line of the tail, cut in half
                var limits = Find(entry, "rate_limits", 3) as Dictionary<string, object>;
                if (limits == null) continue;
                string id = limits.ContainsKey("limit_id") ? limits["limit_id"] as string : null;
                if (id != null && id != "codex") continue; // another model's own limit
                foreach (string key in new[] { "secondary", "primary" })
                {
                    var window = Child(limits, key);
                    double minutes = Number(window, "window_minutes");
                    if (double.IsNaN(minutes) || minutes < 7 * 24 * 60 - 1) continue;
                    return Share(Number(window, "used_percent"), Number(window, "resets_at"));
                }
            }
            return float.NaN;
        }

        // MARK: Claude Code

        static float ReadClaude()
        {
            var candidates = new List<string> { ClaudeFile };
            try { if (Directory.Exists(PetokenDir)) candidates.AddRange(Directory.GetFiles(PetokenDir, "*.json")); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            var json = new JavaScriptSerializer();
            double newest = double.NegativeInfinity;
            float week = float.NaN;
            foreach (string path in candidates)
            {
                Dictionary<string, object> o;
                try
                {
                    if (!File.Exists(path)) continue;
                    o = json.DeserializeObject(File.ReadAllText(path, Encoding.UTF8).TrimStart('﻿')) as Dictionary<string, object>;
                }
                catch { continue; }
                double written = Number(o, "written_at");
                var window = Child(o, "seven_day");
                if (window == null || double.IsNaN(written) || written <= newest) continue;
                float share = Share(Number(window, "used_percentage"), Number(window, "resets_at"));
                if (float.IsNaN(share)) continue;
                newest = written;
                week = share;
            }
            return week;
        }

        /// `WinNotch.exe --status-line`, run by Claude Code with its state on stdin: keeps the
        /// usage figures and prints the line Claude Code shows. Never fails: exit code 0.
        public static int RunStatusLine()
        {
            var line = new List<string>();
            try
            {
                string input = null;
                var reader = new Thread(() =>
                {
                    try { using (var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false))) input = stdin.ReadToEnd(); }
                    catch { }
                }) { IsBackground = true };
                reader.Start();
                if (reader.Join(3000) && !string.IsNullOrEmpty(input))
                {
                    var o = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(input) as Dictionary<string, object>;
                    var limits = Child(o, "rate_limits");
                    var fiveHour = Child(limits, "five_hour");
                    var sevenDay = Child(limits, "seven_day");
                    if (sevenDay != null) Keep(fiveHour, sevenDay);

                    var model = Child(o, "model");
                    string name = model != null && model.ContainsKey("display_name") ? model["display_name"] as string : null;
                    if (!string.IsNullOrEmpty(name)) line.Add(name);
                    double context = Number(Child(o, "context_window"), "used_percentage");
                    if (!double.IsNaN(context)) line.Add("ctx " + Whole(context));
                    double five = Number(fiveHour, "used_percentage");
                    if (!double.IsNaN(five)) line.Add("5h " + Whole(five));
                    double seven = Number(sevenDay, "used_percentage");
                    if (!double.IsNaN(seven)) line.Add("week " + Whole(seven));
                }
            }
            catch { }
            try
            {
                using (var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)))
                    stdout.Write(string.Join(" · ", line.ToArray()));
            }
            catch { }
            return 0;
        }

        static string Whole(double percent) { return Math.Round(percent).ToString(CultureInfo.InvariantCulture) + "%"; }

        /// Writes the two windows (numbers only) for the notch to read.
        static void Keep(Dictionary<string, object> fiveHour, Dictionary<string, object> sevenDay)
        {
            Func<Dictionary<string, object>, string> window = w =>
            {
                double used = Number(w, "used_percentage"), resets = Number(w, "resets_at");
                if (double.IsNaN(used) || double.IsNaN(resets)) return "null";
                return "{\"used_percentage\":" + used.ToString("R", CultureInfo.InvariantCulture)
                    + ",\"resets_at\":" + resets.ToString("R", CultureInfo.InvariantCulture) + "}";
            };
            long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            string text = "{\"written_at\":" + now + ",\"five_hour\":" + window(fiveHour) + ",\"seven_day\":" + window(sevenDay) + "}\n";
            Directory.CreateDirectory(Path.GetDirectoryName(ClaudeFile));
            // Several sessions can update at once: each writes its own temporary file.
            string temp = ClaudeFile + "." + System.Diagnostics.Process.GetCurrentProcess().Id + ".tmp";
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            try
            {
                if (File.Exists(ClaudeFile)) File.Replace(temp, ClaudeFile, null);
                else File.Move(temp, ClaudeFile);
            }
            catch { try { File.Delete(temp); } catch { } }
        }

        // MARK: Gemini, in Antigravity

        static string AntigravityDir { get { return Path.Combine(Home, @".gemini\antigravity"); } }
        static string GeminiFile { get { return Path.Combine(LocalData, @"WinNotch\gemini-usage.json"); } }

        public static bool AntigravityInstalled { get { return Directory.Exists(AntigravityDir); } }

        /// While Antigravity runs, its own service on this computer tells the weekly limit (the
        /// port and the key it expects are in ~/.gemini/antigravity/daemon/hub_*.json; nothing
        /// leaves the computer). Kept on disk for when it's closed.
        static float ReadGemini()
        {
            try { AskAntigravity(); }
            catch (Exception e) { Program.Log("usage: asking Antigravity: " + e.Message); }
            try
            {
                if (!File.Exists(GeminiFile)) return float.NaN;
                var o = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(GeminiFile, Encoding.UTF8)) as Dictionary<string, object>;
                return Share(Number(o, "used_percentage"), Number(o, "resets_at"));
            }
            catch { return float.NaN; }
        }

        static void AskAntigravity()
        {
            var daemon = new DirectoryInfo(Path.Combine(AntigravityDir, "daemon"));
            if (!daemon.Exists) return;
            var hubs = daemon.GetFiles("hub_*.json");
            if (hubs.Length == 0) return;
            Array.Sort(hubs, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var hub = json.DeserializeObject(File.ReadAllText(hubs[0].FullName, Encoding.UTF8)) as Dictionary<string, object>;
            double pid = Number(hub, "pid"), port = Number(hub, "httpPort");
            object token;
            if (double.IsNaN(pid) || double.IsNaN(port) || hub == null || !hub.TryGetValue("csrfToken", out token) || !(token is string)) return;
            // Closed: the file stays behind; don't knock on a port someone else may have now.
            try { using (var p = System.Diagnostics.Process.GetProcessById((int)pid)) if (p.HasExited) return; }
            catch (ArgumentException) { return; }

            var request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(
                "http://127.0.0.1:" + (int)port + "/exa.language_server_pb.LanguageServerService/RetrieveUserQuotaSummary");
            request.Method = "POST";
            request.ContentType = "application/json";
            request.Proxy = null;
            request.Timeout = request.ReadWriteTimeout = 8000;
            request.Headers["X-Codeium-Csrf-Token"] = (string)token;
            request.Headers["Connect-Protocol-Version"] = "1";
            var body = Encoding.UTF8.GetBytes("{}");
            using (var stream = request.GetRequestStream()) stream.Write(body, 0, body.Length);
            string text;
            using (var response = request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                text = reader.ReadToEnd();

            // {"response":{"groups":[{"buckets":[{"window":"weekly","remainingFraction":0.98,
            // "resetTime":"2026-12-15T07:11:34Z"}]}]}}: the most used weekly bucket.
            var summary = Child(json.DeserializeObject(text) as Dictionary<string, object>, "response");
            var buckets = new List<Dictionary<string, object>>();
            object groups;
            if (summary != null && summary.TryGetValue("groups", out groups) && groups is object[])
                foreach (object group in (object[])groups) AddBuckets(group as Dictionary<string, object>, buckets);
            AddBuckets(summary, buckets);
            double used = double.NaN, resets = double.NaN;
            foreach (var bucket in buckets)
            {
                object window, id;
                bool weekly = (bucket.TryGetValue("window", out window) && "weekly".Equals(window as string, StringComparison.OrdinalIgnoreCase))
                    || (bucket.TryGetValue("bucketId", out id) && (id as string ?? "").IndexOf("week", StringComparison.OrdinalIgnoreCase) >= 0);
                double remaining = Number(bucket, "remainingFraction");
                if (!weekly || double.IsNaN(remaining)) continue;
                double share = 1 - remaining;
                if (!double.IsNaN(used) && share <= used) continue;
                used = share;
                object reset;
                DateTime at;
                resets = bucket.TryGetValue("resetTime", out reset) && reset is string
                    && DateTime.TryParse((string)reset, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out at)
                    ? (at - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds : double.NaN;
            }
            if (double.IsNaN(used)) return;
            long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            string kept = "{\"written_at\":" + now + ",\"used_percentage\":" + (Math.Round(used * 1000) / 10).ToString("R", CultureInfo.InvariantCulture)
                + ",\"resets_at\":" + (double.IsNaN(resets) ? "null" : ((long)resets).ToString(CultureInfo.InvariantCulture)) + "}\n";
            Directory.CreateDirectory(Path.GetDirectoryName(GeminiFile));
            File.WriteAllText(GeminiFile, kept, new UTF8Encoding(false));
        }

        static void AddBuckets(Dictionary<string, object> o, List<Dictionary<string, object>> into)
        {
            object list;
            if (o == null || !o.TryGetValue("buckets", out list) || !(list is object[])) return;
            foreach (object bucket in (object[])list)
                if (bucket is Dictionary<string, object>) into.Add((Dictionary<string, object>)bucket);
        }

        // MARK: Asking Claude Code

        /// How often to ask while the ring is on: a long task moves the week along within minutes.
        const double AskEvery = 4 * 60;
        const int AskTimeout = 90 * 1000;

        static int asking;
        static DateTime askedAt = DateTime.MinValue;

        /// claude.exe from the native installer, or the first one on PATH; null if none.
        internal static string ClaudeExe
        {
            get
            {
                string local = Path.Combine(Home, @".local\bin\claude.exe");
                if (File.Exists(local)) return local;
                string path = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (string dir in path.Split(';'))
                {
                    try
                    {
                        string exe = Path.Combine(dir.Trim().Trim('"'), "claude.exe");
                        if (dir.Trim().Length > 0 && File.Exists(exe)) return exe;
                    }
                    catch (ArgumentException) { }
                }
                return null;
            }
        }

        /// Every few minutes (or now), sends Claude Code one tiny message in the background and
        /// keeps the limits that come back with the reply. Claude Code signs itself in and
        /// renews its own login; WinNotch never sees it. Each one costs a few hundred tokens of
        /// the smallest model, keeps no session and runs no hooks, tools or MCP servers.
        public static void Ask(bool now)
        {
            if (Program.Script != null) return;
            if (!now && (DateTime.UtcNow - askedAt).TotalSeconds < AskEvery) return;
            if (Interlocked.Exchange(ref asking, 1) == 1) return;
            askedAt = DateTime.UtcNow;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    if (AskClaude()) ClaudeWeek = ReadClaude();
                }
                catch (Exception e) { Program.Log("usage: asking Claude Code: " + e.Message); }
                finally { Interlocked.Exchange(ref asking, 0); }
            });
        }

        static bool AskClaude()
        {
            string exe = ClaudeExe;
            if (exe == null) return false;
            // An empty folder of its own: no project, no CLAUDE.md, nothing to read.
            string dir = Path.Combine(LocalData, @"WinNotch\ask");
            Directory.CreateDirectory(dir);

            var info = new System.Diagnostics.ProcessStartInfo(exe,
                "-p hi --model haiku --system-prompt \"Reply with one word.\" --tools \"\" --strict-mcp-config"
                + " --setting-sources \"\" --disable-slash-commands --no-session-persistence --max-turns 1"
                + " --output-format stream-json --verbose")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = dir,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
            };
            // Not a session inside another one.
            var inherited = new List<string>();
            foreach (DictionaryEntry pair in info.EnvironmentVariables) inherited.Add((string)pair.Key);
            foreach (string key in inherited)
                if (key.StartsWith("CLAUDECODE", StringComparison.OrdinalIgnoreCase)
                    || key.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase))
                    info.EnvironmentVariables.Remove(key);

            Dictionary<string, object> windows = null;
            using (var process = System.Diagnostics.Process.Start(info))
            {
                process.StandardInput.Close();
                process.ErrorDataReceived += delegate { };
                process.BeginErrorReadLine();
                var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var reader = new Thread(() =>
                {
                    try
                    {
                        string line;
                        while ((line = process.StandardOutput.ReadLine()) != null)
                        {
                            if (windows != null || line.IndexOf("\"rate_limit_event\"", StringComparison.Ordinal) < 0) continue;
                            try
                            {
                                var o = json.DeserializeObject(line) as Dictionary<string, object>;
                                windows = Child(Child(o, "rate_limit_info"), "unifiedWindows");
                            }
                            catch { }
                        }
                    }
                    catch { }
                }) { IsBackground = true };
                reader.Start();
                if (!process.WaitForExit(AskTimeout))
                {
                    try { process.Kill(); } catch { }
                    Program.Log("usage: Claude Code didn't answer in time");
                }
                reader.Join(5000);
            }
            var sevenDay = Percentages(Child(windows, "seven_day"));
            if (sevenDay == null) return false;
            Keep(Percentages(Child(windows, "five_hour")), sevenDay);
            return true;
        }

        /// {utilization: 0..1, resetsAt} as the status line's {used_percentage, resets_at}.
        static Dictionary<string, object> Percentages(Dictionary<string, object> window)
        {
            double used = Number(window, "utilization"), resets = Number(window, "resetsAt");
            if (double.IsNaN(used)) return null;
            return new Dictionary<string, object> { { "used_percentage", used * 100 }, { "resets_at", resets } };
        }

        // MARK: JSON

        /// used (percent) as a share; NaN if unknown, or if that window has since reset.
        static float Share(double usedPercent, double resetsAt)
        {
            if (double.IsNaN(usedPercent)) return float.NaN;
            double now = (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            if (!double.IsNaN(resetsAt) && resetsAt <= now) return float.NaN;
            return (float)Math.Max(0, Math.Min(1, usedPercent / 100));
        }

        static Dictionary<string, object> Child(Dictionary<string, object> o, string key)
        {
            object value;
            return o != null && o.TryGetValue(key, out value) ? value as Dictionary<string, object> : null;
        }

        static double Number(Dictionary<string, object> o, string key)
        {
            object value;
            if (o == null || !o.TryGetValue(key, out value) || value == null || value is bool || value is string) return double.NaN;
            try { return Convert.ToDouble(value, CultureInfo.InvariantCulture); }
            catch { return double.NaN; }
        }

        /// The value under key at most depth objects down.
        static object Find(Dictionary<string, object> o, string key, int depth)
        {
            if (o == null) return null;
            object value;
            if (o.TryGetValue(key, out value)) return value;
            if (depth <= 0) return null;
            foreach (var child in o.Values)
            {
                var found = Find(child as Dictionary<string, object>, key, depth - 1);
                if (found != null) return found;
            }
            return null;
        }
    }
}
