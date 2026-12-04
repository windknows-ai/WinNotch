// The music visualizer: what's coming out of the speakers, as a spectrum, in one of several
// styles (bars, mirrored bars, a liquid wave, LED dots, an oscilloscope line).
//
// Spectrum captures the default output with WASAPI loopback on a thread of its own, mixes it to
// mono and runs a 2048-point FFT about 60 times a second, into log-spaced bands with an
// automatic gain (so it looks the same at any volume). It only runs while a visualizer is on
// screen and something plays; otherwise no audio is read at all. Nothing is recorded or kept:
// each window of samples is overwritten by the next.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinNotch
{
    enum VisualizerStyle { Off, Bars, Mirror, Wave, Dots, Scope }

    sealed class Spectrum
    {
        public const int Bands = 64;
        public const int WaveLength = 512;
        const int Size = 2048;

        readonly object gate = new object();
        readonly float[] bands = new float[Bands];
        readonly float[] wave = new float[WaveLength];
        readonly float[] ring = new float[Size];
        int ringHead;
        Thread thread;
        volatile bool running;
        double peakDb = -30;
        int sampleRate = 48000;

        public bool Running { get { return running; } }

        public void Start()
        {
            if (running) return;
            running = true;
            thread = new Thread(Run) { IsBackground = true, Name = "WinNotch spectrum" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            Program.Log("visualizer: capture started");
        }

        public void Stop()
        {
            if (!running) return;
            running = false;
            lock (gate)
            {
                Array.Clear(bands, 0, Bands);
                Array.Clear(wave, 0, WaveLength);
            }
            Program.Log("visualizer: capture stopped");
        }

        /// The latest bands (0..1, low to high) and waveform (-1..1).
        public void Read(float[] bandsOut, float[] waveOut)
        {
            lock (gate)
            {
                Array.Copy(bands, bandsOut, Bands);
                if (waveOut != null) Array.Copy(wave, waveOut, WaveLength);
            }
        }

        // MARK: Capture

        void Run()
        {
            while (running)
            {
                try { Capture(); }
                catch (Exception e) { Program.Log("visualizer: " + e.Message); }
                // The device went away or changed: try again shortly.
                for (int i = 0; i < 10 && running; i++) Thread.Sleep(100);
            }
        }

        void Capture()
        {
            // By CLSID: the enumerator is a singleton, and AudioWatcher's typed wrapper may already exist.
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
            IMMDevice device = null;
            IAudioClient client = null;
            IAudioCaptureClient capture = null;
            IntPtr format = IntPtr.Zero;
            try
            {
                if (enumerator.GetDefaultAudioEndpoint(0, 0, out device) != 0 || device == null) return;
                string id;
                device.GetId(out id);
                var iid = typeof(IAudioClient).GUID;
                object activated;
                device.Activate(ref iid, 1, IntPtr.Zero, out activated);
                client = (IAudioClient)activated;
                Check(client.GetMixFormat(out format));

                int tag = Marshal.ReadInt16(format, 0) & 0xFFFF;
                int channels = Marshal.ReadInt16(format, 2);
                sampleRate = Marshal.ReadInt32(format, 4);
                int blockAlign = Marshal.ReadInt16(format, 12);
                int bits = Marshal.ReadInt16(format, 14);
                bool isFloat = tag == 3;
                if (tag == 0xFFFE)
                {
                    var sub = (Guid)Marshal.PtrToStructure(new IntPtr(format.ToInt64() + 24), typeof(Guid));
                    isFloat = sub == new Guid("00000003-0000-0010-8000-00aa00389b71");
                }
                if (!(isFloat && bits == 32) && bits != 16 && bits != 32 && bits != 24)
                {
                    Program.Log("visualizer: unsupported format " + bits + " bit");
                    running = false;
                    return;
                }

                const int Loopback = 0x00020000;
                Check(client.Initialize(0, Loopback, 2000000 /* 200 ms */, 0, format, IntPtr.Zero));
                var ciid = typeof(IAudioCaptureClient).GUID;
                object service;
                Check(client.GetService(ref ciid, out service));
                capture = (IAudioCaptureClient)service;
                Check(client.Start());

                var buffer = new byte[0];
                int hop = Math.Max(256, sampleRate / 60);
                int sinceFft = 0;
                long nextCheck = Environment.TickCount + 1000;
                while (running)
                {
                    Thread.Sleep(8);
                    uint packet;
                    Check(capture.GetNextPacketSize(out packet));
                    bool fresh = false;
                    while (packet > 0)
                    {
                        IntPtr data;
                        uint frames, flags;
                        ulong position, qpc;
                        Check(capture.GetBuffer(out data, out frames, out flags, out position, out qpc));
                        int bytes = (int)frames * blockAlign;
                        if (buffer.Length < bytes) buffer = new byte[bytes];
                        bool silent = (flags & 2) != 0;
                        if (!silent) Marshal.Copy(data, buffer, 0, bytes);
                        capture.ReleaseBuffer(frames);
                        for (int f = 0; f < frames; f++)
                        {
                            float sum = 0;
                            if (!silent)
                                for (int c = 0; c < channels; c++)
                                    sum += Sample(buffer, f * blockAlign + c * (bits / 8), bits, isFloat);
                            ring[ringHead] = sum / channels;
                            ringHead = (ringHead + 1) % Size;
                        }
                        sinceFft += (int)frames;
                        fresh = true;
                        Check(capture.GetNextPacketSize(out packet));
                    }
                    if (fresh && sinceFft >= hop)
                    {
                        sinceFft = 0;
                        Analyze();
                    }
                    else if (!fresh) Fade();

                    // Follow the default device (headphones plugged in).
                    if (Environment.TickCount > nextCheck)
                    {
                        nextCheck = Environment.TickCount + 1000;
                        IMMDevice current;
                        if (enumerator.GetDefaultAudioEndpoint(0, 0, out current) == 0 && current != null)
                        {
                            string currentId;
                            current.GetId(out currentId);
                            Marshal.ReleaseComObject(current);
                            if (currentId != id) break;
                        }
                    }
                }
                client.Stop();
            }
            finally
            {
                if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format);
                if (capture != null) Marshal.ReleaseComObject(capture);
                if (client != null) Marshal.ReleaseComObject(client);
                if (device != null) Marshal.ReleaseComObject(device);
                Marshal.ReleaseComObject(enumerator);
            }
        }

        static float Sample(byte[] b, int i, int bits, bool isFloat)
        {
            if (isFloat) return BitConverter.ToSingle(b, i);
            if (bits == 16) return BitConverter.ToInt16(b, i) / 32768f;
            if (bits == 24) return ((b[i] << 8 | b[i + 1] << 16 | b[i + 2] << 24) >> 8) / 8388608f;
            return BitConverter.ToInt32(b, i) / 2147483648f;
        }

        static void Check(int hr)
        {
            if (hr < 0) throw new COMException("WASAPI", hr);
        }

        // MARK: Analysis

        readonly float[] re = new float[Size], im = new float[Size];
        static readonly float[] window = Hann();
        float[] edges;

        static float[] Hann()
        {
            var w = new float[Size];
            for (int i = 0; i < Size; i++) w[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (Size - 1)));
            return w;
        }

        void Analyze()
        {
            for (int i = 0; i < Size; i++)
            {
                re[i] = ring[(ringHead + i) % Size] * window[i];
                im[i] = 0;
            }
            Fft(re, im);

            if (edges == null)
            {
                // Log-spaced from 35 Hz to 16 kHz, in FFT bins.
                edges = new float[Bands + 1];
                double lo = Math.Log(35), hi = Math.Log(Math.Min(16000, sampleRate / 2.0 - 1));
                for (int b = 0; b <= Bands; b++)
                    edges[b] = (float)(Math.Exp(lo + (hi - lo) * b / Bands) * Size / sampleRate);
            }

            var level = new float[Bands];
            double top = -200;
            for (int b = 0; b < Bands; b++)
            {
                float from = edges[b], to = Math.Max(edges[b + 1], from + 1);
                double energy = 0;
                int count = 0;
                for (int k = (int)Math.Floor(from); k <= (int)Math.Ceiling(to) && k < Size / 2; k++)
                {
                    energy = Math.Max(energy, re[k] * re[k] + im[k] * im[k]);
                    count++;
                }
                if (count == 0) energy = 0;
                double amplitude = Math.Sqrt(energy) * 4 / Size; // a full-scale sine reads 1
                double db = 20 * Math.Log10(amplitude + 1e-9);
                double hz = (from + to) / 2 * sampleRate / Size;
                db += 3 * Math.Log(hz / 1000, 2); // tilt: music falls ~3 dB/octave, so highs show too
                level[b] = (float)db;
                if (db > top) top = db;
            }

            // Automatic gain: the loudest band sets the top; it falls back slowly when it's quiet.
            peakDb = top > peakDb ? top : Math.Max(top, peakDb - 0.12);
            peakDb = Math.Max(peakDb, -55);
            double floor = peakDb - 48;

            MakeWave();
            lock (gate)
            {
                for (int b = 0; b < Bands; b++)
                    bands[b] = (float)Math.Max(0, Math.Min(1, (level[b] - floor) / (peakDb - floor)));
                if (top < -90) Array.Clear(bands, 0, Bands); // silence
                Array.Copy(waveNext, wave, WaveLength);
            }
        }

        // MARK: The oscilloscope line

        readonly float[] line = new float[Size], slow = new float[Size], waveNext = new float[WaveLength], lastShape = new float[WaveLength];
        bool haveShape;

        /// The oscilloscope's line, held still: a scope shows the same stretch of each cycle,
        /// starting where the wave rises through zero (of the bass, which sets the cycle); of
        /// the nearest few such places, the one that looks most like the last line is taken.
        /// The hiss is smoothed out, and the height follows how loud the music is (slowly),
        /// rather than every line being stretched to the top.
        void MakeWave()
        {
            for (int i = 0; i < Size; i++) line[i] = ring[(ringHead + i) % Size]; // oldest first
            // Smoothed both ways (no lag): about 2.5 kHz for the line, 150 Hz to find the cycle.
            double fs = Math.Max(8000, sampleRate);
            LowPass(line, (float)Cutoff(2500, fs));
            Array.Copy(line, slow, Size);
            LowPass(slow, (float)Cutoff(150, fs));
            LowPass(slow, (float)Cutoff(150, fs));

            // About 21 ms shown (512 points, every other sample at 48 kHz).
            int step = Math.Max(1, (int)Math.Round(fs / 24000));
            int span = (WaveLength - 1) * step + 1;
            // Not the last few samples: the backward smoothing has only just started there.
            int newest = Size - span - 48, oldest = Math.Max(1, newest - Size / 2);
            int start = newest, tried = 0;
            double best = double.NegativeInfinity;
            for (int c = newest; c > oldest && tried < 24; c--)
            {
                if (!(slow[c - 1] < 0 && slow[c] >= 0)) continue;
                tried++;
                if (!haveShape) { start = c; break; } // the newest, with nothing to match
                double dot = 0, e1 = 1e-12, e2 = 1e-12;
                for (int i = 0; i < WaveLength; i += 2)
                {
                    float a = line[c + i * step], b = lastShape[i];
                    dot += a * b; e1 += a * a; e2 += b * b;
                }
                // Alike in shape, and not much older than the newest (a small nudge).
                double score = dot / Math.Sqrt(e1 * e2) - (newest - c) * 0.00004;
                if (score > best) { best = score; start = c; }
            }

            double sum = 0;
            for (int i = 0; i < WaveLength; i++)
            {
                float v = line[start + i * step];
                lastShape[i] = v;
                sum += v * v;
            }
            haveShape = sum > 1e-10;
            // Loudness: quick to rise, slow to fall; quiet passages draw a smaller line.
            double rms = Math.Sqrt(sum / WaveLength);
            waveRms = rms > waveRms ? waveRms + (rms - waveRms) * 0.35 : waveRms + (rms - waveRms) * 0.025;
            double gain = 0.3 / Math.Max(waveRms, 0.012);
            for (int i = 0; i < WaveLength; i++)
                waveNext[i] = (float)Math.Tanh(lastShape[i] * gain * 1.25); // soft at the top, never clipped flat
        }

        double waveRms = 0.05;

        static double Cutoff(double hz, double fs)
        {
            double x = 2 * Math.PI * hz / fs;
            return x / (x + 1);
        }

        /// A one-pole low-pass, forward then backward, so the line doesn't shift in time.
        static void LowPass(float[] x, float a)
        {
            float y = x[0];
            for (int i = 0; i < x.Length; i++) { y += a * (x[i] - y); x[i] = y; }
            y = x[x.Length - 1];
            for (int i = x.Length - 1; i >= 0; i--) { y += a * (x[i] - y); x[i] = y; }
        }

        void Fade()
        {
            lock (gate)
            {
                for (int b = 0; b < Bands; b++) bands[b] *= 0.85f;
                for (int i = 0; i < WaveLength; i++) wave[i] *= 0.85f;
            }
        }

        /// In-place radix-2 FFT.
        static void Fft(float[] re, float[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    float t = re[i]; re[i] = re[j]; re[j] = t;
                    t = im[i]; im[i] = im[j]; im[j] = t;
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double angle = -2 * Math.PI / len;
                float wr = (float)Math.Cos(angle), wi = (float)Math.Sin(angle);
                for (int i = 0; i < n; i += len)
                {
                    float cr = 1, ci = 0;
                    for (int k = 0; k < len / 2; k++)
                    {
                        int a = i + k, b = a + len / 2;
                        float xr = re[b] * cr - im[b] * ci, xi = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - xr; im[b] = im[a] - xi;
                        re[a] += xr; im[a] += xi;
                        float nr = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = nr;
                    }
                }
            }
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
            void Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
            void OpenPropertyStore(int access, out IntPtr store);
            void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioClient
        {
            [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
            [PreserveSig] int GetBufferSize(out uint frames);
            [PreserveSig] int GetStreamLatency(out long latency);
            [PreserveSig] int GetCurrentPadding(out uint frames);
            [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
            [PreserveSig] int GetMixFormat(out IntPtr format);
            [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr handle);
            [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }

        [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioCaptureClient
        {
            [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
            [PreserveSig] int ReleaseBuffer(uint frames);
            [PreserveSig] int GetNextPacketSize(out uint frames);
        }
    }

    sealed partial class NotchWindow
    {
        readonly Spectrum spectrum = new Spectrum();
        VisualizerStyle visualizer = VisualizerStyle.Bars;
        readonly float[] visGoal = new float[Spectrum.Bands], visLevel = new float[Spectrum.Bands], visCap = new float[Spectrum.Bands];
        readonly float[] visWave = new float[Spectrum.WaveLength], waveGoal = new float[Spectrum.WaveLength];
        bool visualizerDrawn; // set by drawing; read by the media timer
        double visualizerSeen = -10;

        internal VisualizerStyle Visualizer { get { return visualizer; } }

        void LoadVisualizer()
        {
            VisualizerStyle style;
            if (Enum.TryParse(Settings.Get("visualizer") ?? "", out style)) visualizer = style;
        }

        internal void SetVisualizer(VisualizerStyle style)
        {
            visualizer = style;
            Settings.Set("visualizer", style.ToString());
            Program.Log("visualizer: " + style);
            UpdateTargetWidth(); // the music view makes room for it, or gives it back
            StartAnimation();
        }

        /// A click on the visualizer: the next style.
        void CycleVisualizer()
        {
            var next = visualizer == VisualizerStyle.Scope ? VisualizerStyle.Bars : visualizer + 1;
            SetVisualizer(next);
        }

        /// From the media timer: runs the capture while a visualizer is on screen and music plays,
        /// and eases the shown levels toward it (quick up, slower down; caps fall slowly).
        void StepVisualizer(bool playing)
        {
            // Kept for a second after it was last drawn, so a transition that hides it for a few
            // frames doesn't restart the capture.
            if (visualizerDrawn || ImmersiveUp) visualizerSeen = Now;
            bool wanted = visualizer != VisualizerStyle.Off && Now - visualizerSeen < 1.0 && playing && !Program.MediaDemo;
            if (wanted && !spectrum.Running) spectrum.Start();
            else if (!wanted && spectrum.Running) spectrum.Stop();

            if (Program.MediaDemo && playing)
            {
                for (int b = 0; b < Spectrum.Bands; b++)
                {
                    double x = b / (double)Spectrum.Bands;
                    double beat = Math.Pow(Math.Max(0, Math.Sin(Now * 2 * Math.PI * 2.1)), 6);
                    visGoal[b] = (float)Math.Max(0, Math.Min(1, (0.75 - 0.45 * x) * (0.55 + 0.45 * Math.Sin(Now * (3 + b * 0.37) + b))
                        + beat * 0.35 * (1 - x)));
                }
                // A held cycle of a made-up tone, its overtones swelling and fading, as a
                // triggered scope shows a real one.
                for (int i = 0; i < Spectrum.WaveLength; i++)
                {
                    double p = 2 * Math.PI * i / 170.0;
                    waveGoal[i] = (float)Math.Tanh(1.25 * (0.5 * Math.Sin(p) * (0.75 + 0.25 * Math.Sin(Now * 1.3))
                        + 0.22 * Math.Sin(3 * p + 0.6) * (0.55 + 0.45 * Math.Sin(Now * 2.1))
                        + 0.1 * Math.Sin(7 * p + 1.1) * (0.5 + 0.5 * Math.Sin(Now * 3.7))));
                }
            }
            else if (spectrum.Running) spectrum.Read(visGoal, waveGoal);
            else
            {
                Array.Clear(visGoal, 0, visGoal.Length);
                Array.Clear(waveGoal, 0, waveGoal.Length);
            }
            // Each line eased toward the next, so the scope glides rather than flickers.
            for (int i = 0; i < visWave.Length; i++) visWave[i] += (waveGoal[i] - visWave[i]) * 0.5f;

            for (int b = 0; b < Spectrum.Bands; b++)
            {
                float goal = visGoal[b];
                visLevel[b] += (goal - visLevel[b]) * (goal > visLevel[b] ? 0.6f : 0.2f);
                visCap[b] = Math.Max(visLevel[b], visCap[b] - 0.012f);
            }
        }

        bool VisualizerMoving()
        {
            for (int b = 0; b < Spectrum.Bands; b++) if (visLevel[b] > 0.01f || visCap[b] > 0.01f) return true;
            return false;
        }

        /// The level for column i of n, from the bands (interpolated, so any count works).
        float VisAt(int i, int n, float[] source)
        {
            if (n <= 1) return source[0];
            float x = i * (Spectrum.Bands - 1) / (float)(n - 1);
            int a = (int)x, b = Math.Min(Spectrum.Bands - 1, a + 1);
            float t = x - a;
            return source[a] + (source[b] - source[a]) * t;
        }

        /// A brighter version of the cover's color that reads on black.
        static Color VisColor(Color accent)
        {
            float lum = (0.299f * accent.R + 0.587f * accent.G + 0.114f * accent.B) / 255f;
            float lift = lum < 0.55f ? (0.55f - lum) / 0.45f : 0;
            return Color.FromArgb(
                (int)(accent.R + (255 - accent.R) * lift * 0.7f),
                (int)(accent.G + (255 - accent.G) * lift * 0.7f),
                (int)(accent.B + (255 - accent.B) * lift * 0.7f));
        }

        static Color Mix(Color a, Color b, float t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        /// The visualizer in a rectangle, in the chosen style (or `style` when given).
        void DrawVisualizer(RectangleF r, Color accent, float alpha, bool playing, VisualizerStyle? style = null)
        {
            var kind = style ?? visualizer;
            if (kind == VisualizerStyle.Off || r.Width < 8 || r.Height < 6) return;
            visualizerDrawn = true;
            float s = scale;
            var color = VisColor(accent);
            if (!playing) color = Mix(color, Color.FromArgb(110, 110, 110), 0.6f);
            var light = Mix(color, Color.White, 0.55f);
            switch (kind)
            {
                case VisualizerStyle.Bars: DrawBars(r, color, light, alpha, false); break;
                case VisualizerStyle.Mirror: DrawBars(r, color, light, alpha, true); break;
                case VisualizerStyle.Wave: DrawWave(r, color, light, alpha); break;
                case VisualizerStyle.Dots: DrawDots(r, color, light, alpha); break;
                default: DrawScope(r, color, light, alpha); break;
            }
        }

        void DrawBars(RectangleF r, Color color, Color light, float alpha, bool mirror)
        {
            float s = scale;
            float barW = Math.Max(2, (float)Math.Round((r.Width > 200 * s ? 4.5f : 3f) * s));
            float gap = Math.Max(1, (float)Math.Round((r.Width > 200 * s ? 3f : 2f) * s));
            int n = Math.Max(2, (int)((r.Width + gap) / (barW + gap)));
            float used = n * barW + (n - 1) * gap, x = r.X + (r.Width - used) / 2;
            float min = Math.Max(2, (float)Math.Round(2 * s));
            float mid = r.Y + r.Height / 2;
            using (var brush = mirror
                ? new LinearGradientBrush(new RectangleF(r.X - 1, r.Y, r.Width + 2, r.Height), Dim(light, alpha), Dim(light, alpha), LinearGradientMode.Horizontal)
                : new LinearGradientBrush(new RectangleF(r.X, r.Y - 1, r.Width, r.Height + 2), Dim(light, alpha), Dim(color, alpha), LinearGradientMode.Vertical))
            using (var cap = new SolidBrush(Dim(light, alpha * 0.85f)))
            {
                if (mirror)
                {
                    // Edges in the cover's color, the middle lighter.
                    var blend = new ColorBlend
                    {
                        Colors = new[] { Dim(color, alpha), Dim(light, alpha), Dim(color, alpha) },
                        Positions = new[] { 0f, 0.5f, 1f },
                    };
                    brush.InterpolationColors = blend;
                }
                for (int i = 0; i < n; i++)
                {
                    float v = VisAt(i, n, visLevel);
                    if (mirror)
                    {
                        // Symmetric from the center outward: the bass in the middle (from just
                        // above the lowest band, which is often quiet and would leave a dip).
                        float d = Math.Abs(i - (n - 1) / 2f) / ((n - 1) / 2f);
                        v = VisAt((int)Math.Round((0.06f + 0.94f * d) * (n - 1)), n, visLevel);
                        float h = Math.Max(min, v * r.Height);
                        using (var path = RoundRect(new RectangleF(x, mid - h / 2, barW, h), barW / 2)) cg.FillPath(brush, path);
                    }
                    else
                    {
                        float h = Math.Max(min, v * (r.Height - 3 * s));
                        using (var path = RoundRect(new RectangleF(x, r.Bottom - h, barW, h), Math.Min(barW / 2, 2 * s))) cg.FillPath(brush, path);
                        float c = VisAt(i, n, visCap);
                        if (c > 0.02f)
                            cg.FillRectangle(cap, x, r.Bottom - Math.Max(min, c * (r.Height - 3 * s)) - 2.5f * s, barW, Math.Max(1, 1.5f * s));
                    }
                    x += barW + gap;
                }
            }
        }

        void DrawWave(RectangleF r, Color color, Color light, float alpha)
        {
            float s = scale;
            int n = Math.Max(8, Math.Min(40, (int)(r.Width / (9 * s))));
            float mid = r.Y + r.Height / 2;
            var top = new PointF[n];
            var bottom = new PointF[n];
            for (int i = 0; i < n; i++)
            {
                float x = r.X + r.Width * i / (n - 1);
                // Taper the ends so the shape closes softly.
                float edge = (float)Math.Sin(Math.PI * i / (n - 1));
                float v = VisAt(i, n, visLevel) * (0.35f + 0.65f * edge);
                float h = Math.Max(1.2f * s, v * r.Height / 2);
                top[i] = new PointF(x, mid - h);
                bottom[n - 1 - i] = new PointF(x, mid + h);
            }
            using (var path = new GraphicsPath())
            {
                path.AddCurve(top, 0.5f);
                path.AddCurve(bottom, 0.5f);
                path.CloseFigure();
                using (var fill = new LinearGradientBrush(new RectangleF(r.X - 1, r.Y, r.Width + 2, r.Height), Color.Black, Color.Black, LinearGradientMode.Horizontal))
                {
                    fill.InterpolationColors = new ColorBlend
                    {
                        Colors = new[] { Color.FromArgb((int)(140 * alpha), color), Color.FromArgb((int)(220 * alpha), light), Color.FromArgb((int)(140 * alpha), color) },
                        Positions = new[] { 0f, 0.5f, 1f },
                    };
                    cg.FillPath(fill, path);
                }
                using (var pen = new Pen(Dim(light, alpha), Math.Max(1, 1.3f * s)) { LineJoin = LineJoin.Round })
                    cg.DrawPath(pen, path);
            }
            using (var line = new Pen(Dim(color, alpha * 0.6f), 1f))
                cg.DrawLine(line, r.X, mid, r.Right, mid);
        }

        void DrawDots(RectangleF r, Color color, Color light, float alpha)
        {
            float s = scale;
            float dot = Math.Max(2, (float)Math.Round((r.Height > 40 * s ? 4f : 3f) * s));
            float gap = Math.Max(1, (float)Math.Round(2.5f * s));
            int cols = Math.Max(2, (int)((r.Width + gap) / (dot + gap)));
            int rows = Math.Max(2, (int)((r.Height + gap) / (dot + gap)));
            float x0 = r.X + (r.Width - (cols * dot + (cols - 1) * gap)) / 2;
            float y0 = r.Bottom - dot;
            using (var on = new SolidBrush(Color.Black))
                for (int c = 0; c < cols; c++)
                {
                    float v = VisAt(c, cols, visLevel);
                    int lit = (int)Math.Round(v * rows);
                    int capRow = (int)Math.Round(VisAt(c, cols, visCap) * rows) - 1;
                    float x = x0 + c * (dot + gap);
                    for (int row = 0; row < rows; row++)
                    {
                        float y = y0 - row * (dot + gap);
                        // Only lit dots (and the falling cap): unlit ones made a busy grey field.
                        if (row >= lit && !(row == capRow && capRow >= lit)) continue;
                        on.Color = Dim(Mix(color, light, row / (float)(rows - 1)), alpha * (row < lit ? 1 : 0.7f));
                        cg.FillEllipse(on, x, y, dot, dot);
                    }
                }
        }

        void DrawScope(RectangleF r, Color color, Color light, float alpha)
        {
            float s = scale;
            int n = Math.Max(16, Math.Min(Spectrum.WaveLength, (int)(r.Width / (2 * s))));
            var points = new PointF[n];
            float mid = r.Y + r.Height / 2;
            for (int i = 0; i < n; i++)
            {
                // Interpolated between samples; easing to the middle only near the two ends.
                float x = i * (Spectrum.WaveLength - 1) / (float)(n - 1);
                int a = (int)x, b = Math.Min(Spectrum.WaveLength - 1, a + 1);
                float v = visWave[a] + (visWave[b] - visWave[a]) * (x - a);
                float q = Math.Min(i, n - 1 - i) / ((n - 1) * 0.14f);
                float edge = q >= 1 ? 1 : q * q * (3 - 2 * q);
                points[i] = new PointF(r.X + r.Width * i / (n - 1), mid - v * edge * r.Height / 2 * 0.92f);
            }
            // The cover's color at the ends, lighter in the middle (as the mirrored bars).
            var band = new RectangleF(r.X - 1, r.Y, r.Width + 2, r.Height);
            using (var soft = new LinearGradientBrush(band, Color.Black, Color.Black, LinearGradientMode.Horizontal))
            using (var sharp = new LinearGradientBrush(band, Color.Black, Color.Black, LinearGradientMode.Horizontal))
            {
                soft.InterpolationColors = new ColorBlend
                {
                    Colors = new[] { Color.FromArgb((int)(20 * alpha), color), Color.FromArgb((int)(80 * alpha), color), Color.FromArgb((int)(20 * alpha), color) },
                    Positions = new[] { 0f, 0.5f, 1f },
                };
                sharp.InterpolationColors = new ColorBlend
                {
                    Colors = new[] { Dim(color, alpha * 0.7f), Dim(light, alpha), Dim(color, alpha * 0.7f) },
                    Positions = new[] { 0f, 0.5f, 1f },
                };
                using (var glow = new Pen(soft, 6 * s) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                    cg.DrawLines(glow, points);
                using (var pen = new Pen(sharp, Math.Max(1.2f, 1.7f * s)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                    cg.DrawLines(pen, points);
            }
        }

        static string VisualizerName(VisualizerStyle style)
        {
            switch (style)
            {
                case VisualizerStyle.Off: return "Off";
                case VisualizerStyle.Mirror: return "Mirror";
                case VisualizerStyle.Wave: return "Wave";
                case VisualizerStyle.Dots: return "Dots";
                case VisualizerStyle.Scope: return "Oscilloscope";
                default: return "Bars";
            }
        }
    }
}
