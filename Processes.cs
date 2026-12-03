// The busiest processes, for the CPU, memory and GPU cards: one NtQuerySystemInformation call a
// second lists every process with its CPU time and private working set (what Task Manager's
// Memory column shows); CPU use is the change in CPU time since the last call, over all logical
// processors. GPU use per process comes from the same "GPU Engine" counters as the GPU's usage
// (see GpuEngines). Processes with the same name are added up, as Task Manager's app groups are
// (a browser's dozens of processes count as one).
//
// Only read while the charts are open.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinNotch
{
    sealed class TopProcess
    {
        public string Name;
        public float Value;   // CPU and GPU: 0..1; memory: bytes
    }

    /// The top three of each, replaced as a whole each second (read from any thread).
    sealed class ProcessTops
    {
        public TopProcess[] Cpu = new TopProcess[0], Memory = new TopProcess[0], Gpu = new TopProcess[0];
    }

    sealed class ProcessMonitor
    {
        public const int Shown = 3;

        IntPtr buffer = IntPtr.Zero;
        int bufferSize = 512 * 1024;
        Dictionary<long, long> lastTimes = new Dictionary<long, long>();
        long lastStamp;
        readonly int processors = Environment.ProcessorCount;

        /// Reads every process once. gpuByPid: each process's GPU use (0..1), or null.
        public ProcessTops Sample(Dictionary<int, float> gpuByPid)
        {
            if (buffer == IntPtr.Zero) buffer = Marshal.AllocHGlobal(bufferSize);
            int needed, status;
            while ((status = NtQuerySystemInformation(5 /* SystemProcessInformation */, buffer, bufferSize, out needed)) == unchecked((int)0xC0000004))
            {
                Marshal.FreeHGlobal(buffer);
                bufferSize = Math.Max(bufferSize * 2, needed + 64 * 1024);
                buffer = Marshal.AllocHGlobal(bufferSize);
            }
            if (status != 0) return null;

            long stamp = Stopwatch.GetTimestamp();
            double elapsed100ns = lastStamp == 0 ? 0 : (stamp - lastStamp) * 1e7 / Stopwatch.Frequency;
            lastStamp = stamp;

            var times = new Dictionary<long, long>();
            var cpu = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var memory = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var gpu = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            long offset = 0;
            while (true)
            {
                IntPtr entry = new IntPtr(buffer.ToInt64() + offset);
                int next = Marshal.ReadInt32(entry, 0x00);
                long privateBytes = Marshal.ReadInt64(entry, 0x08);
                long createTime = Marshal.ReadInt64(entry, 0x20);
                long cpuTime = Marshal.ReadInt64(entry, 0x28) + Marshal.ReadInt64(entry, 0x30);
                int nameLength = Marshal.ReadInt16(entry, 0x38) & 0xFFFF;
                IntPtr namePointer = Marshal.ReadIntPtr(entry, 0x40);
                long pid = Marshal.ReadInt64(entry, 0x50);

                if (pid != 0 && namePointer != IntPtr.Zero && nameLength > 0)
                {
                    string name = Marshal.PtrToStringUni(namePointer, nameLength / 2);
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
                    // Keyed by pid and start time, so a reused pid doesn't count its predecessor's time.
                    long key = pid ^ (createTime << 20);
                    times[key] = cpuTime;
                    long before;
                    if (elapsed100ns > 0 && lastTimes.TryGetValue(key, out before) && cpuTime >= before)
                        Add(cpu, name, (cpuTime - before) / (elapsed100ns * processors));
                    if (name != "System" && name != "Memory Compression" && name != "Registry")
                        Add(memory, name, privateBytes);
                    float g;
                    if (gpuByPid != null && gpuByPid.TryGetValue((int)pid, out g) && g > 0) Add(gpu, name, g);
                }
                if (next == 0) break;
                offset += next;
            }
            lastTimes = times;

            return new ProcessTops { Cpu = Top(cpu, 1), Memory = Top(memory, double.MaxValue), Gpu = Top(gpu, 1) };
        }

        static void Add(Dictionary<string, double> sums, string name, double value)
        {
            double sum;
            sums.TryGetValue(name, out sum);
            sums[name] = sum + value;
        }

        static TopProcess[] Top(Dictionary<string, double> sums, double cap)
        {
            var list = new List<KeyValuePair<string, double>>(sums);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            var top = new List<TopProcess>();
            foreach (var pair in list)
            {
                if (top.Count == Shown || pair.Value <= 0) break;
                top.Add(new TopProcess { Name = pair.Key, Value = (float)Math.Min(cap, pair.Value) });
            }
            return top.ToArray();
        }

        [DllImport("ntdll.dll")]
        static extern int NtQuerySystemInformation(int infoClass, IntPtr info, int length, out int returnLength);
    }
}
