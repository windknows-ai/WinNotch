// Now Playing, from Windows' media sessions (System Media Transport Controls): every app that
// shows up in Windows' own media flyout — Spotify, QQ Music, NetEase, browsers playing video.
//
// A worker thread owns the WinRT objects: it reads every session when something changes (the
// sessions' events just wake it), fetches a cover only when the track changes, and hands the
// UI thread an immutable snapshot. Commands go out on the thread pool, so a slow player never
// stalls the notch.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace WinNotch
{
    /// One player, as of `Read`.
    sealed class MediaSource
    {
        public string Id;          // stable for the lifetime of this session
        public string AppId;       // SourceAppUserModelId: "QQMusic.exe", "Spotify.exe", a package id...
        public string AppName;
        public Bitmap AppIcon;
        public string Title = "", Artist = "", Album = "";
        public Bitmap Art;
        public Color Accent = Color.FromArgb(70, 155, 255);
        public bool Playing;
        public TimeSpan Position, Duration;
        public DateTime Read;      // when Position was true (UTC)
        public double Rate = 1;
        public bool CanPlayPause, CanNext, CanPrevious, CanSeek;

        public bool HasTrack { get { return Title.Length > 0; } }

        /// Where playback is now, assuming it carried on since `Read`.
        public TimeSpan PositionNow
        {
            get
            {
                var position = Playing ? Position + TimeSpan.FromTicks((long)((DateTime.UtcNow - Read).Ticks * Rate)) : Position;
                if (Duration > TimeSpan.Zero && position > Duration) position = Duration;
                return position < TimeSpan.Zero ? TimeSpan.Zero : position;
            }
        }
    }

    sealed class MediaWatcher
    {
        /// Raised on the UI thread with a fresh snapshot.
        public event Action Changed;
        public List<MediaSource> Sources = new List<MediaSource>();
        /// The session Windows considers current (what its media keys control).
        public string CurrentId;
        public bool Available { get; private set; }

        Action<Action> post;
        GlobalSystemMediaTransportControlsSessionManager manager;
        readonly AutoResetEvent dirty = new AutoResetEvent(true);
        readonly List<GlobalSystemMediaTransportControlsSession> subscribed = new List<GlobalSystemMediaTransportControlsSession>();
        readonly Dictionary<string, string> artKeys = new Dictionary<string, string>();          // id → track whose art is cached
        readonly Dictionary<string, Bitmap> artCache = new Dictionary<string, Bitmap>();
        readonly Dictionary<string, Color> accentCache = new Dictionary<string, Color>();
        readonly Dictionary<string, KeyValuePair<string, Bitmap>> apps = new Dictionary<string, KeyValuePair<string, Bitmap>>();
        volatile List<KeyValuePair<string, GlobalSystemMediaTransportControlsSession>> live =
            new List<KeyValuePair<string, GlobalSystemMediaTransportControlsSession>>();

        public void Start(Action<Action> post)
        {
            this.post = post;
            var worker = new Thread(Run) { IsBackground = true, Name = "WinNotch media", Priority = ThreadPriority.BelowNormal };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }

        void Run()
        {
            try
            {
                manager = WinRT.Wait(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                if (manager == null) { Program.Log("media: unavailable"); return; }
                Available = true;
                manager.SessionsChanged += (m, e) => dirty.Set();
                manager.CurrentSessionChanged += (m, e) => dirty.Set();
            }
            catch (Exception e)
            {
                Program.Log("media: " + e.Message);
                return;
            }

            while (true)
            {
                dirty.WaitOne();
                Thread.Sleep(80); // players fire several events per change; read once
                try { Refresh(); }
                catch (Exception e) { Program.Log("media: " + e.Message); }
            }
        }

        void Refresh()
        {
            var sessions = manager.GetSessions();
            var current = manager.GetCurrentSession();
            string currentId = null;
            var snapshot = new List<MediaSource>();
            var ids = new List<KeyValuePair<string, GlobalSystemMediaTransportControlsSession>>();


            foreach (var session in sessions)
            {
                Subscribe(session);
                string appId = session.SourceAppUserModelId ?? "";
                string id = null;
                foreach (var previous in live)
                    if (ReferenceEquals(previous.Value, session)) { id = previous.Key; break; }
                if (id == null) id = Guid.NewGuid().ToString();
                ids.Add(new KeyValuePair<string, GlobalSystemMediaTransportControlsSession>(id, session));
                if (ReferenceEquals(current, session)) currentId = id;

                var source = Read(id, appId, session);
                if (source != null) snapshot.Add(source);
            }
            foreach (var previous in live)
                if (!ids.Exists(pair => pair.Key == previous.Key))
                {
                    artKeys.Remove(previous.Key);
                    artCache.Remove(previous.Key);
                    accentCache.Remove(previous.Key);
                }
            live = ids;
            if (Program.Debug)
            {
                var summary = new System.Text.StringBuilder("media: " + snapshot.Count + " sessions");
                foreach (var source in snapshot)
                    summary.Append(", " + source.AppId + (source.Playing ? " playing" : " paused") + (source.Art != null ? " +art" : "")
                        + (source.Id == currentId ? " (current)" : ""));
                Program.Log(summary.ToString());
            }
            post(() =>
            {
                Sources = snapshot;
                CurrentId = currentId;
                if (Changed != null) Changed();
            });
        }

        void Subscribe(GlobalSystemMediaTransportControlsSession session)
        {
            foreach (var known in subscribed) if (ReferenceEquals(known, session)) return;
            subscribed.Add(session);
            session.MediaPropertiesChanged += (s, e) => dirty.Set();
            session.PlaybackInfoChanged += (s, e) => dirty.Set();
            session.TimelinePropertiesChanged += (s, e) => dirty.Set();
        }

        MediaSource Read(string id, string appId, GlobalSystemMediaTransportControlsSession session)
        {
            var props = WinRT.Wait(session.TryGetMediaPropertiesAsync());
            var info = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();
            var source = new MediaSource { Id = id, AppId = appId, Read = DateTime.UtcNow };
            var app = App(appId);
            source.AppName = app.Key;
            source.AppIcon = app.Value;
            if (props != null)
            {
                source.Title = props.Title ?? "";
                source.Artist = props.Artist ?? "";
                source.Album = props.AlbumTitle ?? "";
            }
            if (info != null)
            {
                source.Playing = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                source.Rate = info.PlaybackRate.HasValue && info.PlaybackRate.Value > 0 ? info.PlaybackRate.Value : 1;
                var controls = info.Controls;
                source.CanPlayPause = controls.IsPlayEnabled || controls.IsPauseEnabled || controls.IsPlayPauseToggleEnabled;
                source.CanNext = controls.IsNextEnabled;
                source.CanPrevious = controls.IsPreviousEnabled;
                source.CanSeek = controls.IsPlaybackPositionEnabled;
            }
            if (timeline != null)
            {
                source.Duration = timeline.EndTime - timeline.StartTime;
                source.Position = timeline.Position - timeline.StartTime;
                // Position was true when the player last reported it, not now.
                var updated = timeline.LastUpdatedTime.UtcDateTime;
                if (updated > DateTime.MinValue && updated <= DateTime.UtcNow) source.Read = updated;
            }

            // The cover, fetched again only when the track changes.
            string key = source.Title + "\n" + source.Artist;
            string cachedKey;
            if (!artKeys.TryGetValue(id, out cachedKey) || cachedKey != key)
            {
                Bitmap art = props != null && source.HasTrack ? ReadArt(props.Thumbnail) : null;
                if (art != null || !source.HasTrack)
                {
                    artKeys[id] = key; // players often attach art a moment after the title: retry until it comes
                    artCache[id] = art;
                    accentCache[id] = art != null ? AccentOf(art) : source.Accent;
                }
            }
            Bitmap cached;
            if (artKeys.TryGetValue(id, out cachedKey) && cachedKey == key && artCache.TryGetValue(id, out cached)) source.Art = cached;
            Color accent;
            if (source.Art != null && accentCache.TryGetValue(id, out accent)) source.Accent = accent;
            return source;
        }

        static Bitmap ReadArt(IRandomAccessStreamReference reference)
        {
            if (reference == null) return null;
            try
            {
                var stream = WinRT.Wait(reference.OpenReadAsync());
                if (stream == null || stream.Size == 0 || stream.Size > 16 * 1024 * 1024) return null;
                using (stream)
                using (var reader = new DataReader(stream.GetInputStreamAt(0)))
                {
                    uint loaded = WinRT.Wait(reader.LoadAsync((uint)stream.Size));
                    if (loaded == 0) return null;
                    var bytes = new byte[loaded];
                    reader.ReadBytes(bytes);
                    using (var image = Image.FromStream(new MemoryStream(bytes)))
                    {
                        // Kept small: the largest place it's drawn is the detail card.
                        int side = Math.Min(256, Math.Max(image.Width, image.Height));
                        var bitmap = new Bitmap(side, side);
                        using (var g = Graphics.FromImage(bitmap))
                        {
                            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                            g.DrawImage(image, 0, 0, side, side);
                        }
                        return bitmap;
                    }
                }
            }
            catch { return null; }
        }

        /// A bright, saturated color from the cover, for the level bars and progress.
        static Color AccentOf(Bitmap art)
        {
            double r = 0, g = 0, b = 0, weight = 0;
            for (int y = 0; y < art.Height; y += 8)
                for (int x = 0; x < art.Width; x += 8)
                {
                    var c = art.GetPixel(x, y);
                    float saturation = c.GetSaturation(), brightness = c.GetBrightness();
                    double w = saturation * saturation * (brightness > 0.2 && brightness < 0.9 ? 1 : 0.1) + 0.001;
                    r += c.R * w; g += c.G * w; b += c.B * w; weight += w;
                }
            var mean = Color.FromArgb((int)(r / weight), (int)(g / weight), (int)(b / weight));
            // Lift it so it reads on black.
            float hue = mean.GetHue(), sat = Math.Max(0.45f, mean.GetSaturation());
            return FromHsl(hue, sat, 0.62f);
        }

        static Color FromHsl(float h, float s, float l)
        {
            float c = (1 - Math.Abs(2 * l - 1)) * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = l - c / 2;
            float r, g, b;
            if (h < 60) { r = c; g = x; b = 0; } else if (h < 120) { r = x; g = c; b = 0; } else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; } else if (h < 300) { r = x; g = 0; b = c; } else { r = c; g = 0; b = x; }
            return Color.FromArgb((int)((r + m) * 255), (int)((g + m) * 255), (int)((b + m) * 255));
        }

        /// A readable name and an icon for an app id: the exe's own description and icon for
        /// desktop apps, the part after "!" for packaged ones.
        KeyValuePair<string, Bitmap> App(string appId)
        {
            KeyValuePair<string, Bitmap> found;
            if (apps.TryGetValue(appId, out found)) return found;
            string name = appId;
            Bitmap icon = null;
            if (appId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                name = appId.Substring(0, appId.Length - 4);
                try
                {
                    foreach (var process in Process.GetProcessesByName(name))
                    {
                        string path = process.MainModule.FileName;
                        var version = FileVersionInfo.GetVersionInfo(path);
                        if (!string.IsNullOrEmpty(version.FileDescription)) name = version.FileDescription;
                        using (var ico = Icon.ExtractAssociatedIcon(path)) icon = ico.ToBitmap();
                        break;
                    }
                }
                catch { }
            }
            else if (appId.Contains("!")) name = appId.Substring(appId.LastIndexOf('!') + 1);
            found = new KeyValuePair<string, Bitmap>(name, icon);
            apps[appId] = found;
            return found;
        }

        // MARK: Commands

        GlobalSystemMediaTransportControlsSession Session(string id)
        {
            foreach (var pair in live) if (pair.Key == id) return pair.Value;
            return null;
        }

        void Send(string id, Func<GlobalSystemMediaTransportControlsSession, Windows.Foundation.IAsyncOperation<bool>> command)
        {
            var session = Session(id);
            if (session == null) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { WinRT.Wait(command(session)); }
                catch (Exception e) { Program.Log("media: command failed, " + e.Message); }
                dirty.Set();
            });
        }

        public void TogglePlayPause(string id) { Send(id, s => s.TryTogglePlayPauseAsync()); }
        public void Next(string id) { Send(id, s => s.TrySkipNextAsync()); }
        public void Previous(string id) { Send(id, s => s.TrySkipPreviousAsync()); }
        public void Seek(string id, TimeSpan position)
        {
            var session = Session(id);
            if (session == null) return;
            long start = session.GetTimelineProperties().StartTime.Ticks;
            Send(id, s => s.TryChangePlaybackPositionAsync(start + position.Ticks));
        }

        /// Brings the player's window forward (desktop apps; packaged ones aren't found).
        public static void Activate(string appId)
        {
            if (appId == null || !appId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                foreach (var process in Process.GetProcessesByName(appId.Substring(0, appId.Length - 4)))
                {
                    var window = process.MainWindowHandle;
                    if (window == IntPtr.Zero) continue;
                    if (Native.IsIconic(window)) Native.ShowWindow(window, 9); // SW_RESTORE
                    Native.SetForegroundWindow(window);
                    return;
                }
            }
            catch { }
        }
    }
}
