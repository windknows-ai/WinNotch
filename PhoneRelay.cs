// Notifications to your phone: the pop-ups Windows shows at the bottom right are passed on to
// a push service, which shows them on your phone. Off until a service is picked in Settings.
//
//   ntfy     the ntfy app (Android, iPhone). A topic on ntfy.sh, or on your own ntfy server.
//            Anyone who knows a topic's name can read it on ntfy.sh: pick a long, random one.
//   Bark     the Bark app (iPhone). The device key the app shows.
//   Webhook  any URL; each notification is POSTed to it as JSON {app, title, body, time}.
//
// Windows lets an app read the notifications only if "Let apps access your notifications" is
// on (Settings > Privacy & security > Notifications). Without a package identity there's no
// event for new ones, so the list is read every few seconds and compared with the last.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace WinNotch
{
    enum PhoneService { Off, Ntfy, Bark, Webhook }

    static class PhoneRelay
    {
        public const string NtfyServer = "https://ntfy.sh", BarkServer = "https://api.day.app";
        const int PollMs = 3000;
        const int AwayAfterSeconds = 5 * 60;
        const int MaxPerMinute = 20;

        /// What Settings holds, read once per change (a new object each time: the poll thread
        /// only ever sees a whole one).
        sealed class Config
        {
            public PhoneService Service;
            public string Server, Target, Token;
            public bool OnlyAway, Details;
            public HashSet<string> Skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        static volatile Config config = new Config();
        static Thread thread;
        static volatile bool running, locked;
        static readonly object gate = new object();
        static readonly Queue<DateTime> sentTimes = new Queue<DateTime>();
        static readonly Dictionary<string, DateTime> recent = new Dictionary<string, DateTime>();

        public static PhoneService Service { get { return config.Service; } }

        static volatile string problem;
        /// Why the notifications can't be read, once the watching has found out; null when they can.
        public static string Problem { get { return problem; } }

        // MARK: Settings

        public static void Start()
        {
            Reload();
            SystemEvents.SessionSwitch += OnSessionSwitch;
        }

        public static void Stop()
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            running = false;
        }

        /// Each service has its own server, topic or key, and token (part: Server, Target, Token):
        /// picking another one must never send it what belongs to the last.
        public static string Key(PhoneService service, string part) { return "phone" + service + part; }

        /// Up to 1.0.7 the services shared one set of the three: it goes to the one it was for.
        static void Split()
        {
            if (Settings.Get("phoneSplit") != null) return;
            string server = Settings.Get("phoneServer") ?? "", target = Settings.Get("phoneTarget") ?? "", token = Settings.Get("phoneToken") ?? "";
            if (server.Length + target.Length + token.Length == 0) return;
            PhoneService owner;
            if (!Enum.TryParse(Settings.Get("phoneService") ?? "", true, out owner) || owner == PhoneService.Off)
                owner = target.Length == 0 ? PhoneService.Webhook : target.StartsWith("winnotch-") || token.Length > 0 ? PhoneService.Ntfy : PhoneService.Bark;
            Settings.Set(Key(owner, "Server"), server);
            Settings.Set(Key(owner, "Target"), target);
            Settings.Set(Key(owner, "Token"), token);
            Settings.Set("phoneSplit", "1");
        }

        /// Reads the settings again; starts or stops the watching to match.
        public static void Reload()
        {
            Split();
            var c = new Config();
            PhoneService service;
            c.Service = Enum.TryParse(Settings.Get("phoneService") ?? "", true, out service) ? service : PhoneService.Off;
            c.Server = (Settings.Get(Key(c.Service, "Server")) ?? "").Trim();
            // Bark's takes "/push" after it; a webhook's address stays exactly as typed.
            if (c.Service != PhoneService.Webhook) c.Server = c.Server.TrimEnd('/');
            if (c.Server.Length > 0 && c.Server.IndexOf("://") < 0) c.Server = "https://" + c.Server;
            if (c.Server.Length == 0) c.Server = c.Service == PhoneService.Bark ? BarkServer : c.Service == PhoneService.Ntfy ? NtfyServer : "";
            c.Target = (Settings.Get(Key(c.Service, "Target")) ?? "").Trim();
            c.Token = c.Service == PhoneService.Ntfy ? Unprotect(Settings.Get(Key(c.Service, "Token"))) : "";
            c.OnlyAway = Settings.Get("phoneOnlyAway") != "0";
            c.Details = Settings.Get("phoneDetails") != "0";
            foreach (var name in (Settings.Get("phoneSkip") ?? "").Split(','))
                if (name.Trim().Length > 0) c.Skip.Add(name.Trim());
            config = c;

            // Turned off and on again before the watching noticed (it may be mid-send): it just
            // carries on.
            bool want = c.Service != PhoneService.Off;
            running = want;
            if (!want) problem = null;
            if (Program.Script != null) return; // a made-up desktop: this computer's stay unread
            if (want && (thread == null || !thread.IsAlive))
            {
                thread = new Thread(Watch) { IsBackground = true, Name = "phone relay" };
                thread.Start();
            }
        }

        /// "winnotch-" and 20 random hex digits: a topic name nobody will guess.
        public static string RandomTopic()
        {
            var bytes = new byte[10];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return "winnotch-" + BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        }

        /// The token is kept encrypted for this Windows user (DPAPI), not as plain text.
        public static string Protect(string token)
        {
            if (string.IsNullOrEmpty(token)) return "";
            var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser);
            return "dpapi:" + Convert.ToBase64String(bytes);
        }

        public static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored) || !stored.StartsWith("dpapi:")) return stored ?? "";
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored.Substring(6)), null, DataProtectionScope.CurrentUser)); }
            catch { return ""; }
        }

        /// Whether Windows lets WinNotch read the notifications: null when allowed, else why not.
        public static string AccessProblem()
        {
            try
            {
                var status = UserNotificationListener.Current.GetAccessStatus();
                if (status == UserNotificationListenerAccessStatus.Allowed) return null;
                if (status == UserNotificationListenerAccessStatus.Denied)
                    return "Windows doesn't let apps read notifications. Turn on \"Let apps access your notifications\" in Settings > Privacy & security > Notifications.";
                status = WinRT.Wait(UserNotificationListener.Current.RequestAccessAsync());
                return status == UserNotificationListenerAccessStatus.Allowed ? null : "Windows hasn't allowed reading notifications yet.";
            }
            catch (Exception e)
            {
                return "Notifications can't be read on this version of Windows (" + e.Message + ").";
            }
        }

        // MARK: Watching

        static void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock) locked = true;
            else if (e.Reason == SessionSwitchReason.SessionUnlock) locked = false;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct LastInput { public uint Size, Time; }
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput info);

        /// Locked, or no keyboard or mouse input for a while.
        public static bool Away()
        {
            if (locked) return true;
            var info = new LastInput { Size = (uint)Marshal.SizeOf(typeof(LastInput)) };
            if (!GetLastInputInfo(ref info)) return false;
            uint idleMs = unchecked((uint)Environment.TickCount - info.Time);
            return idleMs >= AwayAfterSeconds * 1000u;
        }

        static void Watch()
        {
            Program.Log("phone: watching notifications");
            problem = AccessProblem();
            if (problem != null)
            {
                Program.Log("phone: " + problem);
                running = false;
                return;
            }
            var listener = UserNotificationListener.Current;
            HashSet<uint> seen = null;
            while (running)
            {
                try
                {
                    var list = WinRT.Wait(listener.GetNotificationsAsync(NotificationKinds.Toast));
                    if (list != null)
                    {
                        var now = new HashSet<uint>();
                        foreach (var n in list)
                        {
                            now.Add(n.Id);
                            // The ones already there when watching started aren't new.
                            if (seen != null && !seen.Contains(n.Id)) OnNew(n);
                        }
                        seen = now;
                    }
                }
                catch (Exception e) { Program.Log("phone: " + e.Message); }
                for (int waited = 0; waited < PollMs && running; waited += 100) Thread.Sleep(100);
            }
            Program.Log("phone: stopped");
        }

        static void OnNew(UserNotification n)
        {
            var c = config;
            if (c.Service == PhoneService.Off) return;
            string app = "";
            try { app = n.AppInfo.DisplayInfo.DisplayName; } catch { }
            if (app == "WinNotch" || c.Skip.Contains(app)) return;
            if (c.OnlyAway && !Away()) return;

            var lines = new List<string>();
            try
            {
                var binding = n.Notification.Visual.GetBinding(KnownNotificationBindings.ToastGeneric);
                if (binding != null)
                    foreach (var text in binding.GetTextElements())
                        if (!string.IsNullOrWhiteSpace(text.Text)) lines.Add(text.Text.Trim());
            }
            catch { }
            string title = lines.Count > 0 ? lines[0] : "New notification";
            string body = lines.Count > 1 ? string.Join("\n", lines.GetRange(1, lines.Count - 1)) : "";
            if (!c.Details) body = "";
            if (app.Length == 0) app = "Windows";

            // The same notification again within a minute (a chat app re-posting it), or too
            // many at once, isn't passed on.
            lock (gate)
            {
                var time = DateTime.UtcNow;
                string key = app + "\u0001" + title + "\u0001" + body;
                DateTime last;
                if (recent.TryGetValue(key, out last) && (time - last).TotalSeconds < 60) return;
                recent[key] = time;
                if (recent.Count > 200) recent.Clear();
                while (sentTimes.Count > 0 && (time - sentTimes.Peek()).TotalSeconds > 60) sentTimes.Dequeue();
                if (sentTimes.Count >= MaxPerMinute) { Program.Log("phone: too many, skipping some"); return; }
                sentTimes.Enqueue(time);
            }
            string error = Send(c, app, title, body);
            Program.Log("phone: " + (error == null ? "sent one from " + app : error));
        }

        // MARK: Sending

        /// Sends a test the way notifications will be sent; returns null, or what went wrong.
        public static string SendTest()
        {
            var c = config;
            if (c.Service == PhoneService.Off) return "Pick a service first.";
            return Send(c, "WinNotch", "Test from WinNotch", "Notifications from this PC will arrive like this.");
        }

        static string Send(Config c, string app, string title, string body)
        {
            var json = new JavaScriptSerializer();
            string url, payload;
            switch (c.Service)
            {
                case PhoneService.Ntfy:
                    if (c.Target.Length == 0) return "No topic set.";
                    url = c.Server;
                    payload = json.Serialize(new Dictionary<string, object>
                    {
                        { "topic", c.Target }, { "title", app }, { "message", body.Length > 0 ? title + "\n" + body : title }, { "tags", new[] { "computer" } },
                    });
                    break;
                case PhoneService.Bark:
                    if (c.Target.Length == 0) return "No device key set.";
                    url = c.Server + "/push";
                    payload = json.Serialize(new Dictionary<string, object>
                    {
                        { "device_key", c.Target }, { "title", app }, { "body", body.Length > 0 ? title + "\n" + body : title }, { "group", "WinNotch" },
                    });
                    break;
                case PhoneService.Webhook:
                    if (c.Server.Length == 0) return "No URL set.";
                    url = c.Server;
                    payload = json.Serialize(new Dictionary<string, object>
                    {
                        { "app", app }, { "title", title }, { "body", body }, { "time", DateTime.UtcNow.ToString("o") },
                    });
                    break;
                default:
                    return "Pick a service first.";
            }
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "POST";
                request.ContentType = "application/json; charset=utf-8";
                request.UserAgent = "WinNotch";
                request.Timeout = request.ReadWriteTimeout = 10000;
                if (c.Token.Length > 0) request.Headers["Authorization"] = "Bearer " + c.Token;
                var bytes = Encoding.UTF8.GetBytes(payload);
                using (var stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
                using (var response = (HttpWebResponse)request.GetResponse()) return null;
            }
            catch (WebException e)
            {
                var response = e.Response as HttpWebResponse;
                if (response == null) return "Couldn't reach " + Host(url) + ": " + Why(e.Status);
                string detail = "";
                try { using (var reader = new StreamReader(response.GetResponseStream())) detail = reader.ReadToEnd(); } catch { }
                return Host(url) + " answered " + (int)response.StatusCode + " " + response.StatusDescription + Reason(detail);
            }
            catch (Exception e)
            {
                return "Couldn't send: " + e.Message;
            }
        }

        /// Why there was no answer. (Windows' own words come in Windows' language and say little.)
        static string Why(WebExceptionStatus status)
        {
            switch (status)
            {
                case WebExceptionStatus.NameResolutionFailure: return "there's no such address, or this PC is offline.";
                case WebExceptionStatus.ConnectFailure: return "nothing answers at that address.";
                case WebExceptionStatus.Timeout: return "it took too long to answer.";
                case WebExceptionStatus.TrustFailure: return "its certificate isn't trusted.";
                case WebExceptionStatus.SecureChannelFailure:
                case WebExceptionStatus.SendFailure: return "no secure connection. A server without https needs http:// before its address.";
                default: return "the connection broke off (" + status + ").";
            }
        }

        /// What a server says went wrong, out of its answer: ntfy's "error", Bark's "message". A web
        /// page says nothing useful here.
        static string Reason(string answer)
        {
            answer = answer.Trim();
            try
            {
                var said = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(answer);
                object text;
                if (said != null && (said.TryGetValue("error", out text) || said.TryGetValue("message", out text)) && text is string) answer = (string)text;
            }
            catch (Exception) { }
            if (answer.Length == 0 || answer.StartsWith("<")) return "";
            return ": " + (answer.Length > 120 ? answer.Substring(0, 120) + "…" : answer);
        }

        static string Host(string url)
        {
            Uri uri;
            return Uri.TryCreate(url, UriKind.Absolute, out uri) ? uri.Host : url;
        }
    }
}
