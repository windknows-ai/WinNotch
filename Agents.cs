// Claude Code and Codex at work: while one is working on something, a small group at the left of
// the header shows it (a turning ring, the app, the project), and when it's done the notch says
// so, unless you're looking at that app anyway. On a computer with neither, none of this exists.
//
// Both keep a transcript of each session as JSON lines, written as they go:
//   * Claude Code: %USERPROFILE%\.claude\projects\<project>\<session>.jsonl. A turn has ended
//     when the assistant's last message stopped with "end_turn" (or the stop hooks ran); a prompt,
//     a tool's result or a message still going means it's working.
//   * Codex: %USERPROFILE%\.codex\sessions\yyyy\mm\dd\rollout-*.jsonl, with task_started and
//     task_complete events around each turn, and an event when it asks to run something.
// Only the files' ends are read, when they change (a FileSystemWatcher), and nothing leaves the
// computer.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace WinNotch
{
    enum AgentState { Idle, Working, Waiting, Done }

    sealed class AgentSession
    {
        public string Path;
        public string App;      // "Claude" or "Codex"
        public string Project;  // the folder it works in, by name
        public AgentState State;
        public DateTime Touched; // when its file last changed
        public long Length = -1; // its file's size when last read
        public DateTime Since;   // when it entered this state
        public string Task;      // what it was asked, the latest prompt
        public string Step;      // what it's doing (the latest tool it used)
        public DateTime? TurnStart;
        public DateTime? WaitAt; // waiting because a hook said so, since then
        public string WaitFor;   // what for (the tool it asks to use)

        public AgentSession Copy() { return (AgentSession)MemberwiseClone(); }
    }

    sealed class AgentWatcher
    {
        /// A session whose state changed, and the state it was in before.
        public event Action<AgentSession, AgentState> Changed;

        public bool HasClaude { get; private set; }
        public bool HasCodex { get; private set; }

        readonly Dictionary<string, AgentSession> sessions = new Dictionary<string, AgentSession>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly object gate = new object();
        readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        System.Threading.Timer timer;
        Action<Action> post;
        int ticking;

        /// A session that hasn't written anything for this long has stopped, whatever it said last.
        static readonly TimeSpan Abandoned = TimeSpan.FromMinutes(20);

        static string Home { get { return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); } }
        static string ClaudeDir { get { return System.IO.Path.Combine(Home, @".claude\projects"); } }
        static string CodexDir { get { return System.IO.Path.Combine(Home, @".codex\sessions"); } }

        /// Whether either is installed (checked without starting anything).
        public static bool Installed { get { return Directory.Exists(ClaudeDir) || Directory.Exists(CodexDir); } }

        public void Start(Action<Action> post)
        {
            this.post = post;
            FindApps();
            Program.Log("agents: " + (HasClaude ? "Claude Code" : "") + (HasClaude && HasCodex ? ", " : "") + (HasCodex ? "Codex" : "") + (HasClaude || HasCodex ? "" : "none installed"));
            timer = new System.Threading.Timer(delegate { Tick(); }, null, 400, 400);
        }

        /// Starts watching whichever has appeared (installed, or run for the first time, since).
        void FindApps()
        {
            if (!HasClaude && Directory.Exists(ClaudeDir)) { HasClaude = true; Watch(ClaudeDir); }
            if (!HasCodex && Directory.Exists(CodexDir)) { HasCodex = true; Watch(CodexDir); }
        }

        int ticks;

        public void Stop()
        {
            foreach (var w in watchers) { try { w.EnableRaisingEvents = false; w.Dispose(); } catch { } }
            watchers.Clear();
            if (timer != null) { timer.Dispose(); timer = null; }
        }

        void Watch(string dir)
        {
            try
            {
                var w = new FileSystemWatcher(dir, "*.jsonl")
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                    InternalBufferSize = 64 * 1024,
                };
                FileSystemEventHandler queue = (s, e) => Queue(e.FullPath);
                w.Changed += queue;
                w.Created += queue;
                w.EnableRaisingEvents = true;
                watchers.Add(w);
            }
            catch (Exception e) { Program.Log("agents: can't watch " + dir + ": " + e.Message); }
            Recall(dir);
        }

        /// The sessions that wrote recently, read once at the start: one in the middle of a long
        /// command writes nothing until it ends, and would go unseen until then.
        void Recall(string dir)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    // Codex keeps a file's time from when it was made, however long it goes on
                    // writing: those of the last two days, and their last lines tell.
                    var since = DateTime.UtcNow - (dir == CodexDir ? TimeSpan.FromDays(2) : Abandoned);
                    foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*.jsonl", SearchOption.AllDirectories))
                        if (file.LastWriteTimeUtc > since) Queue(file.FullName);
                }
                catch (Exception e) { Program.Log("agents: can't look through " + dir + ": " + e.Message); }
            });
        }

        void Queue(string path)
        {
            // Subagents write their own transcripts: the session they belong to says it all, but
            // while they work, it's alive (<session>\subagents\agent-*.jsonl beside <session>.jsonl).
            int sub = path.IndexOf(@"\subagents\", StringComparison.OrdinalIgnoreCase);
            if (sub >= 0)
            {
                string parent = path.Substring(0, sub) + ".jsonl";
                AgentSession session;
                lock (gate) if (sessions.TryGetValue(parent, out session)) session.Touched = DateTime.UtcNow;
                return;
            }
            lock (gate) pending.Add(path);
        }

        void Tick()
        {
            if (Interlocked.Exchange(ref ticking, 1) == 1) return;
            try
            {
                if (++ticks % 150 == 0 && !(HasClaude && HasCodex)) FindApps(); // once a minute
                string[] paths;
                lock (gate)
                {
                    paths = new string[pending.Count];
                    pending.CopyTo(paths);
                    pending.Clear();
                }
                foreach (string path in paths) Read(path);

                // Gone quiet in the middle of a turn (closed, crashed): stopped.
                var now = DateTime.UtcNow;
                List<AgentSession> quiet = null;
                lock (gate)
                    foreach (var session in sessions.Values)
                        if ((session.State == AgentState.Working || session.State == AgentState.Waiting)
                            && now - session.Touched > (session.WaitAt.HasValue ? TimeSpan.FromHours(2) : Abandoned))
                            (quiet ?? (quiet = new List<AgentSession>())).Add(session);
                if (quiet != null) foreach (var session in quiet) Set(session, AgentState.Idle);
            }
            catch (Exception e) { Program.Log("agents: " + e.Message); }
            finally { Interlocked.Exchange(ref ticking, 0); }
        }

        void Read(string path)
        {
            bool codex = path.StartsWith(CodexDir, StringComparison.OrdinalIgnoreCase);
            string cwd = null, by = null;
            DateTime? at = null;
            AgentState state = AgentState.Working; // written to, and nothing in its end says otherwise
            List<string> lines = null;
            foreach (int bytes in new[] { 256 * 1024, 4 * 1024 * 1024 })
            {
                lines = Tail(path, bytes);
                if (lines == null) return;
                bool decided;
                state = codex ? CodexState(lines, out cwd, out decided) : ClaudeState(lines, out cwd, out decided, out by, out at);
                if (decided || lines.Count == 0 || lines.Count > 400) break;
            }
            string task, step;
            DateTime? turnStart;
            if (codex) CodexDetails(lines, out task, out step, out turnStart);
            else ClaudeDetails(lines, out task, out step, out turnStart);
            AgentSession session;
            lock (gate)
            {
                if (!sessions.TryGetValue(path, out session))
                {
                    // A session seen for the first time: only news if it's working now.
                    session = new AgentSession { Path = path, App = codex ? "Codex" : "Claude", State = AgentState.Idle, Since = DateTime.UtcNow };
                    sessions[path] = session;
                }
                // When it really last wrote: a session read late (at the start) has been quiet since.
                // Codex keeps its file's time from when it was made, so the size and the time in
                // its last line say more.
                var now = DateTime.UtcNow;
                DateTime written;
                long length = -1;
                try { var info = new FileInfo(path); written = info.LastWriteTimeUtc; length = info.Length; }
                catch { written = now; }
                if (session.Length >= 0 && length != session.Length) written = now;
                session.Length = length;
                DateTime? stamped = LastStamp(lines);
                if (stamped.HasValue && stamped.Value > written) written = stamped.Value;
                if (written > now) written = now;
                if (written > session.Touched) session.Touched = written;
                // Seen for the first time, and long quiet: not at work, whatever its end says.
                if (session.State == AgentState.Idle && now - session.Touched > Abandoned) return;
                if (!string.IsNullOrEmpty(cwd)) session.Project = System.IO.Path.GetFileName(cwd.TrimEnd('\\', '/'));
                if (session.Project == null) session.Project = "";
                if (task != null) { session.Task = task; session.TurnStart = turnStart; }
                if (step != null) session.Step = step;
                // Waiting because a hook said so: until the transcript moves on past that moment
                // (the tool's result, an interruption, the end of the turn). The tool call
                // itself may be written just after the hook ran: that doesn't count.
                if (session.State == AgentState.Waiting && session.WaitAt.HasValue && !codex)
                {
                    bool moved = (by == "user" || by == "system") && (!at.HasValue || at.Value > session.WaitAt.Value.AddSeconds(-0.3));
                    if (!moved) return;
                }
            }
            // A turn that ends before it was ever seen working isn't news.
            if (state == AgentState.Done && session.State == AgentState.Idle) return;
            Set(session, state);
        }

        /// From a Claude Code hook (see AgentHook), on the UI thread.
        public void OnHook(string hookEvent, string kind, string tool, string transcript, string cwd, string step, DateTime started)
        {
            bool waits = hookEvent == "PermissionRequest"
                || (hookEvent == "Notification" && (kind == "permission_prompt" || kind.StartsWith("elicitation", StringComparison.Ordinal)))
                || (hookEvent == "PreToolUse" && (tool == "AskUserQuestion" || tool == "ExitPlanMode"));
            Program.Log("agents: hook " + hookEvent + (kind.Length > 0 ? " " + kind : "") + (tool.Length > 0 ? " " + tool : ""));
            if (!waits || transcript.Length == 0) return;
            string path;
            try { path = System.IO.Path.GetFullPath(transcript); }
            catch { return; }
            AgentSession session;
            lock (gate)
            {
                if (!sessions.TryGetValue(path, out session))
                {
                    session = new AgentSession { Path = path, App = "Claude", State = AgentState.Idle, Since = DateTime.UtcNow, Project = "" };
                    sessions[path] = session;
                }
                if (cwd.Length > 0) session.Project = System.IO.Path.GetFileName(cwd.TrimEnd('\\', '/'));
                session.Touched = DateTime.UtcNow;
                if (session.State == AgentState.Waiting && session.WaitAt.HasValue) { if (step.Length > 0) session.WaitFor = step; return; }
                session.WaitAt = started;
                session.WaitFor = step.Length > 0 ? step : tool;
            }
            Set(session, AgentState.Waiting);
        }

        void Set(AgentSession session, AgentState state)
        {
            AgentState before;
            lock (gate)
            {
                before = session.State;
                if (before == state) return;
                session.State = state;
                session.Since = DateTime.UtcNow;
                if (state != AgentState.Waiting) { session.WaitAt = null; session.WaitFor = null; }
            }
            Program.Log("agents: " + session.App + " " + before + " -> " + state);
            post(() => { if (Changed != null) Changed(session, before); });
        }

        /// The sessions working or waiting right now, the latest first.
        public List<AgentSession> Busy()
        {
            var result = new List<AgentSession>();
            lock (gate)
                foreach (var session in sessions.Values)
                    if (session.State == AgentState.Working || session.State == AgentState.Waiting) result.Add(session);
            result.Sort(Latest);
            return result;
        }

        /// Those waiting for you first, then the latest.
        static int Latest(AgentSession a, AgentSession b)
        {
            bool aw = a.State == AgentState.Waiting, bw = b.State == AgentState.Waiting;
            if (aw != bw) return aw ? -1 : 1;
            return b.Since.CompareTo(a.Since);
        }

        /// --tour agents: made-up sessions, for videos and testing the page.
        public void AddDemo(bool allWorking = false)
        {
            var now = DateTime.UtcNow;
            var demo = new[]
            {
                new AgentSession { Path = "demo:1", App = "Claude", Project = "notch-app", State = AgentState.Working, Since = now, TurnStart = now.AddMinutes(-4),
                    Task = "Add a page that lists every session at work", Step = "Editing Agents.cs" },
                new AgentSession { Path = "demo:2", App = "Codex", Project = "api-server", State = AgentState.Waiting, Since = now.AddSeconds(-1), TurnStart = now.AddMinutes(-9),
                    Task = "Move the users table to the new schema", WaitAt = now, WaitFor = "$ npm run migrate" },
                new AgentSession { Path = "demo:3", App = "Claude", Project = "website", State = AgentState.Done, Since = now.AddMinutes(-2), TurnStart = now.AddMinutes(-7),
                    Task = "Fix the broken links on the docs page", Step = "Writing" },
            };
            if (allWorking)
            {
                demo[1].State = AgentState.Working; demo[1].WaitAt = null; demo[1].WaitFor = null; demo[1].Step = "Writing the migration";
                demo[2].State = AgentState.Working; demo[2].Since = now.AddSeconds(-40); demo[2].Step = "Editing docs/links.md";
            }
            lock (gate)
                foreach (var session in demo) { session.Touched = now; sessions[session.Path] = session; }
        }

        /// Playing a script: a made-up session moves on, as if its transcript said so.
        public void DemoSet(string path, AgentState state, string waitFor)
        {
            AgentSession session;
            AgentState before;
            var now = DateTime.UtcNow;
            lock (gate)
            {
                if (!sessions.TryGetValue(path, out session)) return;
                before = session.State;
                session.State = state;
                session.Since = now;
                session.Touched = now;
                session.WaitAt = state == AgentState.Waiting ? now : (DateTime?)null;
                session.WaitFor = state == AgentState.Waiting ? waitFor : null;
                session = session.Copy();
            }
            if (Changed != null) Changed(session, before);
        }

        /// For the page: copies of those at work (the latest first), then those that finished
        /// in the last quarter of an hour.
        public List<AgentSession> Recent(int most)
        {
            var busy = new List<AgentSession>();
            var done = new List<AgentSession>();
            var now = DateTime.UtcNow;
            lock (gate)
                foreach (var session in sessions.Values)
                {
                    if (session.State == AgentState.Working || session.State == AgentState.Waiting) busy.Add(session.Copy());
                    else if (session.State == AgentState.Done && now - session.Since < TimeSpan.FromMinutes(15)) done.Add(session.Copy());
                }
            busy.Sort(Latest);
            done.Sort((a, b) => b.Since.CompareTo(a.Since));
            busy.AddRange(done);
            if (busy.Count > most) busy.RemoveRange(most, busy.Count - most);
            return busy;
        }

        // MARK: Reading the transcripts

        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 256 };

        /// The whole lines in the last `bytes` of the file (null if it can't be read).
        static List<string> Tail(string path, int bytes)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long start = Math.Max(0, stream.Length - bytes);
                    stream.Seek(start, SeekOrigin.Begin);
                    var buffer = new byte[stream.Length - start];
                    int read = 0;
                    while (read < buffer.Length)
                    {
                        int n = stream.Read(buffer, read, buffer.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    var lines = new List<string>(Encoding.UTF8.GetString(buffer, 0, read).Split('\n'));
                    if (start > 0 && lines.Count > 0) lines.RemoveAt(0); // cut in the middle
                    return lines;
                }
            }
            catch { return null; }
        }

        static Dictionary<string, object> Parse(string line)
        {
            line = line.Trim();
            if (line.Length < 2 || line[0] != '{' || line[line.Length - 1] != '}') return null; // still being written
            try { return Json.DeserializeObject(line) as Dictionary<string, object>; }
            catch { return null; }
        }

        static string Str(Dictionary<string, object> o, string key)
        {
            object value;
            return o != null && o.TryGetValue(key, out value) ? value as string : null;
        }

        static Dictionary<string, object> Obj(Dictionary<string, object> o, string key)
        {
            object value;
            return o != null && o.TryGetValue(key, out value) ? value as Dictionary<string, object> : null;
        }

        static bool True(Dictionary<string, object> o, string key)
        {
            object value;
            return o != null && o.TryGetValue(key, out value) && value is bool && (bool)value;
        }

        /// Claude Code: the latest line that says whether a turn is going on.
        static AgentState ClaudeState(List<string> lines, out string cwd, out bool decided, out string by, out DateTime? at)
        {
            cwd = null;
            decided = false;
            by = null;
            at = null;
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                string line = lines[i];
                // Most lines are bookkeeping; only these three kinds tell.
                if (line.IndexOf("\"type\":\"assistant\"", StringComparison.Ordinal) < 0
                    && line.IndexOf("\"type\":\"user\"", StringComparison.Ordinal) < 0
                    && line.IndexOf("\"type\":\"system\"", StringComparison.Ordinal) < 0) continue;
                var o = Parse(line);
                if (o == null || True(o, "isSidechain")) continue;
                if (cwd == null) cwd = Str(o, "cwd");
                string type = Str(o, "type");
                var message = Obj(o, "message");
                by = type;
                at = Time(o);
                if (type == "system")
                {
                    string subtype = Str(o, "subtype");
                    if (subtype == "stop_hook_summary" || subtype == "turn_duration") { decided = true; return AgentState.Done; }
                    by = null;
                    continue;
                }
                if (type == "assistant")
                {
                    string stop = Str(message, "stop_reason");
                    decided = true;
                    return stop == "end_turn" || stop == "stop_sequence" || stop == "max_tokens" || stop == "refusal" ? AgentState.Done : AgentState.Working;
                }
                if (type == "user")
                {
                    if (True(o, "isMeta")) { by = null; continue; }
                    object content = null;
                    if (message != null) message.TryGetValue("content", out content);
                    string text = content as string;
                    var parts = content as object[];
                    if (text == null && parts != null)
                        foreach (var part in parts)
                        {
                            var block = part as Dictionary<string, object>;
                            if (Str(block, "type") == "tool_result") { decided = true; return AgentState.Working; }
                            if (Str(block, "type") == "text") { text = Str(block, "text"); break; }
                        }
                    decided = true;
                    text = text ?? "";
                    if (text.StartsWith("[Request interrupted", StringComparison.Ordinal)) return AgentState.Idle;
                    // A local command (/model, /clear) and its output: no turn.
                    if (text.IndexOf("<command-name>", StringComparison.Ordinal) >= 0 || text.IndexOf("<local-command-", StringComparison.Ordinal) >= 0) return AgentState.Idle;
                    // Reopening an old session writes a note about its background commands; no turn follows.
                    if (text.StartsWith("<task-notification>", StringComparison.Ordinal)
                        && text.IndexOf("previous session ended", StringComparison.Ordinal) >= 0) return AgentState.Idle;
                    return AgentState.Working;
                }
            }
            return AgentState.Working;
        }

        /// Codex: the latest event around a turn.
        static AgentState CodexState(List<string> lines, out string cwd, out bool decided)
        {
            cwd = null;
            decided = false;
            AgentState? state = null;
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                string line = lines[i];
                bool context = line.IndexOf("\"type\":\"turn_context\"", StringComparison.Ordinal) >= 0
                    || line.IndexOf("\"type\":\"session_meta\"", StringComparison.Ordinal) >= 0;
                if (!context && (state != null || line.IndexOf("\"type\":\"event_msg\"", StringComparison.Ordinal) < 0)) continue;
                var o = Parse(line);
                if (o == null) continue;
                var payload = Obj(o, "payload");
                if (context)
                {
                    if (cwd == null) cwd = Str(payload, "cwd");
                    if (state != null && cwd != null) break;
                    continue;
                }
                switch (Str(payload, "type"))
                {
                    case "task_complete": state = AgentState.Done; break;
                    case "turn_aborted": state = AgentState.Idle; break;
                    case "task_started": state = AgentState.Working; break;
                    case "exec_approval_request":
                    case "apply_patch_approval_request":
                    case "request_user_input":
                    case "elicitation_request":
                        state = AgentState.Waiting; break;
                    // Anything else (a message, a tool's output) happens while it works: look further back.
                }
            }
            decided = state != null;
            return state ?? AgentState.Working;
        }

        // MARK: Details, for the page

        static DateTime? Time(Dictionary<string, object> o)
        {
            string text = Str(o, "timestamp");
            DateTime time;
            if (text != null && DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out time)) return time;
            return null;
        }

        /// The time on the latest line that has one.
        static DateTime? LastStamp(List<string> lines)
        {
            for (int i = lines.Count - 1; i >= 0 && i >= lines.Count - 20; i--)
            {
                string line = lines[i];
                int key = line.IndexOf("\"timestamp\":\"", StringComparison.Ordinal);
                if (key < 0) continue;
                int start = key + 13, end = line.IndexOf('"', start);
                if (end < 0) continue;
                DateTime time;
                if (DateTime.TryParse(line.Substring(start, end - start), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out time)) return time;
            }
            return null;
        }

        /// A prompt as one short line.
        static string OneLine(string text)
        {
            if (text == null) return null;
            text = text.Trim();
            int end = text.IndexOfAny(new[] { '\r', '\n' });
            if (end > 0) text = text.Substring(0, end);
            return text.Length > 160 ? text.Substring(0, 160) : text;
        }

        /// What a tool call is doing, in a few words ("Editing Notch.cs").
        internal static string Describe(string tool, Dictionary<string, object> input)
        {
            if (string.IsNullOrEmpty(tool)) return null;
            Func<string, string> file = key =>
            {
                string path = Str(input, key);
                return path != null ? System.IO.Path.GetFileName(path.TrimEnd('\\', '/')) : "";
            };
            switch (tool)
            {
                case "Bash": case "PowerShell": case "shell": case "shell_command": case "exec_command": case "local_shell":
                    string what = Str(input, "description");
                    if (!string.IsNullOrEmpty(what)) return OneLine(what);
                    object command = null;
                    if (input != null) input.TryGetValue(input.ContainsKey("command") ? "command" : "cmd", out command);
                    var parts = command as object[];
                    string line = parts != null ? string.Join(" ", Array.ConvertAll(parts, p => p as string ?? "")) : command as string;
                    return line != null ? "$ " + OneLine(line) : "Running a command";
                case "Read": return "Reading " + file("file_path");
                case "Edit": case "MultiEdit": return "Editing " + file("file_path");
                case "Write": return "Writing " + file("file_path");
                case "NotebookEdit": return "Editing " + file("notebook_path");
                case "Grep": return "Searching for " + OneLine(Str(input, "pattern") ?? "");
                case "Glob": return "Finding " + OneLine(Str(input, "pattern") ?? "files");
                case "WebFetch": return "Reading a web page";
                case "WebSearch": return "Searching the web";
                case "Task": case "Agent": return "Agent: " + OneLine(Str(input, "description") ?? "");
                case "TodoWrite": case "update_plan": return "Planning";
                case "AskUserQuestion": return "A question for you";
                case "ExitPlanMode": return "A plan for you to approve";
                case "apply_patch": return "Editing files";
            }
            // mcp__server__do_thing: "do thing"
            int cut = tool.LastIndexOf("__", StringComparison.Ordinal);
            return (cut >= 0 ? tool.Substring(cut + 2) : tool).Replace('_', ' ');
        }

        /// Claude Code: the latest prompt (and when it came) and the latest tool used.
        static void ClaudeDetails(List<string> lines, out string task, out string step, out DateTime? turnStart)
        {
            task = step = null;
            turnStart = null;
            if (lines == null) return;
            for (int i = lines.Count - 1; i >= 0 && task == null; i--)
            {
                string line = lines[i];
                bool assistant = step == null && line.IndexOf("\"type\":\"assistant\"", StringComparison.Ordinal) >= 0;
                bool user = line.IndexOf("\"type\":\"user\"", StringComparison.Ordinal) >= 0 && line.IndexOf("\"tool_result\"", StringComparison.Ordinal) < 0;
                if (!assistant && !user) continue;
                var o = Parse(line);
                if (o == null || True(o, "isSidechain") || True(o, "isMeta")) continue;
                object content = null;
                var message = Obj(o, "message");
                if (message != null) message.TryGetValue("content", out content);
                var blocks = content as object[];
                if (Str(o, "type") == "assistant")
                {
                    if (blocks == null) continue;
                    for (int k = blocks.Length - 1; k >= 0 && step == null; k--)
                    {
                        var block = blocks[k] as Dictionary<string, object>;
                        string kind = Str(block, "type");
                        if (kind == "tool_use") step = Describe(Str(block, "name"), Obj(block, "input"));
                        else if (kind == "text") step = "Writing";
                        else if (kind == "thinking") step = "Thinking";
                    }
                    continue;
                }
                string text = content as string;
                if (text == null && blocks != null)
                    foreach (var part in blocks)
                        if (Str(part as Dictionary<string, object>, "type") == "text") { text = Str((Dictionary<string, object>)part, "text"); break; }
                if (string.IsNullOrEmpty(text) || text.StartsWith("[Request interrupted", StringComparison.Ordinal)
                    || text.IndexOf("<command-name>", StringComparison.Ordinal) >= 0 || text.IndexOf("<local-command-", StringComparison.Ordinal) >= 0
                    || text.StartsWith("<", StringComparison.Ordinal)) continue;
                task = OneLine(text);
                turnStart = Time(o);
            }
        }

        /// Codex: the latest prompt and the latest tool call.
        static void CodexDetails(List<string> lines, out string task, out string step, out DateTime? turnStart)
        {
            task = step = null;
            turnStart = null;
            if (lines == null) return;
            for (int i = lines.Count - 1; i >= 0 && task == null; i--)
            {
                string line = lines[i];
                bool call = step == null && (line.IndexOf("\"function_call\"", StringComparison.Ordinal) >= 0 || line.IndexOf("\"custom_tool_call\"", StringComparison.Ordinal) >= 0);
                bool prompt = line.IndexOf("\"user_message\"", StringComparison.Ordinal) >= 0;
                if (!call && !prompt) continue;
                var o = Parse(line);
                var payload = Obj(o, "payload");
                string type = Str(payload, "type");
                if (call && (type == "function_call" || type == "custom_tool_call"))
                {
                    Dictionary<string, object> args = null;
                    string json = Str(payload, "arguments");
                    if (json != null) args = Parse(json);
                    step = Describe(Str(payload, "name"), args);
                }
                else if (type == "user_message")
                {
                    string text = Str(payload, "message");
                    if (string.IsNullOrEmpty(text) || text.StartsWith("<", StringComparison.Ordinal)) continue;
                    task = OneLine(text);
                    turnStart = Time(o);
                }
            }
        }
    }

    sealed partial class NotchWindow
    {
        readonly AgentWatcher agents = new AgentWatcher();
        System.Windows.Forms.Timer agentSpin;

        static readonly Color ClaudeColor = Color.FromArgb(240, 132, 84), CodexColor = Color.FromArgb(82, 150, 255),
            GeminiColor = Color.FromArgb(172, 142, 255), GeminiEnd = Color.FromArgb(240, 128, 186); // its star's violet to rose

        static Color AgentColor(string app) { return app == "Codex" ? CodexColor : ClaudeColor; }

        bool AgentsBusy { get { return LiveOn(LiveKind.Agents) && agents.Busy().Count > 0; } }

        /// Whether Claude Code or Codex is on this computer (the setting only shows if so).
        internal static bool AgentsInstalled { get { return AgentWatcher.Installed; } }

        void StartAgents(Action<Action> post)
        {
            agents.Changed += OnAgent;
            if (post != null)
            {
                agents.Start(post);
                ThreadPool.QueueUserWorkItem(delegate { AgentHook.Repair(); AgentHook.RepairStatusLine(); }); // moved since: follow
            }
            // The ring turns while one works and the header is in sight.
            agentSpin = new System.Windows.Forms.Timer { Interval = 33 };
            agentSpin.Tick += delegate
            {
                if (!AgentsBusy) { agentSpin.Stop(); return; }
                if (target > 0.5 && p > 0.9 && activityMix < 0.5f) { if (AgentsOpen) Render(); else RedrawSoon(); }
            };
        }

        void StopAgents()
        {
            agents.Stop();
            if (agentSpin != null) agentSpin.Stop();
        }

        void OnAgent(AgentSession session, AgentState before)
        {
            UpdateTargetWidth(); // the group comes or goes
            StartAnimation();
            Render();
            if (AgentsBusy) agentSpin.Start();
            if (before == AgentState.Waiting) DismissActivity("agent-waiting");
            if (!LiveOn(LiveKind.Agents)) return;
            string project = session.Project;
            if (session.State == AgentState.Done && (before == AgentState.Working || before == AgentState.Waiting))
            {
                if (LookingAt(session.App)) return; // its window is in front: you saw
                ShowAgentActivity(session.App + " finished", project, Color.Empty, 4, "agent-done");
            }
            else if (session.State == AgentState.Waiting)
                ShowAgentActivity(session.App + " needs you", session.WaitFor != null && project.Length > 0 ? project + " · " + session.WaitFor : project, Amber, 30, "agent-waiting");
            else if (session.State == AgentState.Working && session.App == "Claude" && activity == null)
                OfferAgentHook();
        }

        void ShowAgentActivity(string title, string detail, Color tint, double seconds, string key)
        {
            var color = AgentColor(title.StartsWith("Codex") ? "Codex" : "Claude");
            float s = scale;
            float width = (Measure(title, fontValue) + Measure(detail ?? "", fontLabel)) / s + 96;
            ShowActivity(new Activity
            {
                Key = key, Priority = tint != Color.Empty ? 3 : 2, Duration = seconds, Tint = tint,
                Width = Math.Max(240, Math.Min(400, width)),
                Draw = (l, r, b, a) =>
                {
                    int x = AgentMark(l + (int)Math.Round(4 * s), b, a, color, tint != Color.Empty ? AgentState.Waiting : AgentState.Done) + (int)Math.Round(10 * s);
                    int statusLeft = PutColored(Fit(detail ?? "", fontLabel, (r - x) / 2), fontLabel, tint != Color.Empty ? Color.FromArgb(230, 230, 230) : Color.FromArgb(165, 165, 165), a, r - (int)Math.Round(4 * s), b, 1);
                    PutText(Fit(title, fontValue, statusLeft - x - (int)Math.Round(10 * s)), fontValue, 255, a, x, b, -1, true);
                },
            });
        }

        /// Whether the app's own window is the one in front.
        static bool LookingAt(string app)
        {
            if (Program.Script != null) return false;
            try
            {
                uint pid;
                Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out pid);
                string path = PrivacyWatcher.ImagePath((int)pid);
                string name = path != null ? Path.GetFileNameWithoutExtension(path).ToLowerInvariant() : "";
                return app == "Codex" ? name == "codex" : name == "claude";
            }
            catch { return false; }
        }

        /// The ring: turning while it works, still and full when it's done, amber when it waits.
        int AgentMark(int x, int bottom, float alpha, Color color, AgentState state)
        {
            return AgentMarkAt(x, bottom / 2f, alpha, color, state);
        }

        int AgentMarkAt(int x, float middle, float alpha, Color color, AgentState state)
        {
            float s = scale;
            int d = (int)Math.Round(14 * s);
            float stroke = 2.2f * s;
            var ring = new RectangleF(x + stroke / 2, middle - d / 2f + stroke / 2, d - stroke, d - stroke);
            using (var track = new Pen(Color.FromArgb((int)(44 * alpha), 255, 255, 255), stroke)) cg.DrawEllipse(track, ring);
            using (var pen = new Pen(Dim(state == AgentState.Waiting ? Amber : color, alpha), stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                if (state == AgentState.Working)
                {
                    // A short arc going round, breathing a little in length.
                    float turn = (float)(Now * 300 % 360);
                    float length = 70 + 40 * (float)Math.Sin(Now * 2.4);
                    cg.DrawArc(pen, ring, turn - 90, length);
                }
                else cg.DrawEllipse(pen, ring);
            }
            return x + d;
        }

        /// The Agent group in the header: the ring, the app's name, and the project (and how
        /// many more are at work).
        int DrawAgentGroup(int x, int bottom, float alpha, bool draw)
        {
            float s = scale;
            var busy = agents.Busy();
            if (busy.Count == 0) return x;
            var first = busy[0];
            // On a capsule in its own color, a stronger one while it waits for you.
            bool waits = first.State == AgentState.Waiting;
            int pad = (int)Math.Round(CapsulePad * s);
            if (draw) DrawCapsule(x, DrawAgentGroup(x, bottom, alpha, false), bottom,
                CapsuleColor(Group.Agent, waits ? Amber : AgentColor(first.App), waits ? 0.30f : 0.20f), alpha);
            x += pad;
            if (draw) AgentMark(x, bottom, alpha, AgentColor(first.App), first.State);
            x += (int)Math.Round(14 * s) + (int)Math.Round(7 * s);
            x = PutText(first.App, fontValue, 250, alpha, x, bottom, -1, draw);
            string detail = first.State == AgentState.Waiting ? "needs you" : first.Project;
            if (busy.Count > 1) detail = (detail.Length > 0 ? detail + " " : "") + "+" + (busy.Count - 1);
            if (detail.Length > 0)
                x = PutText(Fit(detail, fontLabel, (int)Math.Round(120 * s)), fontLabel, 185, alpha, x + (int)Math.Round(6 * s), bottom, -1, draw);
            Ink(x + pad);
            // A click opens the page with each of them, like the Media item opens the music: on
            // release (OnRelease), so a long press can still pick the group up and move it.
            return x + pad;
        }

        // MARK: The page

        const float AgentsW = 540f, AgentRowH = 44f;
        const int AgentRowsMost = 6;   // rows in view; the wheel scrolls through the rest
        const int AgentRowsKept = 40;  // sessions listed at most
        bool agentsPinned, agentsVisited;
        float agentsHeight;
        int agentsScroll; // the first row in view

        bool AgentsOpen { get { return detailPage == DetailPage.Agents && dTarget > 0.5; } }

        float AgentsGoalHeight { get { return AgentsHeightFor(agents.Recent(AgentRowsMost).Count); } }

        /// The wheel over the page: a row a notch, while there are more than fit.
        void OnAgentsWheel(System.Windows.Forms.MouseEventArgs e)
        {
            if (!AgentsOpen || dp < 0.9 || e.Delta == 0) return;
            int count = agents.Recent(AgentRowsKept).Count;
            int notches = Math.Max(1, Math.Abs(e.Delta) / 120);
            int to = Math.Max(0, Math.Min(count - AgentRowsMost, agentsScroll + (e.Delta > 0 ? -notches : notches)));
            if (to == agentsScroll) return;
            agentsScroll = to;
            Render();
        }
        static float AgentsHeightFor(int rows) { return 6 + Math.Max(1, Math.Min(AgentRowsMost, rows)) * AgentRowH + 8; }
        /// The page at its fullest: the canvas has room for it.
        static float AgentsMostH { get { return AgentsHeightFor(AgentRowsMost); } }

        void OpenAgents(bool pinned)
        {
            if (AgentsOpen) { agentsPinned |= pinned; return; }
            agentsHeight = AgentsGoalHeight;
            agentsScroll = 0;
            if (dTarget > 0.5 || dp > 0.05)
            {
                pendingPage = DetailPage.Agents;
                pendingPin = pinned;
                SetDetail(false);
                return;
            }
            detailPage = DetailPage.Agents;
            agentsPinned = pinned;
            hovering = true;
            UpdateTargetWidth();
            SetDetail(true);
            Evaluate();
            Program.Log("agents: page open");
        }

        void CloseAgents()
        {
            agentsPinned = false;
            dwellBlocked = true;
            if (AgentsOpen) SetDetail(false);
            Evaluate();
        }

        /// Eases the page's height toward its rows. True when settled.
        bool StepAgents(double dt)
        {
            if (detailPage != DetailPage.Agents) return true;
            float goal = AgentsGoalHeight;
            if (agentsHeight <= 0 || Math.Abs(goal - agentsHeight) < 0.3f) { agentsHeight = goal; return true; }
            agentsHeight += (goal - agentsHeight) * (float)Math.Min(1, dt * 14);
            return false;
        }

        static string Age(TimeSpan span)
        {
            if (span.TotalSeconds < 60) return Math.Max(0, (int)span.TotalSeconds) + "s";
            if (span.TotalMinutes < 60) return (int)span.TotalMinutes + "m";
            return (int)span.TotalHours + "h " + span.Minutes + "m";
        }

        /// A row for each session at work (or just finished): its ring, the project and the
        /// app, how long; under them what it's doing and what it was asked.
        void DrawAgents(float x0, float w, float h, float rt, float alpha)
        {
            float s = scale;
            float inner = Math.Min(w - 2 * rt, AgentsW * s) - 32 * s;
            float left = x0 + (w - inner) / 2, right = left + inner;
            float top = NotchH * s + 4 * s;
            var rows = agents.Recent(AgentRowsKept);
            var now = DateTime.UtcNow;
            if (rows.Count == 0)
            {
                PutText("Nothing at work", fontSmall, 150, alpha, (int)Math.Round((left + right) / 2), (int)Math.Round(top + AgentRowH * s - 8 * s), 0, true, (int)Math.Round(top));
                return;
            }
            // More than fit: the wheel scrolls, and a thin bar at the right edge says where.
            agentsScroll = Math.Max(0, Math.Min(rows.Count - AgentRowsMost, agentsScroll));
            if (rows.Count > AgentRowsMost)
            {
                float trackX = right + 9 * s, trackW = 3 * s, trackTop = top + 6 * s, trackH = AgentRowsMost * AgentRowH * s - 12 * s;
                float thumbH = Math.Max(14 * s, trackH * AgentRowsMost / rows.Count);
                float thumbY = trackTop + (trackH - thumbH) * agentsScroll / (rows.Count - AgentRowsMost);
                using (var track = new SolidBrush(Gray(28, alpha))) using (var path = RoundRect(new RectangleF(trackX, trackTop, trackW, trackH), trackW / 2)) cg.FillPath(track, path);
                using (var thumb = new SolidBrush(Gray(105, alpha))) using (var path = RoundRect(new RectangleF(trackX, thumbY, trackW, thumbH), trackW / 2)) cg.FillPath(thumb, path);
            }
            for (int i = agentsScroll; i < rows.Count && i < agentsScroll + AgentRowsMost; i++)
            {
                var row = rows[i];
                float y = top + (i - agentsScroll) * AgentRowH * s;
                if (y + AgentRowH * s > h) break; // still growing
                if (i > agentsScroll)
                    using (var pen = new Pen(Gray(38, alpha), 1f))
                        cg.DrawLine(pen, left + 24 * s, y, right, y);
                bool done = row.State == AgentState.Done;
                float rowAlpha = alpha * (done ? 0.6f : 1);
                int textX = AgentMarkAt((int)Math.Round(left), y + 15 * s, rowAlpha, AgentColor(row.App), row.State) + (int)Math.Round(10 * s);

                // The first line: the project and the app; at the right, how long.
                int line1Top = (int)Math.Round(y + 5 * s), line1 = (int)Math.Round(y + 25 * s);
                string age = done ? Age(now - row.Since) + " ago" : Age(now - (row.TurnStart ?? row.Since));
                int ageLeft = PutText(age, fontSmall, 158, rowAlpha, (int)Math.Round(right), line1, 1, true, line1Top);
                string project = row.Project.Length > 0 ? row.Project : row.App;
                int end = PutText(Fit(project, fontValue, (ageLeft - textX) * 2 / 3), fontValue, 240, rowAlpha, textX, line1, -1, true, line1Top);
                if (row.Project.Length > 0)
                    PutText(Fit(row.App, fontSmall, ageLeft - end - (int)Math.Round(16 * s)), fontSmall, 158, rowAlpha, end + (int)Math.Round(7 * s), line1, -1, true, line1Top);

                // The second: what it's doing, then what it was asked.
                int line2Top = (int)Math.Round(y + 23 * s), line2 = (int)Math.Round(y + 41 * s);
                string status;
                Color color;
                if (row.State == AgentState.Waiting) { status = "Needs you" + (row.WaitFor != null ? " · " + row.WaitFor : ""); color = Amber; }
                else if (done) { status = "Done"; color = Color.FromArgb(150, 150, 150); }
                else { status = row.Step ?? "Working"; color = Color.FromArgb(205, 205, 205); }
                int room = (int)Math.Round(right) - textX;
                int statusEnd = PutColored(Fit(status, fontLabel, row.Task != null ? room * 11 / 20 : room), fontLabel, color, rowAlpha, textX, line2, -1, line2Top);
                if (row.Task != null && statusEnd + (int)Math.Round(40 * s) < right)
                    PutText(Fit("“" + row.Task + "”", fontLabel, (int)Math.Round(right) - statusEnd - (int)Math.Round(10 * s)), fontLabel, 150, rowAlpha,
                        statusEnd + (int)Math.Round(10 * s), line2, -1, true, line2Top);
            }
        }

        /// The bump's marks for agents at work: one per app.
        List<Color> AgentDots()
        {
            var colors = new List<Color>();
            if (!LiveOn(LiveKind.Agents)) return colors;
            foreach (var session in agents.Busy())
            {
                var color = session.State == AgentState.Waiting ? Amber : AgentColor(session.App);
                if (!colors.Contains(color)) colors.Add(color);
            }
            return colors;
        }
    }
}
