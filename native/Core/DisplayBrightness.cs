using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;

namespace PulseWatch.Core
{
    public sealed class MonitorBrightness
    {
        public string Key { get; init; } = "";
        public string Name { get; init; } = "";
        public int Min { get; init; }
        public int Max { get; init; } = 100;
        public int Current { get; set; }
        public bool IsInternal { get; init; }
    }

    /// <summary>
    /// Physical monitor brightness via DDC/CI (dxva2.dll) for external desktop displays,
    /// plus WMI (WmiMonitorBrightness) for laptop / handheld built-in panels.
    /// Runs asynchronously on demand — never on the 1 s sensor hub thread.
    /// </summary>
    public static class DisplayBrightness
    {
        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref Rect lprcMonitor, IntPtr dwData);

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MonitorInfoEx
        {
            public int Size;
            public Rect Monitor;
            public Rect Work;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PhysicalMonitor
        {
            public IntPtr Handle;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
        }

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfoEx lpmi);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint count);

        [DllImport("dxva2.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count, [Out] PhysicalMonitor[] monitors);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool GetMonitorBrightness(IntPtr hPhysicalMonitor, out uint min, out uint current, out uint max);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool SetMonitorBrightness(IntPtr hPhysicalMonitor, uint newBrightness);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool DestroyPhysicalMonitors(uint count, [In] PhysicalMonitor[] monitors);

        private static readonly object Gate = new();

        public static List<MonitorBrightness> List()
        {
            var result = new List<MonitorBrightness>();
            lock (Gate)
            {
                try
                {
                    var handles = new List<IntPtr>();
                    EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref Rect _, IntPtr _) => { handles.Add(h); return true; }, IntPtr.Zero);
                    int idx = 0;
                    foreach (var hMon in handles)
                    {
                        var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
                        string devName = GetMonitorInfoW(hMon, ref info) ? info.DeviceName : $"DISPLAY{++idx}";
                        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || count == 0 || count > 8) continue;
                        var phys = new PhysicalMonitor[count];
                        if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, phys)) continue;
                        try
                        {
                            for (int i = 0; i < count; i++)
                            {
                                if (!GetMonitorBrightness(phys[i].Handle, out uint min, out uint cur, out uint max) || max <= min) continue;
                                string desc = string.IsNullOrWhiteSpace(phys[i].Description) ? devName : phys[i].Description.Trim();
                                string cleanDev = devName.Replace(@"\\.\  ".Trim(), "").Replace(@"\\.\", "");
                                result.Add(new MonitorBrightness
                                {
                                    Key = $"{devName}#{i}",
                                    Name = $"{desc} ({cleanDev})",
                                    Min = (int)min,
                                    Max = (int)max,
                                    Current = (int)Math.Clamp(cur, min, max),
                                    IsInternal = false
                                });
                            }
                        }
                        finally { DestroyPhysicalMonitors(count, phys); }
                    }
                }
                catch (Exception ex) { Log.Warn("DDC/CI scan: " + ex.Message); }

                // Fallback / supplement for laptop & handheld internal panels via WMI
                try
                {
                    using var q = new ManagementObjectSearcher(@"root\WMI", "SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness WHERE Active = True");
                    foreach (ManagementObject o in q.Get())
                    {
                        using (o)
                        {
                            string inst = o["InstanceName"]?.ToString() ?? "Internal";
                            int cur = Convert.ToInt32(o["CurrentBrightness"] ?? 50);
                            string key = "wmi:" + inst;
                            if (result.Any(x => x.Key == key)) continue;
                            result.Add(new MonitorBrightness
                            {
                                Key = key,
                                Name = L.T("מסך מובנה", "Built-in display"),
                                Min = 0,
                                Max = 100,
                                Current = Math.Clamp(cur, 0, 100),
                                IsInternal = true
                            });
                        }
                    }
                }
                catch { }
            }
            return result;
        }

        public static bool Set(string key, int value)
        {
            lock (Gate)
            {
                if (key.StartsWith("wmi:", StringComparison.Ordinal))
                {
                    string targetInst = key[4..];
                    try
                    {
                        using var q = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods WHERE Active = True");
                        foreach (ManagementObject o in q.Get())
                        {
                            using (o)
                            {
                                string inst = o["InstanceName"]?.ToString() ?? "";
                                if (inst != targetInst && targetInst != "Internal") continue;
                                o.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)Math.Clamp(value, 0, 100) });
                                return true;
                            }
                        }
                    }
                    catch (Exception ex) { Log.Warn("WMI brightness: " + ex.Message); }
                    return false;
                }

                try
                {
                    bool ok = false;
                    var handles = new List<IntPtr>();
                    EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref Rect _, IntPtr _) => { handles.Add(h); return true; }, IntPtr.Zero);
                    int idx = 0;
                    foreach (var hMon in handles)
                    {
                        var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
                        string devName = GetMonitorInfoW(hMon, ref info) ? info.DeviceName : $"DISPLAY{++idx}";
                        if (!key.StartsWith(devName + "#", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!int.TryParse(key[(devName.Length + 1)..], out int subIndex)) continue;
                        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || subIndex < 0 || subIndex >= count) continue;
                        var phys = new PhysicalMonitor[count];
                        if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, phys)) continue;
                        try
                        {
                            if (GetMonitorBrightness(phys[subIndex].Handle, out uint min, out _, out uint max) && max > min)
                            {
                                uint clamped = (uint)Math.Clamp(value, (int)min, (int)max);
                                ok = SetMonitorBrightness(phys[subIndex].Handle, clamped);
                            }
                        }
                        finally { DestroyPhysicalMonitors(count, phys); }
                        break;
                    }
                    return ok;
                }
                catch (Exception ex) { Log.Warn("DDC/CI set: " + ex.Message); return false; }
            }
        }

        public static void ApplySaved(IReadOnlyDictionary<string, int> saved)
        {
            if (saved.Count == 0) return;
            foreach (var (key, val) in saved)
                Set(key, val);
        }
    }
}
