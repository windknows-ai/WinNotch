// Which apps are using the camera, the microphone or the location right now, the way the
// iPhone's green and orange dots tell you.
//
// Windows records it for its own privacy settings: under
// HKCU\...\CapabilityAccessManager\ConsentStore\<webcam|microphone|location>, each app (packaged
// apps by package name, the rest under NonPackaged by their exe's path with # for \) has
// LastUsedTimeStart and LastUsedTimeStop; while it's in use, the stop time is 0. The key is
// watched for changes (RegNotifyChangeKeyValue), so nothing is polled. An app that crashed
// mid-use never gets its stop time, so an entry only counts while its program is running.
//
// While something is in use, a dot for it shows in the header (and on the bump), and when an
// app starts using one, the notch says so for a moment.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace WinNotch
{
    enum Sensor { Camera, Microphone, Location }

    sealed class SensorUse
    {
        public Sensor Sensor;
        public string App;   // a name to show
        public string Key;   // the registry entry's name, to tell uses apart
    }

    sealed class PrivacyWatcher
    {
        const string Store = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore";
        static readonly string[] Capabilities = { "webcam", "microphone", "location" };

        /// Everything in use, after each change.
        public event Action<List<SensorUse>> Changed;

        Thread thread;
        volatile bool stopping;
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        string lastKey; // null: the first scan is always reported

        public void Start(Action<Action> post)
        {
            thread = new Thread(() => Run(post)) { IsBackground = true, Name = "privacy" };
            thread.Start();
        }

        public void Stop()
        {
            stopping = true;
            wake.Set();
        }

        void Run(Action<Action> post)
        {
            RegistryKey key = null;
            try { key = Registry.CurrentUser.OpenSubKey(Store); } catch { }
            if (key == null) { Program.Log("privacy: no consent store"); return; }
            using (key)
            using (var changed = new AutoResetEvent(false))
            {
                var handles = new WaitHandle[] { changed, wake };
                while (!stopping)
                {
                    // Asked for again after every change: the notification fires once.
                    int result = RegNotifyChangeKeyValue(key.Handle.DangerousGetHandle(), true, 0x1 | 0x4, changed.SafeWaitHandle.DangerousGetHandle(), true);
                    Report(post);
                    if (result != 0) { Program.Log("privacy: can't watch (" + result + ")"); return; }
                    WaitHandle.WaitAny(handles);
                    // A few values change at once when an app starts or stops: let them land.
                    Thread.Sleep(150);
                }
            }
        }

        void Report(Action<Action> post)
        {
            List<SensorUse> uses;
            try { uses = Scan(); }
            catch (Exception e) { Program.Log("privacy: " + e.Message); return; }
            var names = new StringBuilder();
            foreach (var use in uses) names.Append(use.Sensor).Append(':').Append(use.Key).Append(' ');
            string now = names.ToString();
            if (now == lastKey) return;
            lastKey = now;
            Program.Log("privacy: in use " + (uses.Count == 0 ? "nothing" : uses.Count + " (" + string.Join(", ", uses.ConvertAll(u => u.Sensor + " " + u.App).ToArray()) + ")"));
            post(() => { if (Changed != null) Changed(uses); });
        }

        static List<SensorUse> Scan()
        {
            var uses = new List<SensorUse>();
            Dictionary<string, List<string>> running = null; // exe name → full paths, read once if needed
            for (int c = 0; c < Capabilities.Length; c++)
            {
                using (var cap = Registry.CurrentUser.OpenSubKey(Store + "\\" + Capabilities[c]))
                {
                    if (cap == null) continue;
                    foreach (string name in cap.GetSubKeyNames())
                    {
                        if (name == "NonPackaged")
                        {
                            using (var np = cap.OpenSubKey(name))
                                if (np != null)
                                    foreach (string exe in np.GetSubKeyNames())
                                    {
                                        if (!InUse(np, exe)) continue;
                                        string path = exe.Replace('#', '\\');
                                        if (running == null) running = RunningPaths();
                                        List<string> paths;
                                        if (!running.TryGetValue(Path.GetFileName(path).ToLowerInvariant(), out paths)) continue;
                                        if (!paths.Exists(p => p == null || string.Equals(p, path, StringComparison.OrdinalIgnoreCase))) continue;
                                        uses.Add(new SensorUse { Sensor = (Sensor)c, App = ExeName(path), Key = exe });
                                    }
                            continue;
                        }
                        if (!InUse(cap, name)) continue;
                        // A packaged app: "Publisher.AppName_hash". Running if a process lives
                        // in its package's folder under WindowsApps.
                        string family = name.Split('_')[0];
                        if (running == null) running = RunningPaths();
                        bool alive = false;
                        foreach (var list in running.Values)
                            foreach (string p in list)
                                if (p != null && p.IndexOf("\\WindowsApps\\" + family + "_", StringComparison.OrdinalIgnoreCase) >= 0) { alive = true; break; }
                        if (!alive) continue;
                        uses.Add(new SensorUse { Sensor = (Sensor)c, App = PackageName(family), Key = name });
                    }
                }
            }
            return uses;
        }

        static bool InUse(RegistryKey parent, string name)
        {
            using (var app = parent.OpenSubKey(name))
            {
                if (app == null) return false;
                object start = app.GetValue("LastUsedTimeStart"), stop = app.GetValue("LastUsedTimeStop");
                return start is long && (long)start != 0 && stop is long && (long)stop == 0;
            }
        }

        /// Every running program's path, by its file name (null where it can't be read).
        static Dictionary<string, List<string>> RunningPaths()
        {
            var result = new Dictionary<string, List<string>>();
            foreach (var process in Process.GetProcesses())
            {
                string path = null;
                try { path = ImagePath(process.Id); } catch { }
                string name = path != null ? Path.GetFileName(path).ToLowerInvariant() : process.ProcessName.ToLowerInvariant() + ".exe";
                List<string> list;
                if (!result.TryGetValue(name, out list)) result[name] = list = new List<string>();
                list.Add(path);
                process.Dispose();
            }
            return result;
        }

        internal static string ImagePath(int pid)
        {
            IntPtr handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (handle == IntPtr.Zero) return null;
            try
            {
                var text = new StringBuilder(1024);
                int size = text.Capacity;
                return QueryFullProcessImageName(handle, 0, text, ref size) ? text.ToString() : null;
            }
            finally { CloseHandle(handle); }
        }

        /// The program's own name for itself ("Discord", "Zoom Workplace"), else its file name.
        internal static string ExeName(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    var info = FileVersionInfo.GetVersionInfo(path);
                    string description = (info.FileDescription ?? "").Trim();
                    if (description.Length > 1 && description.Length <= 40) return description;
                    string product = (info.ProductName ?? "").Trim();
                    if (product.Length > 1 && product.Length <= 40) return product;
                }
            }
            catch { }
            return Path.GetFileNameWithoutExtension(path);
        }

        /// "Microsoft.WindowsCamera" → "Windows Camera".
        static string PackageName(string family)
        {
            string last = family.Substring(family.LastIndexOf('.') + 1);
            var text = new StringBuilder();
            for (int i = 0; i < last.Length; i++)
            {
                if (i > 0 && char.IsUpper(last[i]) && !char.IsUpper(last[i - 1])) text.Append(' ');
                text.Append(last[i]);
            }
            return text.ToString();
        }

        [DllImport("advapi32.dll")]
        static extern int RegNotifyChangeKeyValue(IntPtr key, bool watchSubtree, int filter, IntPtr evt, bool asynchronous);

        [DllImport("kernel32.dll")]
        static extern IntPtr OpenProcess(int access, bool inherit, int pid);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);
    }

    sealed partial class NotchWindow
    {
        readonly PrivacyWatcher privacy = new PrivacyWatcher();
        List<SensorUse> sensorUses = new List<SensorUse>();
        bool privacyStarted;

        static readonly Color CameraColor = Color.FromArgb(48, 209, 88), MicColor = Color.FromArgb(255, 159, 10), LocationColor = Color.FromArgb(10, 132, 255);
        const string IconCamera = "", IconMicrophone = "", IconLocation = "";

        static Color SensorColor(Sensor sensor)
        {
            return sensor == Sensor.Camera ? CameraColor : sensor == Sensor.Microphone ? MicColor : LocationColor;
        }

        void StartPrivacy(Action<Action> post)
        {
            privacy.Changed += OnSensorUses;
            privacy.Start(post);
        }

        void OnSensorUses(List<SensorUse> uses)
        {
            var before = sensorUses;
            sensorUses = uses;
            bool first = !privacyStarted;
            privacyStarted = true;
            UpdateTargetWidth(); // the dots join the header, or leave it
            StartAnimation();
            Render();
            if (first || !LiveOn(LiveKind.Privacy)) return;
            // An app that just started using something: say so, the camera first.
            SensorUse news = null;
            foreach (var use in uses)
                if (!before.Exists(b => b.Sensor == use.Sensor && b.Key == use.Key)
                    && (news == null || use.Sensor < news.Sensor)) news = use;
            if (news != null) ShowSensorUse(news);
        }

        void ShowSensorUse(SensorUse use)
        {
            string title = use.Sensor == Sensor.Camera ? "Camera" : use.Sensor == Sensor.Microphone ? "Microphone" : "Location";
            string icon = use.Sensor == Sensor.Camera ? IconCamera : use.Sensor == Sensor.Microphone ? IconMicrophone : IconLocation;
            float s = scale;
            float width = (Measure(title, fontValue) + Measure(use.App, fontLabel)) / s + 100;
            ShowActivity(new Activity
            {
                Key = "privacy", Priority = 2, Duration = 2.5, Width = Math.Max(240, Math.Min(380, width)),
                Draw = (l, r, b, a) => DrawLine(icon, SensorColor(use.Sensor), title, use.App, Color.FromArgb(150, 150, 150), l, r, b, a),
            });
        }

        /// Which sensors are in use, in a fixed order: camera, microphone, location.
        List<Sensor> SensorsInUse()
        {
            var result = new List<Sensor>();
            if (!LiveOn(LiveKind.Privacy)) return result;
            foreach (Sensor sensor in new[] { Sensor.Camera, Sensor.Microphone, Sensor.Location })
                if (sensorUses.Exists(u => u.Sensor == sensor)) result.Add(sensor);
            return result;
        }

        /// The Privacy group in the header: a dot for each sensor in use.
        int DrawPrivacyGroup(int x, int bottom, float alpha, bool draw)
        {
            float s = scale, d = 7 * s, gap = 5 * s;
            var inUse = SensorsInUse();
            float cy = bottom / 2f;
            for (int i = 0; i < inUse.Count; i++)
            {
                if (draw)
                    using (var brush = new SolidBrush(Dim(SensorColor(inUse[i]), alpha)))
                        cg.FillEllipse(brush, x + i * (d + gap), cy - d / 2, d, d);
            }
            return x + (int)Math.Round(inUse.Count * d + Math.Max(0, inUse.Count - 1) * gap);
        }

        /// Small marks on the bump (while it's closed) for what's going on: a dot for each sensor
        /// in use, a short dash for each agent at work.
        void DrawBumpDots(Graphics g, float x0, float w, float h, float q)
        {
            if (q >= 0.3f) return;
            var dots = SensorsInUse().ConvertAll(SensorColor);
            var dashes = AgentDots();
            if (dots.Count + dashes.Count == 0) return;
            float s = scale, d = Math.Min(3.4f * s, h * 0.62f), dash = 8 * s, gap = 3.2f * s;
            float total = dots.Count * d + dashes.Count * dash + (dots.Count + dashes.Count - 1) * gap;
            float x = x0 + (w - total) / 2, y = (h - d) / 2;
            float a = 1 - q / 0.3f;
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            foreach (var color in dashes)
            {
                using (var brush = new SolidBrush(Color.FromArgb((int)(255 * a), color)))
                using (var path = RoundRect(new RectangleF(x, y, dash, d), d / 2)) g.FillPath(brush, path);
                x += dash + gap;
            }
            foreach (var color in dots)
            {
                using (var brush = new SolidBrush(Color.FromArgb((int)(255 * a), color))) g.FillEllipse(brush, x, y, d, d);
                x += d + gap;
            }
            g.SmoothingMode = old;
        }

        string BumpDotsKey()
        {
            var text = new StringBuilder();
            foreach (var sensor in SensorsInUse()) text.Append(sensor).Append(',');
            foreach (var c in AgentDots()) text.Append(c.ToArgb()).Append(',');
            return text.ToString();
        }
    }
}
