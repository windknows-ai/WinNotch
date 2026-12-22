// The live activities WinNotch shows on its own: volume, brightness, charger plugged in or out,
// Bluetooth devices connecting, Caps Lock and microphone mute. Each can be
// turned off in Settings → Activities.
//
// Volume, brightness, Caps Lock and the microphone are "realtime": shown right away or not at
// all (their clock runs even while the pointer holds the notch open). Charging, Bluetooth and
// song changes wait their turn and get their full time on screen.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WinNotch
{
    [Flags]
    enum LiveKind
    {
        None = 0,
        // 64 was the low-battery alert (removed); LoadLiveSettings drops it from old settings.
        Volume = 1, Brightness = 2, Charging = 4, Bluetooth = 8, CapsLock = 16, Microphone = 32, Media = 128,
        Privacy = 256, Screenshot = 512, Agents = 1024,
        All = Volume | Brightness | Charging | Bluetooth | CapsLock | Microphone | Media | Privacy | Screenshot | Agents,
        /// Added after the first settings were saved: on for everyone until switched off.
        Newer = Screenshot,
        /// Off until chosen (in the Show menu or the settings): Claude Code and Codex at work,
        /// and the camera, microphone or location in use.
        Default = All & ~Agents & ~Privacy,
    }

    sealed partial class NotchWindow
    {
        LiveKind live = LiveKind.Default;
        bool gpuBackground;

        AudioWatcher audio;
        readonly BrightnessWatcher brightnessWatcher = new BrightnessWatcher();
        readonly BluetoothWatcher bluetooth = new BluetoothWatcher();
        IntPtr iconFont;

        bool capsKnown, capsOn;
        int lastAcLine = -1;
        int brightness = -1;
        string btName;
        bool btConnected;
        int btBattery = -1;

        // Fluent / MDL2 icon glyphs.
        const string IconMute = "", IconVolume0 = "", IconVolume1 = "", IconVolume2 = "", IconVolume3 = "";
        const string IconBrightness = "", IconBolt = "", IconBluetooth = "";
        const string IconMic = "", IconMicOff = "", IconWarning = "";

        static readonly Color Green = Color.FromArgb(48, 209, 88), Red = Color.FromArgb(255, 69, 58);
        static readonly Color Blue = Color.FromArgb(70, 155, 255), Amber = Color.FromArgb(255, 172, 60);

        internal LiveKind Live { get { return live; } }
        internal bool GpuBackground { get { return gpuBackground; } }
        bool LiveOn(LiveKind kind) { return (live & kind) != 0; }

        void LoadLiveSettings()
        {
            // Older settings may name "Alerts", which no longer exists: leave it out.
            string text = Settings.Get("live");
            if (text != null)
            {
                var names = new System.Collections.Generic.List<string>();
                foreach (string name in text.Split(','))
                    if (name.Trim() != "Alerts") names.Add(name.Trim());
                LiveKind saved;
                if (Enum.TryParse(string.Join(", ", names.ToArray()), out saved)) live = saved & LiveKind.All;
                // Saved before these existed: they start on.
                if (Settings.Get("liveNewer") == null) live |= LiveKind.Newer;
            }
            gpuBackground = Settings.Get("gpuBackground") == "true";
        }

        internal void SetLive(LiveKind kind, bool on)
        {
            live = on ? live | kind : live & ~kind;
            Settings.Set("live", live.ToString());
            Settings.Set("liveNewer", "1");
            UpdateSensorNeeds();
            UpdatePrivacy();
            UpdateTargetWidth(); // the privacy dots and the agents' group come and go with theirs
            StartAnimation();
        }

        internal void SetGpuBackground(bool watchGpu)
        {
            gpuBackground = watchGpu;
            Settings.Set("gpuBackground", watchGpu ? "true" : "false");
            UpdateSensorNeeds();
            sensors.Poke();
        }

        /// Starts the watchers (from OnShown; their events come back on this thread).
        void StartLive()
        {
            Action<Action> post = action =>
            {
                try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); } catch { }
            };
            audio = new AudioWatcher(post) { Fake = Program.Script != null };
            audio.OutputChanged += OnVolume;
            audio.InputMuteChanged += OnMicMute;
            audio.Start();
            if (Program.Script != null)
            {
                // A script's own: nothing of this computer's (the agents' timer is still wanted).
                StartAgents(null);
                return;
            }
            brightnessWatcher.Changed += OnBrightness;
            brightnessWatcher.Start(post);
            bluetooth.Changed += OnBluetooth;
            bluetooth.LowBattery += OnBluetoothLow;
            bluetooth.Start(post);
            SystemEvents.PowerModeChanged += OnPowerMode;
            livePost = post;
            UpdatePrivacy();
            StartScreenshots(post);
            StartAgents(post);
        }

        void StopLive()
        {
            SystemEvents.PowerModeChanged -= OnPowerMode;
            if (privacy != null) privacy.Stop();
            StopScreenshots();
            StopAgents();
            if (audio != null) audio.Stop();
            brightnessWatcher.Stop();
            bluetooth.Stop();
        }

        // MARK: Events

        void OnVolume(float level, bool muted)
        {
            if (!LiveOn(LiveKind.Volume)) return;
            if (MusicShowing || MixerOpen) { Render(); return; } // their own volume bars show it
            // Pointing at it holds it: drag its bar or turn the wheel to set the volume, click
            // anywhere else on it for the mixer.
            ShowActivity(new Activity
            {
                Key = "volume", Priority = 1, Duration = 1.6, Realtime = true, Width = 250, Interactive = true,
                Draw = (l, r, b, a) =>
                {
                    var bar = DrawLevel(muted ? IconMute : VolumeIcon(level), muted ? Color.FromArgb(150, 150, 150) : Color.White,
                        muted ? 0 : level, muted ? "Muted" : Math.Round(level * 100).ToString(), l, r, b, a);
                    float s = scale;
                    AddActivityHit(RectangleF.FromLTRB(l, 0, r, b), pt => OpenMixer(true));
                    if (bar.Width > 0)
                    {
                        volumeBar = bar;
                        AddActivityHit(new RectangleF(bar.X - 6 * s, 0, bar.Width + 12 * s, b), BeginVolume);
                    }
                },
            });
        }

        /// The wheel over the volume popup: 2% a notch.
        void OnVolumeWheel(MouseEventArgs e)
        {
            if (e.Delta == 0 || audio == null || !OnInteractiveActivity || activity.Key != "volume") return;
            audio.SetVolume(audio.Volume + (e.Delta > 0 ? 0.02f : -0.02f));
        }

        static string VolumeIcon(float level)
        {
            if (level <= 0.001f) return IconVolume0;
            if (level < 0.34f) return IconVolume1;
            if (level < 0.67f) return IconVolume2;
            return IconVolume3;
        }

        void OnBrightness(int level)
        {
            if (level == brightness) return;
            brightness = level;
            if (!LiveOn(LiveKind.Brightness)) return;
            ShowActivity(new Activity
            {
                Key = "brightness", Priority = 1, Duration = 1.6, Realtime = true, Width = 250,
                Draw = (l, r, b, a) => DrawLevel(IconBrightness, Color.White, level / 100f, level.ToString(), l, r, b, a),
            });
        }

        void OnMicMute(bool muted)
        {
            if (!LiveOn(LiveKind.Microphone)) return;
            ShowActivity(new Activity
            {
                Key = "mic", Priority = 2, Duration = 2, Realtime = true, Width = 240,
                Draw = (l, r, b, a) => DrawLine(muted ? IconMicOff : IconMic, muted ? Red : Color.White,
                    "Microphone", muted ? "Muted" : "On", muted ? Red : Color.FromArgb(150, 150, 150), l, r, b, a),
            });
        }

        void OnBluetooth(string name, bool connected, int batteryLevel)
        {
            if (!LiveOn(LiveKind.Bluetooth)) return;
            btName = name;
            btConnected = connected;
            btBattery = batteryLevel;
            float s = scale;
            float width = (Measure(name, fontValue) + Measure("Disconnected", fontLabel)) / s + 110;
            ShowActivity(new Activity
            {
                Key = "bluetooth", Priority = 2, Duration = connected ? 3.5 : 2.5, Width = Math.Max(240, width),
                Draw = (l, r, b, a) =>
                {
                    string status = !btConnected ? "Disconnected" : btBattery >= 0 ? btBattery + "%" : "Connected";
                    DrawLine(IconBluetooth, btConnected ? Blue : Color.FromArgb(150, 150, 150), btName, status,
                        btConnected && btBattery >= 0 && btBattery <= 20 ? Red : Color.FromArgb(150, 150, 150), l, r, b, a);
                },
            });
        }

        /// A connected device (headphones, a mouse) running low: at 20%, and again at 10%.
        void OnBluetoothLow(string name, int level)
        {
            if (!LiveOn(LiveKind.Bluetooth)) return;
            float s = scale;
            float width = (Measure(name, fontValue) + Measure("100% left", fontLabel)) / s + 110;
            ShowActivity(new Activity
            {
                Key = "bluetooth-low", Priority = 2, Duration = 4, Width = Math.Max(240, Math.Min(380, width)), Tint = level <= 10 ? Red : Color.Empty,
                Draw = (l, r, b, a) => DrawLine(IconBluetooth, Red, name, level + "% left", Red, l, r, b, a),
            });
        }

        void OnPowerMode(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.StatusChange) CheckCharger();
        }

        /// From the power event and the metrics tick: shows the charger being plugged in or out.
        void CheckCharger()
        {
            Native.SYSTEM_POWER_STATUS power;
            if (!Native.GetSystemPowerStatus(out power) || (power.BatteryFlag & 128) != 0 || power.BatteryLifePercent > 100) return;
            int ac = power.ACLineStatus;
            if (ac == lastAcLine || ac > 1) return;
            bool first = lastAcLine < 0;
            lastAcLine = ac;
            battery = power.BatteryLifePercent;
            charging = ac == 1;
            if (first || !LiveOn(LiveKind.Charging)) return;
            ShowCharging(charging, power.BatteryLifeTime);
        }

        void ShowCharging(bool plugged, int secondsLeft)
        {
            string left = !plugged && secondsLeft > 0
                ? (secondsLeft / 3600 > 0 ? secondsLeft / 3600 + " h " : "") + (secondsLeft / 60 % 60) + " min left"
                : null;
            ShowActivity(new Activity
            {
                Key = "charging", Priority = 2, Duration = 3, Width = plugged ? 260 : 300,
                Draw = (l, r, b, a) =>
                {
                    float s = scale;
                    int x = l + (int)Math.Round(4 * s);
                    if (plugged) x = PutIcon(IconBolt, Green, a, x, b) + (int)Math.Round(8 * s);
                    x = PutText(plugged ? "Charging" : "On battery", fontValue, 255, a, x, b, -1, true);
                    if (left != null) PutText(left, fontLabel, 165, a, x + (int)Math.Round(8 * s), b, -1, true);
                    int end = r - (int)Math.Round(4 * s);
                    int start = PutText(battery + "%", fontValue, 255, a, end, b, 1, true);
                    BatteryGlyph(start - (int)Math.Round(8 * s), b, a, plugged ? Green : battery <= 20 ? Red : Color.FromArgb(235, 235, 235), true);
                },
            });
        }

        // MARK: Polled checks

        /// From Poll: Caps Lock's toggle state.
        void CheckCapsLock()
        {
            bool on = (Native.GetKeyState(0x14) & 1) != 0; // VK_CAPITAL
            if (capsKnown && on == capsOn) return;
            bool first = !capsKnown;
            capsKnown = true;
            capsOn = on;
            if (!first && LiveOn(LiveKind.CapsLock)) ShowCaps(on);
        }

        void ShowCaps(bool on)
        {
            ShowActivity(new Activity
            {
                Key = "caps", Priority = 1, Duration = 1.5, Realtime = true, Width = 220,
                Draw = (l, r, b, a) =>
                {
                    float s = scale;
                    int x = l + (int)Math.Round(4 * s);
                    x = Keycap(x, b, a, on) + (int)Math.Round(10 * s);
                    PutText("Caps Lock", fontValue, 255, a, x, b, -1, true);
                    PutColored(on ? "On" : "Off", fontLabel, on ? Green : Color.FromArgb(165, 165, 165), a, r - (int)Math.Round(4 * s), b, 1);
                },
            });
        }

        // MARK: Drawing

        /// Icon, a level bar across the middle, and the value at the right (volume, brightness).
        RectangleF DrawLevel(string icon, Color iconColor, float level, string value, int l, int r, int b, float a)
        {
            float s = scale;
            int x = PutIcon(icon, iconColor, a, l + (int)Math.Round(4 * s), b) + (int)Math.Round(12 * s);
            int valueRight = r - (int)Math.Round(4 * s);
            int valueLeft = valueRight - Math.Max(Measure("100", fontValue), Measure(value, fontValue));
            PutText(value, fontValue, 255, a, valueRight, b, 1, true);
            int barRight = valueLeft - (int)Math.Round(12 * s);
            if (barRight - x < 20) return RectangleF.Empty;
            int h = Math.Max(3, (int)Math.Round(5 * s)), y = (b - h) / 2;
            using (var track = new SolidBrush(Gray(60, a)))
            using (var path = RoundRect(new RectangleF(x, y, barRight - x, h), h / 2f))
                cg.FillPath(track, path);
            float fill = (barRight - x) * Math.Max(0, Math.Min(1, level));
            if (fill >= 1)
                using (var brush = new SolidBrush(Dim(Color.White, a)))
                using (var path = RoundRect(new RectangleF(x, y, Math.Max(fill, h), h), h / 2f))
                    cg.FillPath(brush, path);
            return new RectangleF(x, y, barRight - x, h);
        }

        /// Icon, a title, and a status at the right (microphone, Bluetooth).
        void DrawLine(string icon, Color iconColor, string title, string status, Color statusColor, int l, int r, int b, float a)
        {
            float s = scale;
            int x = PutIcon(icon, iconColor, a, l + (int)Math.Round(4 * s), b) + (int)Math.Round(10 * s);
            int statusLeft = PutColored(status, fontLabel, statusColor, a, r - (int)Math.Round(4 * s), b, 1);
            // Long names are cut short rather than running into the status.
            string text = title;
            while (text.Length > 3 && x + Measure(text, fontValue) > statusLeft - (int)Math.Round(10 * s))
                text = text.Substring(0, text.Length - 2) + "…";
            PutText(text, fontValue, 255, a, x, b, -1, true);
        }

        int PutIcon(string glyph, Color color, float alpha, int x, int bottom)
        {
            return PutColored(glyph, iconFont, color, alpha, x, bottom, -1);
        }

        /// Text in a color (PutText only does greys), faded toward the notch's background.
        int PutColored(string text, IntPtr font, Color color, float alpha, int x, int bottom, int align, int top = 0)
        {
            int width = Measure(text, font);
            int start = align < 0 ? x : align > 0 ? x - width : x - width / 2;
            cg.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            IntPtr old = Native.SelectObject(contentDc, font);
            var c = Dim(color, alpha);
            Native.SetTextColor(contentDc, c.R | c.G << 8 | c.B << 16);
            var rect = new Native.RECT { Left = start, Top = top + rowOffset, Right = start + width + 2, Bottom = bottom + rowOffset };
            Native.DrawText(contentDc, text, -1, ref rect, 0x20 | 0x4 | 0x800 | 0x100); // SINGLELINE | VCENTER | NOPREFIX | NOCLIP
            Native.SelectObject(contentDc, old);
            Native.GdiFlush();
            return align > 0 ? start : start + width;
        }

        /// A small key with an "A" on it; lit when Caps Lock is on.
        int Keycap(int x, int bottom, float alpha, bool on)
        {
            float s = scale;
            int size = (int)Math.Round(17 * s), y = (bottom - size) / 2;
            using (var path = RoundRect(new RectangleF(x + 0.5f, y + 0.5f, size - 1, size - 1), 3.5f * s))
            {
                if (on) using (var fill = new SolidBrush(Dim(Green, alpha))) cg.FillPath(fill, path);
                using (var pen = new Pen(on ? Dim(Green, alpha) : Gray(150, alpha), 1f)) cg.DrawPath(pen, path);
            }
            PutColored("A", fontLabel, on ? Color.Black : Color.FromArgb(200, 200, 200), alpha, x + size / 2, bottom, 0);
            return x + size;
        }

        /// The header's battery shape at x, filled to the charge. right: x is its right edge.
        int BatteryGlyph(int x, int bottom, float alpha, Color level, bool right)
        {
            float s = scale;
            int bw = (int)Math.Round(22 * s), bh = (int)Math.Round(11 * s);
            int nubW = Math.Max(2, (int)Math.Round(1.6 * s)), nubH = (int)Math.Round(bh * 0.4);
            int bx = right ? x - bw - 1 - nubW : x, by = (bottom - bh) / 2;
            using (var pen = new Pen(Gray(150, alpha), 1f))
            using (var body = RoundRect(new RectangleF(bx + 0.5f, by + 0.5f, bw - 1, bh - 1), 2.5f * s))
                cg.DrawPath(pen, body);
            using (var nub = new SolidBrush(Gray(150, alpha)))
                cg.FillRectangle(nub, bx + bw + 1, by + (bh - nubH) / 2, nubW, nubH);
            int inset = 2;
            int fw = Math.Max(1, (int)Math.Round((bw - 2 * inset) * Math.Max(0, battery) / 100.0));
            using (var brush = new SolidBrush(Dim(level, alpha)))
            using (var bar = RoundRect(new RectangleF(bx + inset, by + inset, fw, bh - 2 * inset), 1.2f * s))
                cg.FillPath(brush, bar);
            return right ? bx : bx + bw + 1 + nubW;
        }

        // MARK: Testing (--activity-test NAME)

        void ShowTestActivity(string name)
        {
            switch (name)
            {
                case "volume": OnVolume(0.62f, false); break;
                case "burst":
                {
                    // Like holding a volume key: 15 changes, 120 ms apart.
                    var timer = new Timer { Interval = 120 };
                    int step = 0;
                    timer.Tick += delegate
                    {
                        OnVolume(0.30f + step * 0.02f, false);
                        if (++step == 15) timer.Stop();
                    };
                    timer.Start();
                    break;
                }
                case "muted": OnVolume(0.62f, true); break;
                case "brightness": brightness = -1; OnBrightness(80); break;
                case "charging": ShowCharging(true, -1); break;
                case "unplugged": ShowCharging(false, 3 * 3600 + 20 * 60); break;
                case "bluetooth": OnBluetooth("Headphones", true, 80); break;
                case "caps": ShowCaps(true); break; // as if switched on; the real key isn't touched
                case "mic": OnMicMute(true); break;
                case "song": if (NowPlaying != null) ShowSongActivity(NowPlaying); break;
                case "timer": StartTimer(); PhaseEnded(true); break; // a Pomodoro focus phase ending
                case "camera": ShowSensorUse(new SensorUse { Sensor = Sensor.Camera, App = "Camera", Key = "test" }); break;
                case "inuse": // as if the camera and the microphone had just been taken (until the next real change)
                    OnSensorUses(new System.Collections.Generic.List<SensorUse>
                    {
                        new SensorUse { Sensor = Sensor.Camera, App = "Camera", Key = "test-camera" },
                        new SensorUse { Sensor = Sensor.Microphone, App = "Voice Recorder", Key = "test-mic" },
                    });
                    break;
                case "lowbattery": OnBluetoothLow("Headphones", 18); break;
                case "agent": ShowAgentActivity("Claude finished", "WinNotch", Color.Empty, 4, "agent-done"); break;
                case "waiting": ShowAgentActivity("Codex needs you", "WinNotch", Amber, 8, "agent-waiting"); break;
                case "mixer": OpenMixer(true); break;
                case "hookoffer": ShowAgentHookOffer(); break;
                default: ShowMessage("test", "Live activities", "work", 3); break;
            }
        }
    }
}
