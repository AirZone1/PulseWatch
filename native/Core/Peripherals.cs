using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace PulseWatch.Core
{
    public sealed class PeripheralBattery
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        /// <summary>"Controller" or "Bluetooth".</summary>
        public string Kind { get; init; } = "";
        public int Percent { get; init; }
        public bool Connected { get; init; } = true;
        public bool Charging { get; init; }
    }

    /// <summary>
    /// Fast, allocation-light battery reader for wireless Xbox/XInput controllers (xinput1_4.dll)
    /// and paired Bluetooth peripherals such as mice, keyboards and headsets (cfgmgr32.dll DEVPKEY_Bluetooth_Battery).
    /// </summary>
    public static class Peripherals
    {
        // ───────────── XInput wireless controllers ─────────────

        [StructLayout(LayoutKind.Sequential)]
        private struct XInputState
        {
            public uint PacketNumber;
            public ushort Buttons;
            public byte LeftTrigger, RightTrigger;
            public short ThumbLX, ThumbLY, ThumbRX, ThumbRY;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XInputBatteryInfo
        {
            public byte BatteryType;
            public byte BatteryLevel;
        }

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
        private static extern uint XInputGetState(uint userIndex, out XInputState state);

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetBatteryInformation")]
        private static extern uint XInputGetBatteryInformation(uint userIndex, byte devType, out XInputBatteryInfo info);

        private static bool _xinputUnavailable;

        // ───────────── PnP / Bluetooth battery (cfgmgr32) ─────────────

        [StructLayout(LayoutKind.Sequential)]
        private struct DevPropKey
        {
            public Guid Fmtid;
            public uint Pid;
            public DevPropKey(string guid, uint pid) { Fmtid = new Guid(guid); Pid = pid; }
        }

        private static readonly DevPropKey KeyBtBattery = new("104EA319-6EE2-4701-BD47-8DDBF425BBE5", 2);
        private static readonly DevPropKey KeyFriendlyName = new("A45C254E-DF1C-4EFD-8020-67D146A850E0", 14);
        private static readonly DevPropKey KeyName = new("B725F130-47EF-101A-A5F1-02608C9EEBAC", 10);
        private static readonly DevPropKey KeyIsConnected = new("83DA6326-97A6-4088-9453-A1923F573B29", 15);

        private const uint CmGetDeviceIdListFilterEnum = 0x00000001;
        private const uint DevPropTypeByte = 0x00000003;
        private const uint DevPropTypeBoolean = 0x00000011;
        private const uint DevPropTypeString = 0x00000012;
        private const uint DnStarted = 0x00000008;

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_ID_List_SizeW(out uint len, string? filter, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_ID_ListW(string? filter, char[] buffer, uint bufferLen, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_DevNode_PropertyW(uint devInst, ref DevPropKey key, out uint propType, byte[]? buffer, ref uint bufferSize, uint flags);

        public static List<PeripheralBattery> ReadAll()
        {
            var list = new List<PeripheralBattery>();
            ReadControllers(list);
            ReadBluetooth(list);
            return list;
        }

        private static void ReadControllers(List<PeripheralBattery> list)
        {
            if (_xinputUnavailable) return;
            try
            {
                for (uint i = 0; i < 4; i++)
                {
                    if (XInputGetState(i, out _) != 0) continue;
                    if (XInputGetBatteryInformation(i, 0, out var b) != 0) continue;
                    // 0 = disconnected, 1 = wired, 2 = alkaline, 3 = nimh
                    if (b.BatteryType is < 2 or > 3) continue;
                    int pct = b.BatteryLevel switch { 0 => 10, 1 => 30, 2 => 65, _ => 100 };
                    list.Add(new PeripheralBattery
                    {
                        Id = $"xinput:{i + 1}",
                        Name = L.T($"בקר משחק אלחוטי #{i + 1}", $"Wireless controller #{i + 1}"),
                        Kind = "Controller",
                        Percent = pct,
                        Connected = true
                    });
                }
            }
            catch (DllNotFoundException) { _xinputUnavailable = true; }
            catch { }
        }

        private static void ReadBluetooth(List<PeripheralBattery> list)
        {
            var seenNames = new Dictionary<string, PeripheralBattery>(StringComparer.OrdinalIgnoreCase);
            foreach (string enumerator in new[] { "BTHLEDevice", "BTHENUM" })
            {
                try
                {
                    if (CM_Get_Device_ID_List_SizeW(out uint len, enumerator, CmGetDeviceIdListFilterEnum) != 0 || len <= 1) continue;
                    var buf = new char[len];
                    if (CM_Get_Device_ID_ListW(enumerator, buf, len, CmGetDeviceIdListFilterEnum) != 0) continue;
                    int start = 0;
                    for (int i = 0; i < buf.Length; i++)
                    {
                        if (buf[i] != '\0') continue;
                        if (i == start) break;
                        string id = new(buf, start, i - start);
                        start = i + 1;
                        InspectBtNode(id, seenNames);
                    }
                }
                catch { }
            }
            list.AddRange(seenNames.Values.OrderByDescending(x => x.Connected).ThenBy(x => x.Name));
        }

        private static void InspectBtNode(string deviceId, Dictionary<string, PeripheralBattery> seenNames)
        {
            if (CM_Locate_DevNodeW(out uint inst, deviceId, 0) != 0) return;
            var batKey = KeyBtBattery;
            uint size = 4;
            var bBuf = new byte[4];
            if (CM_Get_DevNode_PropertyW(inst, ref batKey, out uint type, bBuf, ref size, 0) != 0 || type != DevPropTypeByte || size < 1)
                return;
            int pct = bBuf[0];
            if (pct is < 0 or > 100) return;

            string? name = ReadStringProp(inst, KeyFriendlyName) ?? ReadStringProp(inst, KeyName);
            if (string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim();

            bool connected = ReadBoolProp(inst, KeyIsConnected)
                          ?? (CM_Get_DevNode_Status(out uint st, out _, inst, 0) == 0 && (st & DnStarted) != 0);

            var entry = new PeripheralBattery
            {
                Id = "bt:" + name,
                Name = name,
                Kind = "Bluetooth",
                Percent = pct,
                Connected = connected
            };

            if (!seenNames.TryGetValue(name, out var prev) || (entry.Connected && !prev.Connected))
                seenNames[name] = entry;
        }

        private static string? ReadStringProp(uint inst, DevPropKey key)
        {
            uint size = 0;
            CM_Get_DevNode_PropertyW(inst, ref key, out uint type, null, ref size, 0);
            if (size < 2 || type != DevPropTypeString || size > 1024) return null;
            var buf = new byte[size];
            if (CM_Get_DevNode_PropertyW(inst, ref key, out type, buf, ref size, 0) != 0 || type != DevPropTypeString) return null;
            return Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0');
        }

        private static bool? ReadBoolProp(uint inst, DevPropKey key)
        {
            uint size = 4;
            var buf = new byte[4];
            if (CM_Get_DevNode_PropertyW(inst, ref key, out uint type, buf, ref size, 0) != 0 || type != DevPropTypeBoolean || size < 1)
                return null;
            return buf[0] != 0;
        }
    }
}
