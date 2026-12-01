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
