// Hardware readings beyond what the notch samples itself (CPU load, RAM, battery, network):
//
//   * CPU temperature, clock and package power, from Windows performance counters:
//     "Thermal Zone Information" (the ACPI thermal zone, which tracks the CPU on laptops),
//     "Processor Information" (% Processor Performance × base frequency, as Task Manager does)
//     and "Energy Meter" (RAPL package power, in milliwatts).
//   * GPU usage as Task Manager shows it, from the "GPU Engine" counters (see GpuEngines);
//     temperature, clock, power and fan (and usage, if those counters are missing) from NVML
//     (nvml.dll, part of the NVIDIA driver). A laptop's GPU sleeps when idle and a query wakes it, so these are only read
//     while the notch is open; the last values are kept in between.
//   * Video memory in use, from NVML; disk activity (active time, read and write rates), from
//     the "PhysicalDisk" counters; the busiest processes (see ProcessMonitor) while the charts
//     are open.
//   * Frame rate and 1% low of the foreground app, from the DXGI and D3D9 "present" events in
//     a real-time ETW session (needs admin or the "Performance Log Users" group).
//
// All readings are published as floats; NaN means "not available" and draws as a dash.

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinNotch
{
    /// CPU and GPU sensors, read on their own thread once a second.
    sealed class HardwareSensors
    {
        public volatile float CpuTemp = float.NaN, CpuClockMHz = float.NaN, CpuPowerW = float.NaN;
        public volatile float GpuUsage = float.NaN, GpuTemp = float.NaN, GpuClockMHz = float.NaN, GpuPowerW = float.NaN, GpuFan = float.NaN;
        public volatile float GpuMemUsed = float.NaN, GpuMemTotal = float.NaN; // bytes
        public volatile float DiskActive = float.NaN, DiskRead = float.NaN, DiskWrite = float.NaN; // 0..1, bytes/s
        public volatile bool DiskMissing;
        /// The busiest processes, while TopNeeded (the charts are open).
        public volatile bool TopNeeded;
        public volatile ProcessTops Tops;
        readonly ProcessMonitor processes = new ProcessMonitor();
        bool diskReady;
        PerformanceCounter diskIdle, diskRead, diskWrite;

        // Known after the first attempt; until then the menu assumes they work.
        public volatile bool CpuTempMissing, CpuClockMissing, CpuPowerMissing, GpuMissing, GpuFanMissing;

        /// Items currently shown (Item flags) and whether the notch is open.
        public volatile int Needed;
        public volatile bool Open;
        /// Read the GPU even while the notch is closed for chart history.
        public volatile bool GpuAlways;

        readonly AutoResetEvent wake = new AutoResetEvent(false);
        Thread thread;

        bool cpuReady;
        PerformanceCounter performance, power;
        PerformanceCounter[] thermal = new PerformanceCounter[0];
        float baseMHz;

        bool gpuReady;
        IntPtr gpu;
        int gpuLogCount;

        const Item CpuItems = Item.CpuTemp | Item.CpuClock | Item.CpuPower;
        const Item GpuItems = Item.Gpu | Item.GpuTemp | Item.GpuClock | Item.GpuPower | Item.GpuFan;

        public void Start()
        {
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "WinNotch sensors";
            thread.Priority = ThreadPriority.BelowNormal;
            thread.Start();
        }

        /// Sample now (the notch just opened, or what's shown changed).
        public void Poke() { wake.Set(); }

        void Run()
        {
            while (true)
            {
                var needed = (Item)Needed;
                try
                {
                    if (Program.Script != null) MakeUp();
                    else
                    {
                        if ((needed & CpuItems) != 0) SampleCpu(needed);
                        if ((needed & GpuItems) != 0 && (Open || GpuAlways)) SampleGpu(needed);
                        if ((needed & Item.Disk) != 0) SampleDisk();
                    }
                    if (TopNeeded) Tops = processes.Sample(GpuEngines.PerProcess);
                    else Tops = null;
                }
                catch (Exception e) { Program.Log("sensors: " + e.Message); }
                wake.WaitOne(1000);
            }
        }

        readonly Random madeUp = new Random(7);

        /// Playing a script: calm, believable readings in place of this computer's.
        void MakeUp()
        {
            Func<float, float, float> near = (v, spread) => v + (float)(madeUp.NextDouble() * 2 - 1) * spread;
            CpuTemp = near(58, 2); CpuClockMHz = near(4600, 120); CpuPowerW = near(42, 4);
            GpuUsage = near(0.34f, 0.06f); GpuTemp = near(52, 1.5f); GpuClockMHz = near(2100, 60); GpuPowerW = near(96, 8); GpuFan = near(0.32f, 0.02f);
            GpuMemUsed = near(3.4e9f, 0.1e9f); GpuMemTotal = 8e9f;
            DiskActive = near(0.06f, 0.04f); DiskRead = near(6e6f, 4e6f); DiskWrite = near(3e6f, 2e6f);
        }

        // MARK: CPU

        void SampleCpu(Item needed)
        {
            if (!cpuReady)
            {
                cpuReady = true;
                try
                {
                    performance = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total", true);
                    using (var frequency = new PerformanceCounter("Processor Information", "Processor Frequency", "_Total", true))
                        baseMHz = frequency.NextValue();
                    performance.NextValue();
                }
                catch { CpuClockMissing = true; }
                try
                {
                    var category = new PerformanceCounterCategory("Thermal Zone Information");
                    var names = category.GetInstanceNames();
                    var counters = new System.Collections.Generic.List<PerformanceCounter>();
                    foreach (var name in names)
                        counters.Add(new PerformanceCounter("Thermal Zone Information", "High Precision Temperature", name, true));
                    thermal = counters.ToArray();
                    if (thermal.Length == 0) CpuTempMissing = true;
                }
                catch { CpuTempMissing = true; }
                try
                {
                    power = new PerformanceCounter("Energy Meter", "Power", "RAPL_Package0_PKG", true);
                    power.NextValue();
                }
                catch { CpuPowerMissing = true; }
                return; // rate counters need a second sample
            }

            if ((needed & Item.CpuClock) != 0 && performance != null && baseMHz > 0)
                CpuClockMHz = performance.NextValue() / 100f * baseMHz;

            if ((needed & Item.CpuTemp) != 0 && thermal.Length > 0)
            {
                // Hottest zone, in tenths of a kelvin.
                float hottest = float.NaN;
                foreach (var zone in thermal)
                {
                    float c = zone.NextValue() / 10f - 273.15f;
                    if (c > 0 && c < 150 && !(c <= hottest)) hottest = c;
                }
                CpuTemp = hottest;
            }

            if ((needed & Item.CpuPower) != 0 && power != null)
                CpuPowerW = power.NextValue() / 1000f;
        }

        // MARK: GPU

        void SampleGpu(Item needed)
        {
            if (!gpuReady)
            {
                gpuReady = true;
                try
                {
                    uint count;
                    if (Nvml.Init() != 0 || Nvml.GetCount(out count) != 0 || count == 0
                        || Nvml.GetHandle(0, out gpu) != 0)
                    {
                        GpuMissing = true;
                        return;
                    }
                }
                catch (DllNotFoundException) { GpuMissing = true; return; }
                catch (EntryPointNotFoundException) { GpuMissing = true; return; }
            }
            if (GpuMissing) return;

            uint value;
            if ((needed & Item.Gpu) != 0)
            {
                // Task Manager's number (the busiest engine) when the counters are there; NVML's
                // own utilization samples differently and often disagrees with it.
                float engines = GpuEngines.Usage();
                Nvml.Utilization u;
                bool nvml = Nvml.GetUtilization(gpu, out u) == 0;
                GpuUsage = !float.IsNaN(engines) ? engines : nvml ? u.Gpu / 100f : float.NaN;
                if (Program.Debug && ++gpuLogCount % 10 == 0)
                    Program.Log("gpu: engines " + Math.Round(engines * 100) + "%, nvml " + (nvml ? u.Gpu + "%" : "-"));
            }
            if ((needed & Item.GpuTemp) != 0)
                GpuTemp = Nvml.GetTemperature(gpu, 0, out value) == 0 ? value : float.NaN;
            if ((needed & Item.GpuClock) != 0)
                GpuClockMHz = Nvml.GetClock(gpu, 0, out value) == 0 ? value : float.NaN;
            if ((needed & Item.GpuPower) != 0)
                GpuPowerW = Nvml.GetPower(gpu, out value) == 0 ? value / 1000f : float.NaN;
            Nvml.Memory memory;
            if (Nvml.GetMemory(gpu, out memory) == 0 && memory.Total > 0)
            {
                GpuMemUsed = memory.Used;
                GpuMemTotal = memory.Total;
            }
            if ((needed & Item.GpuFan) != 0 && !GpuFanMissing)
            {
                int result = Nvml.GetFan(gpu, out value);
                if (result == 3) GpuFanMissing = true; // NVML_ERROR_NOT_SUPPORTED: no fan control (laptops)
                GpuFan = result == 0 ? value / 100f : float.NaN;
            }
        }

        // MARK: Disk

        /// All physical disks: active time (as Task Manager's, 100% minus idle) and transfer rates.
        void SampleDisk()
        {
            if (!diskReady)
            {
                diskReady = true;
                try
                {
                    diskIdle = new PerformanceCounter("PhysicalDisk", "% Idle Time", "_Total", true);
                    diskRead = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total", true);
                    diskWrite = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total", true);
                    diskIdle.NextValue(); diskRead.NextValue(); diskWrite.NextValue();
                }
                catch (Exception e) { DiskMissing = true; Program.Log("disk: " + e.Message); }
                return; // rate counters need a second sample
            }
            if (DiskMissing) return;
            DiskActive = Math.Max(0, Math.Min(1, 1 - diskIdle.NextValue() / 100f));
            DiskRead = diskRead.NextValue();
            DiskWrite = diskWrite.NextValue();
        }

        static class Nvml
        {
            [StructLayout(LayoutKind.Sequential)]
            public struct Utilization { public uint Gpu, Memory; }
            [StructLayout(LayoutKind.Sequential)]
            public struct Memory { public ulong Total, Free, Used; }

            [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")] public static extern int Init();
            [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetCount_v2")] public static extern int GetCount(out uint count);
            [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")] public static extern int GetHandle(uint index, out IntPtr device);
            [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetUtilizationRates")] public static extern int GetUtilization(IntPtr device, out Utilization utilization);
            [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperature")] public static extern int GetTemperature(IntPtr device, int sensor, out uint celsius);
            [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetClockInfo")] public static extern int GetClock(IntPtr device, int type, out uint mhz);
            [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPowerUsage")] public static extern int GetPower(IntPtr device, out uint milliwatts);
            [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetFanSpeed")] public static extern int GetFan(IntPtr device, out uint percent);
            [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMemoryInfo")] public static extern int GetMemory(IntPtr device, out Memory memory);
        }
    }

    /// GPU usage as Task Manager shows it: the "GPU Engine" counters give each process's share of
    /// each engine (3D, copy, video decode...); summed per engine, the busiest engine is the GPU's
    /// usage. Only the NVIDIA adapter's engines count (found through DXGI by its LUID), so an
    /// integrated GPU doesn't mix in.
    static class GpuEngines
    {
        static IntPtr query, counter;
        static bool tried;
        static long lastCollect;
        static string luid; // "luid_0x00000000_0x0000F0A2", as in the counters' instance names
        /// Each process's GPU use (0..1, its busiest engine, as Task Manager's GPU column), from
        /// the last Usage call.
        public static volatile System.Collections.Generic.Dictionary<int, float> PerProcess;

        /// 0..1, or NaN if the counters aren't available. Call about once a second.
        public static float Usage()
        {
            if (!tried)
            {
                tried = true;
                try
                {
                    luid = NvidiaLuid();
                    if (luid == null) return float.NaN;
                    if (Pdh.PdhOpenQuery(null, IntPtr.Zero, out query) != 0) return float.NaN;
                    if (Pdh.PdhAddEnglishCounter(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out counter) != 0)
                    {
                        Pdh.PdhCloseQuery(query);
                        query = IntPtr.Zero;
                    }
                }
                catch (Exception e) { Program.Log("gpu engines: " + e.Message); query = IntPtr.Zero; }
            }
            if (query == IntPtr.Zero) return float.NaN;
            if (Pdh.PdhCollectQueryData(query) != 0) return float.NaN;
            // A rate between this sample and the last: the first one, or one after a long gap
            // (the notch was closed), would be an average over too long a time.
            long now = Stopwatch.GetTimestamp(), last = lastCollect;
            lastCollect = now;
            if (last == 0 || now - last > 2.5 * Stopwatch.Frequency) return float.NaN;

            uint size = 0, count;
            int status = Pdh.PdhGetFormattedCounterArray(counter, Pdh.FormatDouble, ref size, out count, IntPtr.Zero);
            if (status != Pdh.MoreData || size == 0) return float.NaN;
            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (Pdh.PdhGetFormattedCounterArray(counter, Pdh.FormatDouble, ref size, out count, buffer) != 0) return float.NaN;
                var engines = new System.Collections.Generic.Dictionary<string, double>();
                var perProcess = new System.Collections.Generic.Dictionary<int, float>();
                int itemSize = IntPtr.Size + 16; // name pointer; status (+ padding); double
                for (int i = 0; i < count; i++)
                {
                    IntPtr item = new IntPtr(buffer.ToInt64() + (long)i * itemSize);
                    string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item));
                    if (name == null || name.IndexOf(luid, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (Marshal.ReadInt32(item, IntPtr.Size) != 0) continue; // PDH_CSTATUS_VALID_DATA
                    double value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, IntPtr.Size + 8));
                    int at = name.IndexOf("_phys_", StringComparison.Ordinal);
                    string engine = at >= 0 ? name.Substring(at) : name; // "_phys_0_eng_0_engtype_3D"
                    double sum;
                    engines.TryGetValue(engine, out sum);
                    engines[engine] = sum + value;
                    // "pid_1234_luid_...": this process's share of this engine.
                    int pid;
                    int pidEnd = name.IndexOf('_', 4);
                    if (name.StartsWith("pid_", StringComparison.Ordinal) && pidEnd > 4 && int.TryParse(name.Substring(4, pidEnd - 4), out pid))
                    {
                        float shown;
                        perProcess.TryGetValue(pid, out shown);
                        perProcess[pid] = Math.Max(shown, (float)Math.Min(1, value / 100));
                    }
                }
                PerProcess = perProcess;
                double busiest = 0;
                foreach (var pair in engines) busiest = Math.Max(busiest, pair.Value);
                return (float)Math.Min(1, busiest / 100);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        /// The first NVIDIA adapter's LUID, formatted as the counters name it.
        static string NvidiaLuid()
        {
            var iid = typeof(IDXGIFactory1).GUID;
            object factoryObject;
            if (CreateDXGIFactory1(ref iid, out factoryObject) != 0) return null;
            var factory = (IDXGIFactory1)factoryObject;
            try
            {
                for (uint i = 0; i < 16; i++)
                {
                    IDXGIAdapter1 adapter;
                    if (factory.EnumAdapters1(i, out adapter) != 0) break; // DXGI_ERROR_NOT_FOUND
                    try
                    {
                        AdapterDesc1 desc;
                        if (adapter.GetDesc1(out desc) == 0 && desc.VendorId == 0x10DE)
                            return string.Format("luid_0x{0:X8}_0x{1:X8}", desc.LuidHigh, desc.LuidLow);
                    }
                    finally { Marshal.ReleaseComObject(adapter); }
                }
            }
            finally { Marshal.ReleaseComObject(factory); }
            return null;
        }

        [DllImport("dxgi.dll")]
        static extern int CreateDXGIFactory1(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object factory);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct AdapterDesc1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
            public uint VendorId, DeviceId, SubSysId, Revision;
            public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
            public uint LuidLow;
            public int LuidHigh;
            public uint Flags;
        }

        // Only the methods used are typed; the others hold their vtable slots.
        [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDXGIFactory1
        {
            void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
            void EnumAdapters(); void MakeWindowAssociation(); void GetWindowAssociation(); void CreateSwapChain(); void CreateSoftwareAdapter();
            [PreserveSig] int EnumAdapters1(uint index, out IDXGIAdapter1 adapter);
            [PreserveSig] bool IsCurrent();
        }

        [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDXGIAdapter1
        {
            void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
            void EnumOutputs(); void GetDesc(); void CheckInterfaceSupport();
            [PreserveSig] int GetDesc1(out AdapterDesc1 desc);
        }

        static class Pdh
        {
            public const uint FormatDouble = 0x00000200 | 0x00008000; // PDH_FMT_DOUBLE | PDH_FMT_NOCAP100
            public const int MoreData = unchecked((int)0x800007D2);

            [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern int PdhOpenQuery(string source, IntPtr user, out IntPtr query);
            [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern int PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
            [DllImport("pdh.dll")] public static extern int PdhCollectQueryData(IntPtr query);
            [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern int PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint size, out uint count, IntPtr buffer);
            [DllImport("pdh.dll")] public static extern int PdhCloseQuery(IntPtr query);
        }
    }

    /// Frame rate of one process, counted from its present calls in a real-time ETW session.
    sealed class FrameCounter
    {
        const string SessionName = "WinNotch Frame Counter";
        static Guid DxgiProvider = new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
        static Guid D3d9Provider = new Guid("783ACA0A-790E-4D7F-8451-AA850511C6B9");
        const int DxgiPresentStart = 42, D3d9PresentStart = 1;
        static readonly int DxgiTag = unchecked((int)0xCA11C036), D3d9Tag = 0x783ACA0A;

        /// Set when the session couldn't start (no permission, or not 64-bit).
        public volatile string Error;
        public bool Running { get { return session != 0; } }

        /// QPC timestamps of one process's presents.
        sealed class Stream
        {
            public readonly long[] Stamps = new long[16384]; // a minute at 270 fps
            public int Head, Count;
            public long Last;
        }

        readonly object gate = new object();
        readonly System.Collections.Generic.Dictionary<int, Stream> streams = new System.Collections.Generic.Dictionary<int, Stream>();
        int presentsSeen, eventsSeen;

        ulong session, trace;
        IntPtr properties, logfile, loggerName;
        Etw.EventRecordCallback callback;
        Thread thread;

        public bool Start()
        {
            if (Running) return true;
            Error = null;
            if (IntPtr.Size != 8) { Error = "Needs the 64-bit build"; return false; }

            // Native buffers are allocated once and reused by every start (the ETW thread of a
            // stopped session may still be finishing a callback, so they're never freed).
            if (properties == IntPtr.Zero) properties = Marshal.AllocHGlobal(PropertiesSize);
            int status = Etw.StartTrace(out session, SessionName, Properties());
            if (status == 183) // ERROR_ALREADY_EXISTS: left over from a run that was killed
            {
                Etw.ControlTrace(0, SessionName, Properties(), 1);
                status = Etw.StartTrace(out session, SessionName, Properties());
            }
            if (status != 0)
            {
                session = 0;
                Error = status == 5 ? "Needs admin or the Performance Log Users group" : "ETW error " + status;
                Program.Log("frames: StartTrace failed " + status);
                return false;
            }

            Enable(ref DxgiProvider, DxgiPresentStart);
            Enable(ref D3d9Provider, D3d9PresentStart);

            // EVENT_TRACE_LOGFILEW (448 bytes on x64): LoggerName at 8, ProcessTraceMode at 28,
            // EventRecordCallback at 424.
            callback = OnEvent;
            if (loggerName == IntPtr.Zero) loggerName = Marshal.StringToHGlobalUni(SessionName);
            if (logfile == IntPtr.Zero) logfile = Marshal.AllocHGlobal(448);
            Zero(logfile, 448);
            Marshal.WriteIntPtr(logfile, 8, loggerName);
            Marshal.WriteInt32(logfile, 28, 0x00000100 | 0x10000000 | 0x00001000); // REAL_TIME | EVENT_RECORD | RAW_TIMESTAMP (QPC)
            Marshal.WriteIntPtr(logfile, 424, Marshal.GetFunctionPointerForDelegate(callback));
            trace = Etw.OpenTrace(logfile);
            if (trace == ulong.MaxValue)
            {
                Error = "ETW error " + Marshal.GetLastWin32Error();
                Stop();
                return false;
            }

            ulong handle = trace;
            thread = new Thread(delegate() { Etw.ProcessTrace(new[] { handle }, 1, IntPtr.Zero, IntPtr.Zero); });
            thread.IsBackground = true;
            thread.Name = "WinNotch frames (ETW)";
            thread.Start();
            Program.Log("frames: session started");
            return true;
        }

        /// Turns a provider on with an event-ID filter, so Windows only delivers its present
        /// events (DXGI alone sends about eight others for every present). Without filter support
        /// it falls back to everything, and OnEvent sorts it out.
        void Enable(ref Guid provider, int eventId)
        {
            // EVENT_FILTER_EVENT_ID: FilterIn (1 byte), Reserved (1), Count (2), Events[Count] (2 each).
            IntPtr ids = Marshal.AllocHGlobal(8);
            Zero(ids, 8);
            Marshal.WriteByte(ids, 0, 1);
            Marshal.WriteInt16(ids, 2, 1);
            Marshal.WriteInt16(ids, 4, (short)eventId);
            // EVENT_FILTER_DESCRIPTOR: Ptr (8), Size (4), Type (4) = EVENT_FILTER_TYPE_EVENT_ID.
            IntPtr filter = Marshal.AllocHGlobal(16);
            Marshal.WriteInt64(filter, 0, ids.ToInt64());
            Marshal.WriteInt32(filter, 8, 6);
            Marshal.WriteInt32(filter, 12, unchecked((int)0x80000200));
            // ENABLE_TRACE_PARAMETERS (48 bytes): Version 2, EnableFilterDesc at 32, FilterDescCount at 40.
            IntPtr parameters = Marshal.AllocHGlobal(48);
            Zero(parameters, 48);
            Marshal.WriteInt32(parameters, 0, 2);
            Marshal.WriteIntPtr(parameters, 32, filter);
            Marshal.WriteInt32(parameters, 40, 1);
            try
            {
                int status = Etw.EnableTraceEx2(session, ref provider, 1, 4, 0, 0, 0, parameters);
                if (status != 0)
                {
                    Program.Log("frames: event filter refused (" + status + "), taking all events");
                    Etw.EnableTraceEx2(session, ref provider, 1, 4, 0, 0, 0, IntPtr.Zero);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(parameters);
                Marshal.FreeHGlobal(filter);
                Marshal.FreeHGlobal(ids);
            }
        }

        public void Stop()
        {
            if (session != 0)
            {
                Etw.ControlTrace(session, null, Properties(), 1); // ends ProcessTrace too
                session = 0;
            }
            if (trace != 0 && trace != ulong.MaxValue) Etw.CloseTrace(trace);
            trace = 0;
            // The buffers stay allocated: the ETW thread may still be finishing a callback.
        }

        // EVENT_TRACE_PROPERTIES (120 bytes) followed by room for the session name.
        const int PropertiesSize = 120 + 1024;

        IntPtr Properties()
        {
            Zero(properties, PropertiesSize);
            Marshal.WriteInt32(properties, 0, PropertiesSize);   // Wnode.BufferSize
            Marshal.WriteInt32(properties, 40, 1);               // Wnode.ClientContext: QPC timestamps
            Marshal.WriteInt32(properties, 44, 0x00020000);      // Wnode.Flags: WNODE_FLAG_TRACED_GUID
            Marshal.WriteInt32(properties, 48, 64);              // BufferSize, KB
            Marshal.WriteInt32(properties, 64, 0x00000100);      // LogFileMode: EVENT_TRACE_REAL_TIME_MODE
            Marshal.WriteInt32(properties, 68, 1);               // FlushTimer: deliver at least every second
            Marshal.WriteInt32(properties, 116, 120);            // LoggerNameOffset
            return properties;
        }

        static void Zero(IntPtr buffer, int size)
        {
            for (int i = 0; i < size; i += 8) Marshal.WriteInt64(buffer, i, 0);
        }

        /// EVENT_RECORD: EventHeader.ProcessId at 12, TimeStamp at 16, ProviderId at 24,
        /// EventDescriptor.Id at 40. Called for every event of every process, so it bails early.
        void OnEvent(IntPtr record)
        {
            eventsSeen++;
            int provider = Marshal.ReadInt32(record, 24);
            int id = Marshal.ReadInt16(record, 40);
            if (!(provider == DxgiTag && id == DxgiPresentStart) && !(provider == D3d9Tag && id == D3d9PresentStart)) return;
            int pid = Marshal.ReadInt32(record, 12);
            long stamp = Marshal.ReadInt64(record, 16);
            lock (gate)
            {
                presentsSeen++;
                Stream stream;
                if (!streams.TryGetValue(pid, out stream)) streams[pid] = stream = new Stream();
                stream.Stamps[stream.Head] = stamp;
                stream.Head = (stream.Head + 1) % stream.Stamps.Length;
                if (stream.Count < stream.Stamps.Length) stream.Count++;
                stream.Last = stamp;
            }
        }

        /// Frames per second over the last `seconds` seconds (oldest first) for whichever of pids
        /// presented most recently, ending at the current time. Seconds before its first recorded
        /// frame are NaN.
        public float[] History(System.Collections.Generic.ICollection<int> pids, int seconds)
        {
            var result = new float[seconds];
            for (int i = 0; i < seconds; i++) result[i] = float.NaN;
            long frequency = Stopwatch.Frequency;
            lock (gate)
            {
                Stream best = null;
                foreach (int pid in pids)
                {
                    Stream stream;
                    if (streams.TryGetValue(pid, out stream) && stream.Count >= 2 && (best == null || stream.Last > best.Last))
                        best = stream;
                }
                if (best == null) return result;

                long newest = Stopwatch.GetTimestamp();
                int start = (best.Head - best.Count + best.Stamps.Length) % best.Stamps.Length;
                long oldest = best.Stamps[start];
                for (int i = 0; i < seconds; i++)
                    if (newest - (long)(seconds - i) * frequency >= oldest - frequency) result[i] = 0;
                for (int i = 0; i < best.Count; i++)
                {
                    long age = newest - best.Stamps[(start + i) % best.Stamps.Length];
                    if (age < 0 || age >= (long)seconds * frequency) continue;
                    int bin = seconds - 1 - (int)(age / frequency);
                    result[bin]++;
                }
            }
            return result;
        }

        /// Frame rate of whichever of pids presented most recently (an app, or the child
        /// process that draws for it, as browsers and Electron apps do): frames in the last
        /// second, and the 1% low, the average rate of the slowest 1% of frames over the last
        /// 10 seconds. Measured up to the newest frame (ETW delivers in batches); NaN when none
        /// of them has presented for a while.
        public void Read(System.Collections.Generic.ICollection<int> pids, out float fps, out float low)
        {
            fps = low = float.NaN;
            long frequency = Stopwatch.Frequency;
            long now = Stopwatch.GetTimestamp();
            long[] recent = null;
            lock (gate)
            {
                // Forget processes that stopped presenting a while ago.
                var stale = new System.Collections.Generic.List<int>();
                foreach (var pair in streams)
                    if (now - pair.Value.Last > frequency * 30) stale.Add(pair.Key);
                foreach (int pid in stale) streams.Remove(pid);

                Stream best = null;
                foreach (int pid in pids)
                {
                    Stream stream;
                    if (streams.TryGetValue(pid, out stream) && stream.Count >= 2 && (best == null || stream.Last > best.Last))
                        best = stream;
                }
                if (Program.Debug) Program.Log("frames: " + eventsSeen + " events, " + presentsSeen + " presents seen, " + streams.Count + " processes presenting, candidates " + pids.Count + (best != null ? ", found" : ", none"));
                if (best == null) return;
                recent = new long[best.Count];
                int start = (best.Head - best.Count + best.Stamps.Length) % best.Stamps.Length;
                for (int i = 0; i < best.Count; i++) recent[i] = best.Stamps[(start + i) % best.Stamps.Length];
            }
            long newest = recent[recent.Length - 1];
            if (now - newest > frequency * 5 / 2) return; // gone quiet

            int inSecond = 0;
            var intervals = new System.Collections.Generic.List<long>();
            for (int i = recent.Length - 1; i >= 0; i--)
            {
                long age = newest - recent[i];
                if (age > frequency * 10) break;
                if (age < frequency) inSecond++;
                if (i > 0) intervals.Add(recent[i] - recent[i - 1]);
            }
            fps = inSecond;

            if (intervals.Count >= 10)
            {
                intervals.Sort();
                int slowest = Math.Max(1, intervals.Count / 100);
                double total = 0;
                for (int i = intervals.Count - slowest; i < intervals.Count; i++) total += intervals[i];
                double seconds = total / slowest / frequency;
                if (seconds > 0) low = (float)(1 / seconds);
            }
        }

        static class Etw
        {
            [UnmanagedFunctionPointer(CallingConvention.Winapi)]
            public delegate void EventRecordCallback(IntPtr record);

            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "StartTraceW")]
            public static extern int StartTrace(out ulong handle, string name, IntPtr properties);
            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "ControlTraceW")]
            public static extern int ControlTrace(ulong handle, string name, IntPtr properties, uint code);
            [DllImport("advapi32.dll")]
            public static extern int EnableTraceEx2(ulong handle, ref Guid provider, uint code, byte level,
                ulong matchAny, ulong matchAll, uint timeout, IntPtr parameters);
            [DllImport("advapi32.dll", EntryPoint = "OpenTraceW", SetLastError = true)]
            public static extern ulong OpenTrace(IntPtr logfile);
            [DllImport("advapi32.dll")]
            public static extern int ProcessTrace(ulong[] handles, uint count, IntPtr start, IntPtr end);
            [DllImport("advapi32.dll")]
            public static extern int CloseTrace(ulong handle);
        }
    }
}
