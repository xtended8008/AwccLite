// Thin wrapper around the Alienware firmware's WMI interface.
//
// Protocol recovered from Alienware Command Center (OCControl.Service.Common.dll,
// class OCControl.Services.Alienware.Thermal):
//   root\WMI : AWCCWmiMethodFunction.InstanceName="ACPI\PNP0C14\AWCC_0"
//   Each method takes a UInt32 "arg2" and returns a UInt32 "argr" (0xFFFFFFFF = failure).
//   arg2 = (argument << 8) | operation
//
//   Thermal_Control     op 1   activate mode (argument = mode id)   -> argr 0 on success
//   Thermal_Information op 2   packed entry counts (one per byte)
//                       op 3   id of entry #argument (low byte; high byte > 0 = read-only)
//                       op 4   temperature (°C) of sensor id (from Linux alienware-wmi)
//                       op 5   fan RPM of fan id (from Linux alienware-wmi)
//                       op 6   fan speed percent of fan id (OCControl.Service.Common)
//                       op 8/9 fan min/max RPM of fan id (OCControl.Service.Common)
//                       op 10  default mode id
//                       op 11  current mode id (from the Linux alienware-wmi driver; not seen in AWCC)
using System;
using System.Collections.Generic;
using System.Management;
using System.Threading;
using Microsoft.Win32;

namespace AwLite
{
    public class AwccException : Exception
    {
        public bool AccessDenied { get; private set; }
        public AwccException(string message, bool accessDenied, Exception inner)
            : base(message, inner) { AccessDenied = accessDenied; }
    }

    public static class Awcc
    {
        public const uint Failure = 0xFFFFFFFF;

        const string InstancePath = @"AWCCWmiMethodFunction.InstanceName=""ACPI\\PNP0C14\\AWCC_0""";
        static readonly object Lock = new object();
        static ManagementObject _instance;

        static ManagementObject Instance
        {
            get
            {
                if (_instance == null)
                {
                    var scope = new ManagementScope(@"\\.\root\WMI");
                    var obj = new ManagementObject(scope, new ManagementPath(InstancePath), null);
                    obj.Get();
                    _instance = obj;
                }
                return _instance;
            }
        }

        public static uint Call(string method, uint arg)
        {
            lock (Lock)
            {
                try
                {
                    using (ManagementBaseObject input = Instance.GetMethodParameters(method))
                    {
                        input["arg2"] = arg;
                        using (ManagementBaseObject output = Instance.InvokeMethod(method, input, null))
                        {
                            uint result = Convert.ToUInt32(output["argr"]);
                            Thread.Sleep(5); // AWCC pauses 5 ms after every call
                            return result;
                        }
                    }
                }
                catch (ManagementException ex)
                {
                    ResetInstance();
                    bool denied = ex.ErrorCode == ManagementStatus.AccessDenied;
                    throw new AwccException(denied
                        ? "Access denied: AwLite needs to run as administrator."
                        : method + " failed: " + ex.Message.Trim(), denied, ex);
                }
                catch (UnauthorizedAccessException ex)
                {
                    ResetInstance();
                    throw new AwccException("Access denied: AwLite needs to run as administrator.", true, ex);
                }
                catch (Exception ex)
                {
                    ResetInstance();
                    throw new AwccException(method + " failed: " + ex.Message.Trim(), false, ex);
                }
            }
        }

        static void ResetInstance()
        {
            if (_instance != null)
            {
                try { _instance.Dispose(); } catch { }
                _instance = null;
            }
        }

        public static uint Info(byte op, byte argument)
        {
            return Call("Thermal_Information", ((uint)argument << 8) | op);
        }

        /// <summary>Switch thermal mode. Returns false if the firmware rejected it.</summary>
        public static bool SetMode(int modeId)
        {
            if (modeId < Modes.First || modeId > Modes.Last)
                throw new ArgumentOutOfRangeException("modeId");
            return Call("Thermal_Control", ((uint)modeId << 8) | 1) == 0;
        }

        /// <summary>Current mode id, or -1 if the firmware doesn't report it.</summary>
        public static int GetCurrentMode()
        {
            uint r = Info(11, 0);
            if (r == Failure) return -1;
            int id = (int)(r & 0xFF);
            return Modes.IsModeId(id) ? id : -1;
        }

        public static int GetDefaultMode()
        {
            uint r = Info(10, 0);
            if (r == Failure) return -1;
            int id = (int)(r & 0xFF);
            return Modes.IsModeId(id) ? id : -1;
        }

        /// <summary>All entry ids the firmware lists (fans 50-99, modes 150-199, sensors...).</summary>
        public static List<int> ListIds()
        {
            uint counts = Info(2, 0);
            if (counts == Failure)
                throw new AwccException("This system doesn't report thermal entries.", false, null);

            int total = (int)(counts & 0xFF) + (int)((counts >> 8) & 0xFF)
                      + (int)((counts >> 16) & 0xFF) + (int)((counts >> 24) & 0xFF);
            if (total > 255) total = 255;

            var ids = new List<int>();
            for (int i = 0; i < total; i++)
            {
                uint r = Info(3, (byte)i);
                if (r != Failure) ids.Add((int)(r & 0xFF));
            }
            return ids;
        }

        /// <summary>Supported modes, default first (same order AWCC uses). Includes G-Mode if listed.</summary>
        public static List<int> ListModes()
        {
            int def = GetDefaultMode();
            var modes = new List<int>();
            if (def > 0) modes.Add(def);
            foreach (int id in ListIds())
                if (Modes.IsModeId(id) && !modes.Contains(id))
                    modes.Add(id);
            return modes;
        }

        /// <summary>
        /// Power adapters, via AWCCWmiMethodFunction.PowerInformation (OCControl.Service.Common
        /// PowerInformation: op 1 = adapter count, op 2 = power of adapter #argument, op 4 = status).
        /// Returns the highest adapter power, or -1 if the firmware doesn't report one.
        /// </summary>
        public static int AdapterWatts(out int count, out int status, out string raw)
        {
            count = -1; status = -1;
            uint c = Call("PowerInformation", 1);
            uint st = Call("PowerInformation", 4);
            if (st != Failure) status = (int)st;
            int best = -1;
            var parts = new List<string>();
            if (c != Failure && c < 16)
            {
                count = (int)c;
                for (int i = 0; i < count; i++)
                {
                    uint w = Call("PowerInformation", ((uint)i << 8) | 2);
                    parts.Add(string.Format("#{0}=0x{1:X}", i, w));
                    if (w != Failure && (int)w > best) best = (int)w;
                }
            }
            raw = string.Format("count 0x{0:X}, status 0x{1:X}, power [{2}]", c, st, string.Join(" ", parts.ToArray()));
            return best;
        }

        public class Sensor
        {
            public int Id;
            public bool IsFan;
            public string Name;
            public int Value; // °C or RPM, -1 if unreadable
            public override string ToString()
            {
                return Name + ": " + (Value < 0 ? "n/a" : Value + (IsFan ? " RPM" : " \u00B0C"));
            }
        }

        /// <summary>
        /// Fans and temperature sensors. Entry layout from op 2 (as in Linux alienware-wmi):
        /// byte 0 = fan count, byte 1 = sensor count; op 3 lists fans first, then sensors.
        /// </summary>
        public static List<Sensor> ListSensors()
        {
            uint counts = Info(2, 0);
            var list = new List<Sensor>();
            if (counts == Failure) return list;
            int fans = (int)(counts & 0xFF), temps = (int)((counts >> 8) & 0xFF);
            for (int i = 0; i < fans + temps && i < 255; i++)
            {
                uint r = Info(3, (byte)i);
                if (r == Failure) continue;
                int id = (int)(r & 0xFF);
                bool fan = i < fans;
                list.Add(new Sensor { Id = id, IsFan = fan, Name = fan ? FanName(id) : TempName(id), Value = -1 });
            }
            return list;
        }

        public static void ReadSensors(List<Sensor> sensors)
        {
            foreach (Sensor s in sensors)
            {
                uint r = Info(s.IsFan ? (byte)5 : (byte)4, (byte)s.Id);
                s.Value = r == Failure ? -1 : (int)(r & 0xFFFF);
            }
        }

        /// <summary>Fan speed percentage (0-100) from Thermal_Information op 6, or -1 if unsupported.</summary>
        public static int GetFanPercent(int fanId)
        {
            if (fanId < 50 || fanId > 99) return -1;
            uint r = Info(6, (byte)fanId);
            if (r == Failure) return -1;
            int pct = (int)(r & 0xFFFF);
            return pct >= 0 && pct <= 100 ? pct : -1;
        }

        static string FanName(int id)
        {
            switch (id)
            {
                case 0x32: return "CPU fan";
                case 0x33: return "GPU fan";
                case 0x34: return "PCI fan";
                case 0x35: return "Mid fan";
                default: return string.Format("Fan 0x{0:X2}", id);
            }
        }

        static string TempName(int id)
        {
            switch (id)
            {
                case 0x01: return "CPU";
                case 0x06: return "GPU";
                default: return string.Format("Sensor 0x{0:X2}", id);
            }
        }

        public static string Model()
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS"))
                {
                    object v = key == null ? null : key.GetValue("SystemProductName");
                    return v == null ? "Unknown model" : v.ToString();
                }
            }
            catch { return "Unknown model"; }
        }

        /// <summary>Watcher for firmware events (G-key and other hotkeys arrive here).</summary>
        public static ManagementEventWatcher CreateBiosEventWatcher()
        {
            return new ManagementEventWatcher(new ManagementScope(@"\\.\root\WMI"),
                new WqlEventQuery("SELECT * FROM BIOSEvent"));
        }

        /// <summary>Raw BIOSEvent payload bytes. AWCC reads Data as byte[] directly; some MOFs wrap it in Data.Bytes.</summary>
        public static byte[] BiosEventBytes(ManagementBaseObject ev)
        {
            try
            {
                object raw = ev["Data"];
                var direct = raw as byte[];
                if (direct != null) return direct;
                var data = raw as ManagementBaseObject;
                if (data != null) return data["Bytes"] as byte[];
            }
            catch { }
            return null;
        }

        /// <summary>BIOSEvent payload as hex, trailing zero bytes dropped.</summary>
        public static string BiosEventHex(ManagementBaseObject ev)
        {
            return FormatHexTrimmed(BiosEventBytes(ev));
        }

        public static string FormatHexTrimmed(byte[] bytes)
        {
            if (bytes == null) return "";
            int len = bytes.Length;
            while (len > 0 && bytes[len - 1] == 0) len--;
            return BitConverter.ToString(bytes, 0, len).Replace("-", "");
        }

        /// <summary>True for the firmware AC/power-status BIOSEvent (OCControl.Service.Overclocking OnBiosEvent).</summary>
        public static bool IsPowerBiosEvent(byte[] bytes)
        {
            return bytes != null && bytes.Length >= 6 && bytes[4] == 0x05 && bytes[5] == 0xE0;
        }
    }
}
