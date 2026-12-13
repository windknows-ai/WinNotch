// Speaker volume and microphone mute, as they change, from Windows Core Audio.
//
// The default output's IAudioEndpointVolume reports every volume or mute change (from the
// keyboard, the taskbar, an app); the default input's reports mute. When the default device
// changes (headphones plugged in), both are picked up again from the new device. Callbacks
// arrive on an audio thread; the owner gets them through `post`, on its own thread.

using System;
using System.Runtime.InteropServices;

namespace WinNotch
{
    sealed class AudioWatcher
    {
        /// (volume 0..1, muted), for the default output.
        public event Action<float, bool> OutputChanged;
        /// muted, for the default input.
        public event Action<bool> InputMuteChanged;

        /// Made up (a script plays): nothing's read from or set on the computer's speakers.
        public bool Fake;

        public float Volume { get; private set; }
        public bool OutputMuted { get; private set; }
        public bool InputMuted { get; private set; }
        public bool HasInput { get { return input != null; } }

        readonly Action<Action> post;
        IMMDeviceEnumerator enumerator;
        IAudioEndpointVolume output, input;
        readonly VolumeCallback outputCallback, inputCallback;
        readonly DeviceCallback deviceCallback;

        const int Render = 0, Capture = 1, Console = 0;

        public AudioWatcher(Action<Action> post)
        {
            this.post = post;
            outputCallback = new VolumeCallback(OnOutput);
            inputCallback = new VolumeCallback(OnInput);
            deviceCallback = new DeviceCallback(this);
        }

        /// Returns false if Core Audio isn't available.
        public bool Start()
        {
            if (Fake) { Volume = 0.5f; return true; }
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                enumerator.RegisterEndpointNotificationCallback(deviceCallback);
                Attach();
                return true;
            }
            catch (Exception e)
            {
                Program.Log("audio: " + e.Message);
                return false;
            }
        }

        public void Stop()
        {
            Detach();
            if (enumerator != null)
            {
                try { enumerator.UnregisterEndpointNotificationCallback(deviceCallback); } catch { }
                enumerator = null;
            }
        }

        /// Picks up the current default devices and their state.
        void Attach()
        {
            Detach();
            output = Activate<IAudioEndpointVolume>(Render);
            input = Activate<IAudioEndpointVolume>(Capture);
            meter = Activate<IAudioMeterInformation>(Render);
            if (output != null)
            {
                float level;
                bool muted;
                output.GetMasterVolumeLevelScalar(out level);
                output.GetMute(out muted);
                Volume = level;
                OutputMuted = muted;
                output.RegisterControlChangeNotify(outputCallback);
            }
            if (input != null)
            {
                bool muted;
                input.GetMute(out muted);
                InputMuted = muted;
                input.RegisterControlChangeNotify(inputCallback);
            }
            Program.Log("audio: output " + (output != null ? Math.Round(Volume * 100) + "%" + (OutputMuted ? " muted" : "") : "none")
                + ", input " + (input != null ? (InputMuted ? "muted" : "on") : "none"));
        }

        void Detach()
        {
            if (output != null) { try { output.UnregisterControlChangeNotify(outputCallback); } catch { } Marshal.ReleaseComObject(output); }
            if (input != null) { try { input.UnregisterControlChangeNotify(inputCallback); } catch { } Marshal.ReleaseComObject(input); }
            if (meter != null) Marshal.ReleaseComObject(meter);
            output = input = null;
            meter = null;
        }

        /// An interface on the default device for this direction (output or input).
        T Activate<T>(int flow) where T : class
        {
            try
            {
                IMMDevice device;
                if (enumerator.GetDefaultAudioEndpoint(flow, Console, out device) != 0 || device == null) return null;
                var iid = typeof(T).GUID;
                object activated;
                device.Activate(ref iid, 1 /* CLSCTX_INPROC_SERVER */, IntPtr.Zero, out activated);
                Marshal.ReleaseComObject(device);
                return activated as T;
            }
            catch { return null; }
        }

        IAudioMeterInformation meter;

        /// The output's peak level right now, 0..1 (what's actually playing, after volume).
        public float Peak()
        {
            if (Fake)
            {
                // Music-like: a beat and some wobble.
                double t = Environment.TickCount / 1000.0;
                return OutputMuted ? 0 : (float)(0.45 + 0.25 * Math.Pow(Math.Abs(Math.Sin(t * Math.PI * 2)), 3) + 0.1 * Math.Sin(t * 13.7));
            }
            if (meter == null) return 0;
            try
            {
                float peak;
                meter.GetPeakValue(out peak);
                return peak;
            }
            catch { return 0; }
        }

        /// Sets the default output's volume, 0..1 (the music view's slider).
        public void SetVolume(float level)
        {
            if (Fake) { FakeSet(level, OutputMuted, true); return; }
            if (output == null) return;
            try
            {
                var context = Guid.Empty;
                output.SetMasterVolumeLevelScalar(Math.Max(0, Math.Min(1, level)), ref context);
            }
            catch { }
        }

        /// Mutes or unmutes the default output (the mixer's speaker).
        public void SetMute(bool mute)
        {
            if (Fake) { FakeSet(Volume, mute, true); return; }
            if (output == null) return;
            try
            {
                var context = Guid.Empty;
                output.SetMute(mute, ref context);
            }
            catch { }
        }

        /// The made-up volume: set, and (notify) reported as a change from the keyboard would be.
        public void FakeSet(float level, bool muted, bool notify)
        {
            Volume = Math.Max(0, Math.Min(1, (float)Math.Round(level, 2)));
            OutputMuted = muted;
            if (notify && OutputChanged != null) OutputChanged(Volume, muted);
        }

        // AUDIO_VOLUME_NOTIFICATION_DATA: guidEventContext (16), bMuted (4), fMasterVolume (4), ...
        void OnOutput(IntPtr data)
        {
            bool muted = Marshal.ReadInt32(data, 16) != 0;
            float level = BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(data, 20)), 0);
            post(() =>
            {
                if (Math.Abs(level - Volume) < 0.0005f && muted == OutputMuted) return;
                Volume = level;
                OutputMuted = muted;
                if (OutputChanged != null) OutputChanged(level, muted);
            });
        }

        void OnInput(IntPtr data)
        {
            bool muted = Marshal.ReadInt32(data, 16) != 0;
            post(() =>
            {
                if (muted == InputMuted) return; // input volume changes aren't shown
                InputMuted = muted;
                if (InputMuteChanged != null) InputMuteChanged(muted);
            });
        }

        void OnDefaultDeviceChanged()
        {
            post(Attach);
        }

        // MARK: COM

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
            [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient client);
            [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            void Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioEndpointVolume
        {
            void RegisterControlChangeNotify(IAudioEndpointVolumeCallback callback);
            void UnregisterControlChangeNotify(IAudioEndpointVolumeCallback callback);
            void GetChannelCount(out uint count);
            void SetMasterVolumeLevel(float level, ref Guid context);
            void SetMasterVolumeLevelScalar(float level, ref Guid context);
            void GetMasterVolumeLevel(out float level);
            void GetMasterVolumeLevelScalar(out float level);
            void SetChannelVolumeLevel(uint channel, float level, ref Guid context);
            void SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
            void GetChannelVolumeLevel(uint channel, out float level);
            void GetChannelVolumeLevelScalar(uint channel, out float level);
            void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
            void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioMeterInformation
        {
            void GetPeakValue(out float peak);
        }

        [ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioEndpointVolumeCallback
        {
            [PreserveSig] int OnNotify(IntPtr data);
        }

        [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMNotificationClient
        {
            [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string id, int state);
            [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string id);
            [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string id);
            [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string id);
            [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string id, PropertyKey key);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PropertyKey { public Guid Format; public int Id; }

        sealed class VolumeCallback : IAudioEndpointVolumeCallback
        {
            readonly Action<IntPtr> handler;
            public VolumeCallback(Action<IntPtr> handler) { this.handler = handler; }
            public int OnNotify(IntPtr data) { handler(data); return 0; }
        }

        sealed class DeviceCallback : IMMNotificationClient
        {
            readonly AudioWatcher owner;
            public DeviceCallback(AudioWatcher owner) { this.owner = owner; }
            public int OnDeviceStateChanged(string id, int state) { return 0; }
            public int OnDeviceAdded(string id) { return 0; }
            public int OnDeviceRemoved(string id) { return 0; }
            public int OnDefaultDeviceChanged(int flow, int role, string id)
            {
                if (role == Console) owner.OnDefaultDeviceChanged();
                return 0;
            }
            public int OnPropertyValueChanged(string id, PropertyKey key) { return 0; }
        }
    }
}
