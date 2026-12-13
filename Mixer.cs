// The volume mixer: a page in the notch with the speakers' volume and each app's own, the way
// Windows' mixer has them, in the notch's look. A row each: the app's icon (click to mute it),
// its name, a slider with what it's playing right now drawn under it, and the level. The first
// row is the output device itself (with its battery, for Bluetooth headphones that report one).
//
// Opened from the volume popup (click it), the speaker in the music view, or right-click →
// Volume mixer. The wheel over a row turns it up or down.
//
// Per-app volume comes from Core Audio's sessions (IAudioSessionManager2): each app playing or
// ready to play sound has one or more, each with its own ISimpleAudioVolume and peak meter.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;

namespace WinNotch
{
    /// One app's sound: all of its sessions together.
    sealed class AppAudio
    {
        public string Key;     // the exe's name, or "system"
        public string Name;
        public string Path;    // for its icon (null for system sounds)
        public bool Active;    // playing right now
        public readonly List<object> Sessions = new List<object>(); // IAudioSessionControl2 RCWs

        // Made up, for scripts: no sessions; these instead.
        public bool Fake;
        public float FakeVolume;
        public bool FakeMuted;
        public Bitmap Icon;

        public float Volume
        {
            get
            {
                if (Fake) return FakeVolume;
                foreach (var session in Sessions)
                {
                    var volume = session as AudioSessions.ISimpleAudioVolume;
                    float level;
                    if (volume != null && volume.GetMasterVolume(out level) == 0) return level;
                }
                return 0;
            }
        }

        public bool Muted
        {
            get
            {
                if (Fake) return FakeMuted;
                foreach (var session in Sessions)
                {
                    var volume = session as AudioSessions.ISimpleAudioVolume;
                    bool muted;
                    if (volume != null && volume.GetMute(out muted) == 0) return muted;
                }
                return false;
            }
        }

        public float Peak
        {
            get
            {
                if (Fake)
                {
                    if (!Active || FakeMuted) return 0;
                    double t = Environment.TickCount / 1000.0 + Key.Length;
                    return (float)(0.4 + 0.3 * Math.Abs(Math.Sin(t * 3.1)) + 0.15 * Math.Sin(t * 11.3));
                }
                float most = 0;
                foreach (var session in Sessions)
                {
                    var meter = session as AudioSessions.IAudioMeterInformation;
                    float peak;
                    if (meter != null && meter.GetPeakValue(out peak) == 0) most = Math.Max(most, peak);
                }
                return most;
            }
        }

        public void SetVolume(float level)
        {
            if (Fake) { FakeVolume = Math.Max(0, Math.Min(1, level)); return; }
            var context = Guid.Empty;
            foreach (var session in Sessions)
            {
                var volume = session as AudioSessions.ISimpleAudioVolume;
                if (volume != null) volume.SetMasterVolume(Math.Max(0, Math.Min(1, level)), ref context);
            }
        }

        public void SetMute(bool mute)
        {
            if (Fake) { FakeMuted = mute; return; }
            var context = Guid.Empty;
            foreach (var session in Sessions)
            {
                var volume = session as AudioSessions.ISimpleAudioVolume;
                if (volume != null) volume.SetMute(mute, ref context);
            }
        }

        public void Release()
        {
            foreach (var session in Sessions) try { Marshal.ReleaseComObject(session); } catch { }
            Sessions.Clear();
        }
    }

    static class AudioSessions
    {
        /// The default output's name ("Speakers (Realtek(R) Audio)") and its apps, playing first.
        public static List<AppAudio> Read(out string device)
        {
            device = null;
            var apps = new List<AppAudio>();
            IMMDeviceEnumerator enumerator = null;
            IMMDevice endpoint = null;
            IAudioSessionManager2 manager = null;
            IAudioSessionEnumerator sessions = null;
            try
            {
                // By CLSID: Audio.cs has its own class for it, and the runtime keeps the first.
                enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
                if (enumerator.GetDefaultAudioEndpoint(0, 0, out endpoint) != 0 || endpoint == null) return apps;
                device = FriendlyName(endpoint);
                var iid = typeof(IAudioSessionManager2).GUID;
                object activated;
                if (endpoint.Activate(ref iid, 1, IntPtr.Zero, out activated) != 0) return apps;
                manager = activated as IAudioSessionManager2;
                if (manager == null || manager.GetSessionEnumerator(out sessions) != 0 || sessions == null) return apps;
                int count;
                sessions.GetCount(out count);
                var byKey = new Dictionary<string, AppAudio>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl2 session;
                    if (sessions.GetSession(i, out session) != 0 || session == null) continue;
                    int state;
                    session.GetState(out state);
                    bool system = session.IsSystemSoundsSession() == 0;
                    int pid;
                    session.GetProcessId(out pid);
                    string path = system ? null : PrivacyWatcher.ImagePath(pid);
                    if (state == 2 /* expired */ || (!system && path == null)) { Marshal.ReleaseComObject(session); continue; }
                    string key = system ? "system" : System.IO.Path.GetFileName(path);
                    AppAudio app;
                    if (!byKey.TryGetValue(key, out app))
                    {
                        string display = null;
                        if (!system) { try { session.GetDisplayName(out display); } catch { } }
                        // A display name that's a resource reference ("@%SystemRoot%...") isn't one to show.
                        if (display != null && (display.Length == 0 || display.StartsWith("@"))) display = null;
                        app = new AppAudio { Key = key, Path = path, Name = system ? "System sounds" : display ?? PrivacyWatcher.ExeName(path) };
                        byKey[key] = app;
                        apps.Add(app);
                    }
                    app.Active |= state == 1;
                    app.Sessions.Add(session);
                }
                // Playing first, then by name; system sounds last.
                apps.Sort((a, b) =>
                {
                    if ((a.Key == "system") != (b.Key == "system")) return a.Key == "system" ? 1 : -1;
                    if (a.Active != b.Active) return a.Active ? -1 : 1;
                    return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
                });
            }
            catch (Exception e) { Program.Log("mixer: " + e.Message); }
            finally
            {
                if (sessions != null) Marshal.ReleaseComObject(sessions);
                if (manager != null) Marshal.ReleaseComObject(manager);
                if (endpoint != null) Marshal.ReleaseComObject(endpoint);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            }
            return apps;
        }

        static string FriendlyName(IMMDevice endpoint)
        {
            IPropertyStore store = null;
            try
            {
                if (endpoint.OpenPropertyStore(0, out store) != 0 || store == null) return null;
                var key = new PropertyKey { Format = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 14 }; // PKEY_Device_FriendlyName
                PropVariant value;
                if (store.GetValue(ref key, out value) != 0) return null;
                try { return value.vt == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(value.pointer) : null; }
                finally { PropVariantClear(ref value); }
            }
            catch { return null; }
            finally { if (store != null) Marshal.ReleaseComObject(store); }
        }

        // MARK: COM

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
            [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        }

        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetAt(int index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PropertyKey { public Guid Format; public int Id; }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        struct PropVariant
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public IntPtr pointer;
        }

        [DllImport("ole32.dll")]
        static extern int PropVariantClear(ref PropVariant value);

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionManager2
        {
            [PreserveSig] int GetAudioSessionControl(IntPtr group, int flags, out IntPtr control);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr group, int flags, out IntPtr volume);
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
        }

        [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioSessionControl2
        {
            // IAudioSessionControl
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid context);
            [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
            [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid context);
            [PreserveSig] int GetGroupingParam(out Guid group);
            [PreserveSig] int SetGroupingParam(ref Guid group, ref Guid context);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr events);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr events);
            // IAudioSessionControl2
            [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetProcessId(out int pid);
            [PreserveSig] int IsSystemSoundsSession();
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float level, ref Guid context);
            [PreserveSig] int GetMasterVolume(out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioMeterInformation
        {
            [PreserveSig] int GetPeakValue(out float peak);
        }
    }

    sealed partial class NotchWindow
    {
        const float MixerW = 480f, MixerRowH = 30f;
        const int MixerRowsMost = 7; // apps listed at most (the device row comes on top)

        List<AppAudio> mixerApps = new List<AppAudio>();
        string mixerDevice;
        bool mixerPinned, mixerVisited;
        int mixerDragging = -1;            // the row being dragged (0 is the device), or -1
        readonly List<RectangleF> mixerBars = new List<RectangleF>(); // each row's slider, as drawn
        readonly Dictionary<string, float> mixerPeaks = new Dictionary<string, float>(); // eased, per row
        float mixerHeight;                 // the page's height, eased toward what its rows need
        System.Windows.Forms.Timer mixerTick;
        int mixerTicks;

        bool MixerOpen { get { return detailPage == DetailPage.Mixer && dTarget > 0.5; } }

        float MixerGoalHeight { get { return 8 + (1 + Math.Min(MixerRowsMost, mixerApps.Count)) * MixerRowH + 10; } }

        /// Opens the mixer page (pinned: waits for the pointer, then closes when it leaves).
        void OpenMixer(bool pinned)
        {
            if (MixerOpen) { mixerPinned |= pinned; return; }
            RefreshMixer();
            mixerHeight = MixerGoalHeight;
            if (dTarget > 0.5 || dp > 0.05)
            {
                pendingPage = DetailPage.Mixer;
                pendingPin = pinned;
                SetDetail(false);
                return;
            }
            detailPage = DetailPage.Mixer;
            mixerPinned = pinned;
            hovering = true;
            UpdateTargetWidth();
            SetDetail(true);
            Evaluate();
            StartMixerTick();
            Program.Log("mixer: open (" + mixerApps.Count + " apps)");
        }

        void StartMixerTick()
        {
            if (mixerTick == null)
            {
                // The meters move at 30 fps; the list of apps is read again every second.
                mixerTick = new System.Windows.Forms.Timer { Interval = 33 };
                mixerTick.Tick += delegate
                {
                    if (detailPage != DetailPage.Mixer || (dTarget < 0.5 && dp < 0.02))
                    {
                        mixerTick.Stop();
                        ReleaseMixer();
                        return;
                    }
                    if (++mixerTicks % 30 == 0 && mixerDragging < 0) { RefreshMixer(); StartAnimation(); }
                    if (dp > 0.9) Render();
                };
            }
            mixerTick.Start();
        }

        List<AppAudio> demoMixer;

        void RefreshMixer()
        {
            if (Program.Script != null)
            {
                // A script's: made-up apps, kept as they're changed.
                if (demoMixer == null)
                    demoMixer = new List<AppAudio>
                    {
                        DemoApp("music", "Music", "\uE8D6", Color.FromArgb(250, 45, 85), 0.8f, true),
                        DemoApp("call", "Video call", "\uE714", Color.FromArgb(40, 170, 90), 0.7f, true),
                        DemoApp("browser", "Browser", "\uE774", Color.FromArgb(40, 120, 230), 0.55f, false),
                        DemoApp("game", "Game", "\uE7FC", Color.FromArgb(130, 80, 220), 0.35f, false),
                    };
                mixerApps = new List<AppAudio>(demoMixer);
                mixerDevice = "Speakers";
                return;
            }
            string device;
            var apps = AudioSessions.Read(out device);
            foreach (var app in mixerApps) app.Release();
            mixerApps = apps;
            mixerDevice = device;
        }

        static AppAudio DemoApp(string key, string name, string glyph, Color color, float volume, bool active)
        {
            var icon = new Bitmap(36, 36, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(icon))
            using (var path = RoundRect(new RectangleF(0, 0, 36, 36), 9))
            using (var brush = new SolidBrush(color))
            using (var font = new Font("Segoe MDL2 Assets", 18, GraphicsUnit.Pixel))
            using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.FillPath(brush, path);
                g.DrawString(glyph, font, Brushes.White, new RectangleF(0, 1, 36, 36), format);
            }
            return new AppAudio { Key = key, Name = name, Active = active, Fake = true, FakeVolume = volume, Icon = icon };
        }

        void ReleaseMixer()
        {
            foreach (var app in mixerApps) app.Release();
            mixerApps = new List<AppAudio>();
            mixerPeaks.Clear();
        }

        /// Eases the page's height toward its rows. True when settled.
        bool StepMixer(double dt)
        {
            if (detailPage != DetailPage.Mixer) return true;
            float goal = MixerGoalHeight;
            if (mixerHeight <= 0 || Math.Abs(goal - mixerHeight) < 0.3f) { mixerHeight = goal; return true; }
            mixerHeight += (goal - mixerHeight) * (float)Math.Min(1, dt * 14);
            return false;
        }

        /// The page: the device's row, then a row per app.
        void DrawMixer(float x0, float w, float h, float rt, float alpha)
        {
            float s = scale;
            // Its own width, centered, however wide the header makes the notch.
            float inner = Math.Min(w - 2 * rt, MixerW * s) - 32 * s;
            float left = x0 + (w - inner) / 2, right = left + inner;
            float top = NotchH * s + 8 * s;
            mixerBars.Clear();

            // The device: its name, a Bluetooth battery if one matches, the master volume.
            string device = mixerDevice ?? "Speakers";
            int battery = -1;
            foreach (var pair in bluetooth.Batteries())
                if (device.IndexOf(pair.Key, StringComparison.OrdinalIgnoreCase) >= 0) battery = pair.Value;
            float level = mixerDragging == 0 ? volumeFraction : audio != null ? audio.Volume : 0;
            bool muted = audio != null && audio.OutputMuted;
            MixerRow(0, null, muted ? IconMute : VolumeIcon(level), device, battery >= 0 ? battery + "%" : null, level, muted,
                audio != null ? audio.Peak() : 0, left, top, right, alpha, true);

            for (int i = 0; i < mixerApps.Count && i < MixerRowsMost; i++)
            {
                var app = mixerApps[i];
                float y = top + (i + 1) * MixerRowH * s;
                if (y + MixerRowH * s > h) break; // still growing
                MixerRow(i + 1, app, null, app.Name, null, mixerDragging == i + 1 ? volumeFraction : app.Volume, app.Muted, app.Peak, left, y, right, alpha, false);
            }
            if (mixerApps.Count == 0)
                PutText("No apps are playing sound", fontSmall, 115, alpha, (int)Math.Round((left + right) / 2), (int)Math.Round(top + 2 * MixerRowH * s - 6 * s), 0, true, (int)Math.Round(top + MixerRowH * s));
        }

        void MixerRow(int index, AppAudio app, string glyph, string name, string note, float level, bool muted, float peak, float left, float y, float right, float alpha, bool device)
        {
            float s = scale, rowH = MixerRowH * s, cy = y + rowH / 2;
            // The icon: the app's own, or the speaker's glyph; a click mutes it.
            float icon = 18 * s;
            var iconRect = new RectangleF(left, cy - icon / 2, icon, icon);
            float iconAlpha = alpha * (muted ? 0.35f : 1);
            if (glyph != null)
                PutColored(glyph, iconFont, muted ? Color.FromArgb(150, 150, 150) : Color.White, alpha, (int)Math.Round(left + icon / 2), (int)Math.Round(cy + 9 * s), 0, (int)Math.Round(cy - 9 * s));
            else
            {
                var image = app.Icon ?? (app.Path != null ? FileIcon(app.Path, (int)Math.Round(icon * 2)) : null);
                if (image != null)
                {
                    var old = cg.InterpolationMode;
                    cg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    using (var att = new System.Drawing.Imaging.ImageAttributes())
                    {
                        att.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = iconAlpha });
                        cg.DrawImage(image, Rectangle.Round(iconRect), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, att);
                    }
                    cg.InterpolationMode = old;
                }
                else PutColored(IconVolume2, iconFont, Color.FromArgb(muted ? 110 : 200, 200, 200), alpha, (int)Math.Round(left + icon / 2), (int)Math.Round(cy + 9 * s), 0, (int)Math.Round(cy - 9 * s));
                if (muted)
                    using (var pen = new Pen(Dim(Red, alpha), 1.6f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        cg.DrawLine(pen, iconRect.Left + 1 * s, iconRect.Bottom - 1 * s, iconRect.Right - 1 * s, iconRect.Top + 1 * s);
            }
            AddHit(RectangleF.Inflate(iconRect, 6 * s, 6 * s), pt => ToggleMixerMute(index), "mute" + index);

            // The name (and the battery), then the slider and the level.
            float nameX = left + icon + 10 * s, nameW = 150 * s;
            int textBottom = (int)Math.Round(cy + 9 * s), textTop = (int)Math.Round(cy - 9 * s);
            int nameEnd = PutText(Fit(name, device ? fontValue : fontLabel, (int)nameW - (note != null ? Measure(note, fontSmall) + (int)Math.Round(6 * s) : 0)),
                device ? fontValue : fontLabel, muted ? 130 : device ? 245 : 215, alpha, (int)Math.Round(nameX), textBottom, -1, true, textTop);
            if (note != null) PutText(note, fontSmall, 130, alpha, nameEnd + (int)Math.Round(6 * s), textBottom, -1, true, textTop);

            string value = Math.Round(level * 100).ToString(English);
            int valueW = Measure("100", fontLabel);
            float barX = nameX + nameW + 8 * s, barRight = right - valueW - 12 * s;
            PutText(value, fontLabel, muted ? 110 : 200, alpha, (int)Math.Round(right), textBottom, 1, true, textTop);
            if (barRight - barX < 30 * s) return;
            float bh = Math.Max(3, (float)Math.Round(4 * s)), by = cy - bh / 2;
            var bar = new RectangleF(barX, by, barRight - barX, bh);
            while (mixerBars.Count <= index) mixerBars.Add(RectangleF.Empty);
            mixerBars[index] = bar;
            using (var track = new SolidBrush(Gray(52, alpha)))
            using (var path = RoundRect(bar, bh / 2)) cg.FillPath(track, path);
            if (level > 0.005f)
                using (var fill = new SolidBrush(muted ? Gray(95, alpha) : Dim(Color.FromArgb(225, 225, 225), alpha)))
                using (var path = RoundRect(new RectangleF(bar.X, by, Math.Max(bh, bar.Width * level), bh), bh / 2)) cg.FillPath(fill, path);

            // What it's playing, as a thin glow under the slider: up fast, down slowly.
            string key = app != null ? app.Key : "device";
            float shown;
            mixerPeaks.TryGetValue(key, out shown);
            // (The square root: quiet music still shows, the way a level meter reads.)
            float goal = muted ? 0 : Math.Min(1, (float)Math.Sqrt(peak * (device ? 1 : Math.Max(0.15f, level))) * 1.1f);
            shown = goal > shown ? goal : shown + (goal - shown) * 0.18f;
            mixerPeaks[key] = shown;
            if (shown > 0.01f)
            {
                float mh = Math.Max(2, (float)Math.Round(2 * s));
                var color = Color.FromArgb(48, 209, 88);
                using (var brush = new SolidBrush(Dim(color, alpha * 0.9f)))
                using (var path = RoundRect(new RectangleF(bar.X, by + bh + 3 * s, Math.Max(mh, bar.Width * shown), mh), mh / 2)) cg.FillPath(brush, path);
            }
            AddHit(new RectangleF(bar.X - 6 * s, y + 2 * s, bar.Width + 12 * s, rowH - 4 * s), pt => BeginMixer(index, pt), "mixer" + index);
        }

        void ToggleMixerMute(int index)
        {
            if (index == 0)
            {
                if (audio != null) audio.SetMute(!audio.OutputMuted);
            }
            else if (index - 1 < mixerApps.Count)
            {
                var app = mixerApps[index - 1];
                app.SetMute(!app.Muted);
                Program.Log("mixer: " + (app.Muted ? "muted" : "unmuted") + " an app");
            }
            Render();
        }

        void BeginMixer(int index, PointF point)
        {
            mixerDragging = index;
            Capture = true;
            MoveMixer(point.X);
        }

        void MoveMixer(float x)
        {
            if (mixerDragging < 0 || mixerDragging >= mixerBars.Count) return;
            var bar = mixerBars[mixerDragging];
            volumeFraction = bar.Width > 0 ? Math.Max(0, Math.Min(1, (x - bar.X) / bar.Width)) : 0;
            SetMixerLevel(mixerDragging, volumeFraction);
            Render();
        }

        void SetMixerLevel(int index, float level)
        {
            if (index == 0) { if (audio != null) audio.SetVolume(level); }
            else if (index - 1 < mixerApps.Count) mixerApps[index - 1].SetVolume(level);
        }

        void EndMixer()
        {
            Program.Log("mixer: row " + mixerDragging + " at " + Math.Round(volumeFraction * 100) + "%");
            mixerDragging = -1;
            Capture = false;
            Render();
        }

        /// The wheel over a row: 2% a notch.
        void OnMixerWheel(System.Windows.Forms.MouseEventArgs e)
        {
            if (!MixerOpen || dp < 0.9 || e.Delta == 0) return;
            float s = scale, top = NotchH * s + 8 * s;
            int index = (int)Math.Floor((e.Y - top) / (MixerRowH * s));
            if (index < 0 || index >= mixerBars.Count || mixerBars[index].IsEmpty) return;
            float now = index == 0 ? (audio != null ? audio.Volume : 0) : mixerApps[index - 1].Volume;
            SetMixerLevel(index, now + (e.Delta > 0 ? 0.02f : -0.02f));
            Render();
        }

        void CloseMixer()
        {
            mixerPinned = false;
            dwellBlocked = true;
            if (MixerOpen) SetDetail(false);
            Evaluate();
        }
    }
}
