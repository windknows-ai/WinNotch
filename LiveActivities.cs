// The live activities WinNotch shows on its own: volume, brightness, charger plugged in or out,
// Bluetooth devices connecting, Caps Lock, microphone mute, and alerts for a hot CPU/GPU or a
// low battery. Each can be turned off in Settings → Activities.
//
// Volume, brightness, Caps Lock and the microphone are "realtime": shown right away or not at
// all (their clock runs even while the pointer holds the notch open). Charging, Bluetooth and
// alerts wait their turn and get their full time on screen.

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
        Volume = 1, Brightness = 2, Charging = 4, Bluetooth = 8, CapsLock = 16, Microphone = 32, Alerts = 64, Media = 128,
        All = Volume | Brightness | Charging | Bluetooth | CapsLock | Microphone | Alerts | Media,
    }

    sealed partial class NotchWindow
    {
        LiveKind live = LiveKind.All;
        // Defaults sit just under where laptop chips start to throttle: many idle in the 80s.
        int alertCpu = 95, alertGpu = 87, alertBattery = 20;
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

        // Alerts: armed again once the reading falls a few degrees (or percent) back, and a
        // temperature alert doesn't repeat within 10 minutes.
        bool cpuAlerted, gpuAlerted, batteryAlerted, batteryCritical;
        double cpuAlertTime = -1e9, gpuAlertTime = -1e9;
        const double AlertCooldown = 600;

        // Fluent / MDL2 icon glyphs.
        const string IconMute = "", IconVolume0 = "", IconVolume1 = "", IconVolume2 = "", IconVolume3 = "";
        const string IconBrightness = "", IconBolt = "", IconBluetooth = "";
        const string IconMic = "", IconMicOff = "", IconWarning = "";

        static readonly Color Green = Color.FromArgb(48, 209, 88), Red = Color.FromArgb(255, 69, 58);
        static readonly Color Blue = Color.FromArgb(70, 155, 255), Amber = Color.FromArgb(255, 172, 60);

        internal LiveKind Live { get { return live; } }
        internal int AlertCpu { get { return alertCpu; } }
        internal int AlertGpu { get { return alertGpu; } }
        internal int AlertBattery { get { return alertBattery; } }
        internal bool GpuBackground { get { return gpuBackground; } }
        bool LiveOn(LiveKind kind) { return (live & kind) != 0; }

        void LoadLiveSettings()
        {
            LiveKind saved;
            if (Enum.TryParse(Settings.Get("live"), out saved)) live = saved;
            int value;
            if (int.TryParse(Settings.Get("alertCpu"), out value)) alertCpu = value;
            if (int.TryParse(Settings.Get("alertGpu"), out value)) alertGpu = value;
            if (int.TryParse(Settings.Get("alertBattery"), out value)) alertBattery = value;
            gpuBackground = Settings.Get("gpuBackground") == "true";
        }

        internal void SetLive(LiveKind kind, bool on)
        {
            live = on ? live | kind : live & ~kind;
            Settings.Set("live", live.ToString());
            UpdateSensorNeeds();
        }

        internal void SetAlerts(int cpuLimit, int gpuLimit, int batteryLimit, bool watchGpu)
        {
            alertCpu = cpuLimit;
            alertGpu = gpuLimit;
            alertBattery = batteryLimit;
            gpuBackground = watchGpu;
            Settings.Set("alertCpu", cpuLimit.ToString());
            Settings.Set("alertGpu", gpuLimit.ToString());
            Settings.Set("alertBattery", batteryLimit.ToString());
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
            audio = new AudioWatcher(post);
            audio.OutputChanged += OnVolume;
            audio.InputMuteChanged += OnMicMute;
            audio.Start();
            brightnessWatcher.Changed += OnBrightness;
            brightnessWatcher.Start(post);
            bluetooth.Changed += OnBluetooth;
            bluetooth.Start(post);
            SystemEvents.PowerModeChanged += OnPowerMode;
        }

        void StopLive()
        {
            SystemEvents.PowerModeChanged -= OnPowerMode;
            if (audio != null) audio.Stop();
            brightnessWatcher.Stop();
            bluetooth.Stop();
        }

        // MARK: Events

        void OnVolume(float level, bool muted)
        {
            if (!LiveOn(LiveKind.Volume)) return;
            if (MusicShowing) { Render(); return; } // the music view's own volume bar shows it
            ShowActivity(new Activity
            {
                Key = "volume", Priority = 1, Duration = 1.6, Realtime = true, Width = 250,
                Draw = (l, r, b, a) => DrawLevel(muted ? IconMute : VolumeIcon(level), muted ? Color.FromArgb(150, 150, 150) : Color.White,
                    muted ? 0 : level, muted ? "Muted" : Math.Round(level * 100).ToString(), l, r, b, a),
            });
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
                    if (left != null) PutText(left, fontLabel, 150, a, x + (int)Math.Round(8 * s), b, -1, true);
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
                    PutColored(on ? "On" : "Off", fontLabel, on ? Green : Color.FromArgb(150, 150, 150), a, r - (int)Math.Round(4 * s), b, 1);
                },
            });
        }

        /// From the metrics tick: temperatures and battery against their limits.
        void CheckAlerts()
        {
            if (!LiveOn(LiveKind.Alerts)) return;
            Alert("cpu", "CPU", sensors.CpuTemp, alertCpu, ref cpuAlerted, ref cpuAlertTime);
            Alert("gpu", "GPU", sensors.GpuTemp, alertGpu, ref gpuAlerted, ref gpuAlertTime);

            if (battery < 0) return;
            if (charging || battery > alertBattery + 3) { batteryAlerted = batteryCritical = false; return; }
            int critical = Math.Max(5, alertBattery / 2);
            if (battery <= critical && !batteryCritical) { batteryCritical = batteryAlerted = true; ShowBatteryAlert(true); }
            else if (battery <= alertBattery && !batteryAlerted) { batteryAlerted = true; ShowBatteryAlert(false); }
        }

        void Alert(string key, string label, float value, int limit, ref bool alerted, ref double lastTime)
        {
            if (float.IsNaN(value)) return;
            if (value < limit - 5) { alerted = false; return; }
            if (alerted || value < limit || Now - lastTime < AlertCooldown) return;
            alerted = true;
            lastTime = Now;
            ShowHotAlert(key, label, value);
        }

        void ShowHotAlert(string key, string label, float value)
        {
            ShowActivity(new Activity
            {
                Key = "alert-" + key, Priority = 3, Duration = 6, Width = 260, Tint = Red,
                Draw = (l, r, b, a) => DrawLine(IconWarning, Color.FromArgb(255, 200, 190), label + " " + Math.Round(value) + "°C",
                    "Running hot", Color.FromArgb(255, 200, 190), l, r, b, a),
            });
        }

        void ShowBatteryAlert(bool critical)
        {
            ShowActivity(new Activity
            {
                Key = "alert-battery", Priority = 3, Duration = 6, Width = 270, Tint = critical ? Red : Amber,
                Draw = (l, r, b, a) =>
                {
                    float s = scale;
                    int x = l + (int)Math.Round(4 * s);
                    x = BatteryGlyph(x, b, a, Color.White, false) + (int)Math.Round(10 * s);
                    x = PutText("Battery " + battery + "%", fontValue, 255, a, x, b, -1, true);
                    PutColored(critical ? "Plug in now" : "Plug in soon", fontLabel, Color.FromArgb(255, 220, 200), a, r - (int)Math.Round(4 * s), b, 1);
                },
            });
        }

        // MARK: Drawing

        /// Icon, a level bar across the middle, and the value at the right (volume, brightness).
        void DrawLevel(string icon, Color iconColor, float level, string value, int l, int r, int b, float a)
        {
            float s = scale;
            int x = PutIcon(icon, iconColor, a, l + (int)Math.Round(4 * s), b) + (int)Math.Round(12 * s);
            int valueRight = r - (int)Math.Round(4 * s);
            int valueLeft = valueRight - Math.Max(Measure("100", fontValue), Measure(value, fontValue));
            PutText(value, fontValue, 255, a, valueRight, b, 1, true);
            int barRight = valueLeft - (int)Math.Round(12 * s);
            if (barRight - x < 20) return;
            int h = Math.Max(3, (int)Math.Round(5 * s)), y = (b - h) / 2;
            using (var track = new SolidBrush(Gray(60, a)))
            using (var path = RoundRect(new RectangleF(x, y, barRight - x, h), h / 2f))
                cg.FillPath(track, path);
            float fill = (barRight - x) * Math.Max(0, Math.Min(1, level));
            if (fill >= 1)
                using (var brush = new SolidBrush(Dim(Color.White, a)))
                using (var path = RoundRect(new RectangleF(x, y, Math.Max(fill, h), h), h / 2f))
                    cg.FillPath(brush, path);
        }

        /// Icon, a title, and a status at the right (microphone, Bluetooth, alerts).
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
                case "hot": ShowHotAlert("cpu", "CPU", 94); break;
                case "song": if (NowPlaying != null) ShowSongActivity(NowPlaying); break;
                case "battery": ShowBatteryAlert(false); break;
                case "timer": StartTimer(); PhaseEnded(true); break; // a Pomodoro focus phase ending
                default: ShowMessage("test", "Live activities", "work", 3); break;
            }
        }
    }
}
