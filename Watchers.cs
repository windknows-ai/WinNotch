// Brightness and Bluetooth, as they change.
//
//   * Brightness: the WmiMonitorBrightnessEvent the display driver raises (the laptop's own
//     panel; external monitors over DDC/CI don't raise it).
//   * Bluetooth: a WinRT DeviceWatcher over paired Bluetooth and Bluetooth LE devices, which
//     reports each one's IsConnected as it changes. On connecting, the battery level Windows
//     records for the device (the one Settings shows for headsets) is looked up, if it has one.
//
// WinRT async calls are waited on directly (Status / GetResults) rather than awaited: with the
// split metadata in System32\WinMetadata, the .NET await adapters don't bind.

using System;
using System.Collections.Generic;
using System.Management;
using System.Threading;
using Windows.Devices.Enumeration;
using Windows.Foundation;

namespace WinNotch
{
    static class WinRT
    {
        public static T Wait<T>(IAsyncOperation<T> operation, int timeoutMs = 5000)
        {
            int waited = 0;
            while (operation.Status == AsyncStatus.Started && waited < timeoutMs)
            {
                Thread.Sleep(10);
                waited += 10;
            }
            if (operation.Status != AsyncStatus.Completed) return default(T);
            return operation.GetResults();
        }
    }

    sealed class BrightnessWatcher
    {
        public event Action<int> Changed;
        ManagementEventWatcher watcher;

        public bool Start(Action<Action> post)
        {
            try
            {
                watcher = new ManagementEventWatcher(new ManagementScope(@"root\WMI"),
                    new EventQuery("SELECT * FROM WmiMonitorBrightnessEvent"));
                watcher.EventArrived += (sender, e) =>
                {
                    int level = Convert.ToInt32(e.NewEvent.Properties["Brightness"].Value);
                    post(() => { if (Changed != null) Changed(level); });
                };
                watcher.Start();
                Program.Log("brightness: watching");
                return true;
            }
            catch (Exception e)
            {
                Program.Log("brightness: " + e.Message);
                watcher = null;
                return false;
            }
        }

        public void Stop()
        {
            if (watcher == null) return;
            try { watcher.Stop(); watcher.Dispose(); } catch { }
            watcher = null;
        }
    }

    sealed class BluetoothWatcher
    {
        /// (name, connected, battery percent or -1)
        public event Action<string, bool, int> Changed;

        const string ConnectedKey = "System.Devices.Aep.IsConnected";
        const string ContainerKey = "System.Devices.Aep.ContainerId";
        const string BatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";

        DeviceWatcher watcher;
        Action<Action> post;
        readonly object gate = new object();
        readonly Dictionary<string, bool> connected = new Dictionary<string, bool>();
        readonly Dictionary<string, string> names = new Dictionary<string, string>();
        readonly Dictionary<string, Guid> containers = new Dictionary<string, Guid>();

        public bool Start(Action<Action> post)
        {
            this.post = post;
            try
            {
                // Paired classic Bluetooth and Bluetooth LE association endpoints.
                string query = "(System.Devices.Aep.ProtocolId:=\"{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}\""
                    + " OR System.Devices.Aep.ProtocolId:=\"{bb7bb05e-5972-42b5-94fc-76eaa7084d49}\")"
                    + " AND System.Devices.Aep.IsPaired:=System.StructuredQueryType.Boolean#True";
                watcher = DeviceInformation.CreateWatcher(query, new[] { ConnectedKey, ContainerKey }, DeviceInformationKind.AssociationEndpoint);
                // All three of Added, Updated and Removed need handlers, or the watcher never
                // enumerates at all.
                watcher.Added += (w, info) => Remember(info.Id, info.Name, info.Properties);
                watcher.Updated += (w, update) => OnUpdate(update);
                watcher.Removed += (w, update) => { lock (gate) { names.Remove(update.Id); connected.Remove(update.Id); } };
                watcher.EnumerationCompleted += (w, o) =>
                {
                    lock (gate) Program.Log("bluetooth: " + names.Count + " paired, " + Count(true) + " connected");
                    WatchBatteries();
                };
                watcher.Start();
                return true;
            }
            catch (Exception e)
            {
                Program.Log("bluetooth: " + e.Message);
                watcher = null;
                return false;
            }
        }

        public void Stop()
        {
            if (watcher == null) return;
            try { watcher.Stop(); } catch { }
            watcher = null;
            if (batteryTimer != null) { batteryTimer.Dispose(); batteryTimer = null; }
        }

        // MARK: Battery, while connected

        /// (name, percent): a connected device's battery fell to 20% or 10%.
        public event Action<string, int> LowBattery;

        readonly Dictionary<string, int> batteries = new Dictionary<string, int>();   // id → last level read
        readonly Dictionary<string, int> warnedAt = new Dictionary<string, int>();    // id → the threshold last warned about
        System.Threading.Timer batteryTimer;

        /// Connected devices whose battery Windows knows, as last read: (name, percent).
        public List<KeyValuePair<string, int>> Batteries()
        {
            var result = new List<KeyValuePair<string, int>>();
            lock (gate)
                foreach (var pair in batteries)
                {
                    bool on;
                    string name;
                    if (connected.TryGetValue(pair.Key, out on) && on && names.TryGetValue(pair.Key, out name))
                        result.Add(new KeyValuePair<string, int>(name, pair.Value));
                }
            return result;
        }

        /// Reads every connected device's battery now and then every few minutes after.
        void WatchBatteries()
        {
            if (batteryTimer != null) return;
            batteryTimer = new System.Threading.Timer(delegate { ReadBatteries(); }, null, 3000, 3 * 60 * 1000);
        }

        void ReadBatteries()
        {
            var ids = new List<KeyValuePair<string, Guid>>();
            lock (gate)
                foreach (var pair in connected)
                {
                    Guid container;
                    if (pair.Value && containers.TryGetValue(pair.Key, out container) && container != Guid.Empty)
                        ids.Add(new KeyValuePair<string, Guid>(pair.Key, container));
                }
            foreach (var pair in ids)
            {
                int level = Battery(pair.Value);
                if (level < 0) continue;
                string name;
                int threshold = level <= 10 ? 10 : level <= 20 ? 20 : 0;
                int warned;
                lock (gate)
                {
                    batteries[pair.Key] = level;
                    if (!names.TryGetValue(pair.Key, out name)) continue;
                    warnedAt.TryGetValue(pair.Key, out warned);
                    // Charged back up: warn again next time it runs low.
                    if (threshold == 0) { warnedAt.Remove(pair.Key); continue; }
                    if (warned != 0 && warned <= threshold) continue;
                    warnedAt[pair.Key] = threshold;
                }
                Program.Log("bluetooth: " + name + " battery low (" + level + "%)");
                int shown = level;
                post(() => { if (LowBattery != null) LowBattery(name, shown); });
            }
        }

        int Count(bool state)
        {
            int n = 0;
            foreach (var pair in connected) if (pair.Value == state) n++;
            return n;
        }

        void Remember(string id, string name, IReadOnlyDictionary<string, object> properties)
        {
            lock (gate)
            {
                names[id] = name;
                object value;
                if (properties.TryGetValue(ConnectedKey, out value) && value is bool) connected[id] = (bool)value;
                if (properties.TryGetValue(ContainerKey, out value) && value is Guid) containers[id] = (Guid)value;
                bool state;
                connected.TryGetValue(id, out state);
                Program.Log("bluetooth: paired " + name + (state ? " (connected)" : ""));
            }
        }

        void OnUpdate(DeviceInformationUpdate update)
        {
            object value;
            if (!update.Properties.TryGetValue(ConnectedKey, out value) || !(value is bool)) return;
            bool now = (bool)value;
            string name;
            Guid container;
            lock (gate)
            {
                // Only a change to a device already known is news (enumeration takes a few
                // seconds, and its first reports are just the current state).
                bool before;
                bool known = connected.TryGetValue(update.Id, out before);
                connected[update.Id] = now;
                if (!known || before == now) return;
                if (!names.TryGetValue(update.Id, out name)) return;
                containers.TryGetValue(update.Id, out container);
            }
            Program.Log("bluetooth: " + name + (now ? " connected" : " disconnected"));
            post(() => { if (Changed != null) Changed(name, now, -1); });

            // Headsets report their battery a moment after connecting; look twice.
            if (now && container != Guid.Empty)
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    foreach (int delay in new[] { 700, 2000 })
                    {
                        Thread.Sleep(delay);
                        int battery = Battery(container);
                        if (battery < 0) continue;
                        lock (gate) batteries[update.Id] = battery;
                        post(() => { if (Changed != null) Changed(name, true, battery); });
                        return;
                    }
                });
            }
        }

        /// The battery level recorded on any device node of the container, or -1.
        static int Battery(Guid container)
        {
            try
            {
                string query = "System.Devices.ContainerId:=\"{" + container + "}\"";
                var devices = WinRT.Wait(DeviceInformation.FindAllAsync(query, new[] { BatteryKey }, DeviceInformationKind.Device));
                if (devices == null) return -1;
                foreach (var device in devices)
                {
                    object value;
                    if (device.Properties.TryGetValue(BatteryKey, out value) && value != null)
                    {
                        int level = Convert.ToInt32(value);
                        if (level >= 0 && level <= 100) return level;
                    }
                }
            }
            catch { }
            return -1;
        }
    }
}
