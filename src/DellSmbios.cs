// Dell SMBIOS calling interface over WMI, used here for the keyboard backlight.
//
// This is the interface Linux drives with dell-smbios-wmi / dell-laptop; it is present on this
// machine as root\WMI classes (checked by GUID):
//   BFn       {A80593CE-A997-11DA-B012-B622A1EF5492}  method DoBFn(BDat Data [in, out])
//   WMI_Query {8D9DDCBC-A997-11DA-B012-B622A1EF5492}  descriptor: "DELL WMI", version, buffer size
//
// Buffer (little-endian), exactly <descriptor buffer size> bytes:
//   u16 class, u16 select, u32 input[4], u32 output[4], zeros...
//   output[0] is the status: 0 = ok, 0xFFFFFFFF/0xFFFFFFFE = not supported/failed.
//
// Keyboard backlight = class 4, select 11 (dell-laptop.c):
//   input[0]=0  info : output[1] low16 = supported modes, >>24 = type; output[2] >>16 & 0xFF = levels
//   input[0]=1  get  : output[1] = mode bitmask (low 16) | triggers<<16 | timeout<<24 | unit<<30
//                      output[2] = als setting | als value<<8 | level<<16 | AC timeout<<24 | unit<<30
//   input[0]=2  set  : input[1] = same layout as get's output[1]; input[2] = get's output[2]
//                      with the read-only ALS value (bits 8-15) cleared
// Level-based keyboards turn off with level 0; mode-based ones with mode bit 0 (BIT(0)).
using System;
using System.Management;
using System.Threading;

namespace AwLite
{
    public static class DellSmbios
    {
        public const uint StatusOk = 0;
        const int DefaultBufferSize = 32768;

        static readonly object Lock = new object();
        static ManagementScope _scope;
        static ManagementObject _bfn;
        static int _bufferSize;

        static ManagementScope Scope
        {
            get
            {
                if (_scope == null) _scope = new ManagementScope(@"\\.\root\WMI");
                return _scope;
            }
        }

        static ManagementObject Bfn
        {
            get
            {
                if (_bfn == null)
                {
                    using (var searcher = new ManagementObjectSearcher(Scope, new ObjectQuery("SELECT * FROM BFn")))
                    using (ManagementObjectCollection results = searcher.Get())
                    {
                        foreach (ManagementObject o in results)
                        {
                            if (_bfn == null) _bfn = o;
                            else o.Dispose();
                        }
                    }
                    if (_bfn == null)
                        throw new AwccException("This machine has no Dell SMBIOS WMI interface (BFn).", false, null);
                }
                return _bfn;
            }
        }

        /// <summary>Required buffer size from the Dell WMI descriptor (as Linux dell-wmi-descriptor reads it).</summary>
        public static int BufferSize
        {
            get
            {
                if (_bufferSize > 0) return _bufferSize;
                int size = DefaultBufferSize;
                try
                {
                    using (var searcher = new ManagementObjectSearcher(Scope, new ObjectQuery("SELECT * FROM WMI_Query")))
                    using (ManagementObjectCollection results = searcher.Get())
                    {
                        foreach (ManagementObject o in results)
                        {
                            using (o)
                            {
                                var q = o["QDATA"] as ManagementBaseObject;
                                byte[] b = q == null ? null : q["Bytes"] as byte[];
                                if (b != null && b.Length >= 16 && b[0] == 'D' && b[1] == 'E' && b[2] == 'L' && b[3] == 'L')
                                {
                                    int s = BitConverter.ToInt32(b, 12);
                                    if (s >= 36 && s <= 32768) size = s;
                                }
                            }
                            break;
                        }
                    }
                }
                catch (Exception ex) { Log.Write("Dell WMI descriptor not readable (" + ex.Message.Trim() + "); using " + size); }
                _bufferSize = size;
                return size;
            }
        }

        /// <summary>One SMBIOS call. Returns output[0..3].</summary>
        public static uint[] Call(ushort cls, ushort select, uint in0, uint in1, uint in2, uint in3)
        {
            lock (Lock)
            {
                try
                {
                    byte[] buf = new byte[BufferSize];
                    Put16(buf, 0, cls);
                    Put16(buf, 2, select);
                    Put32(buf, 4, in0);
                    Put32(buf, 8, in1);
                    Put32(buf, 12, in2);
                    Put32(buf, 16, in3);

                    using (var bdatClass = new ManagementClass(Scope, new ManagementPath("BDat"), null))
                    using (ManagementObject data = bdatClass.CreateInstance())
                    using (ManagementBaseObject input = Bfn.GetMethodParameters("DoBFn"))
                    {
                        data["Bytes"] = buf;
                        input["Data"] = data;
                        using (ManagementBaseObject output = Bfn.InvokeMethod("DoBFn", input, null))
                        {
                            var outData = output["Data"] as ManagementBaseObject;
                            byte[] result = outData == null ? null : outData["Bytes"] as byte[];
                            if (outData != null) outData.Dispose();
                            if (result == null || result.Length < 36)
                                throw new AwccException("DoBFn returned no data.", false, null);
                            Thread.Sleep(5);
                            return new uint[]
                            {
                                BitConverter.ToUInt32(result, 20), BitConverter.ToUInt32(result, 24),
                                BitConverter.ToUInt32(result, 28), BitConverter.ToUInt32(result, 32),
                            };
                        }
                    }
                }
                catch (AwccException) { ResetBfn(); throw; }
                catch (ManagementException ex)
                {
                    ResetBfn();
                    bool denied = ex.ErrorCode == ManagementStatus.AccessDenied;
                    throw new AwccException(denied ? "Access denied: needs administrator."
                                                   : "DoBFn failed: " + ex.Message.Trim(), denied, ex);
                }
                catch (UnauthorizedAccessException ex)
                {
                    ResetBfn();
                    throw new AwccException("Access denied: needs administrator.", true, ex);
                }
                catch (Exception ex)
                {
                    ResetBfn();
                    throw new AwccException("DoBFn failed: " + ex.Message.Trim(), false, ex);
                }
            }
        }

        static void ResetBfn()
        {
            if (_bfn != null)
            {
                try { _bfn.Dispose(); } catch { }
                _bfn = null;
            }
        }

        static void Put16(byte[] b, int at, ushort v) { b[at] = (byte)v; b[at + 1] = (byte)(v >> 8); }
        static void Put32(byte[] b, int at, uint v)
        {
            b[at] = (byte)v; b[at + 1] = (byte)(v >> 8); b[at + 2] = (byte)(v >> 16); b[at + 3] = (byte)(v >> 24);
        }
    }

    /// <summary>Keyboard backlight state as the firmware reports it (raw words kept for exact restore).</summary>
    public class KbdState
    {
        public uint Word1, Word2;
        public int ModeBit
        {
            get
            {
                uint m = Word1 & 0xFFFF;
                for (int i = 0; i < 16; i++) if ((m & (1u << i)) != 0) return i;
                return -1;
            }
        }
        public int Level { get { return (int)((Word2 >> 16) & 0xFF); } }
        public override string ToString()
        {
            return string.Format("mode bit {0}, level {1} [0x{2:X8} 0x{3:X8}]", ModeBit, Level, Word1, Word2);
        }
    }

    public class KbdInfo
    {
        public uint Modes;
        public int Type, Levels;
        public uint Raw1, Raw2, Raw3;
        public override string ToString()
        {
            return string.Format("modes 0x{0:X4}, type {1}, levels {2} [0x{3:X8} 0x{4:X8} 0x{5:X8}]",
                Modes, Type, Levels, Raw1, Raw2, Raw3);
        }
    }

    public static class KbdBacklight
    {
        const ushort Class = 4, Select = 11;

        /// <summary>Backlight capabilities, or null if the firmware doesn't support this interface.</summary>
        public static KbdInfo GetInfo()
        {
            uint[] o = DellSmbios.Call(Class, Select, 0, 0, 0, 0);
            if (o[0] != DellSmbios.StatusOk) return null;
            var info = new KbdInfo
            {
                Modes = o[1] & 0xFFFF,
                Type = (int)((o[1] >> 24) & 0xFF),
                Levels = (int)((o[2] >> 16) & 0xFF),
                Raw1 = o[1], Raw2 = o[2], Raw3 = o[3],
            };
            if (info.Modes == 0 && info.Levels == 0) return null;
            return info;
        }

        public static KbdState GetState()
        {
            uint[] o = DellSmbios.Call(Class, Select, 1, 0, 0, 0);
            if (o[0] != DellSmbios.StatusOk) return null;
            return new KbdState { Word1 = o[1], Word2 = o[2] };
        }

        public static bool SetState(KbdState s)
        {
            uint[] o = DellSmbios.Call(Class, Select, 2, s.Word1, s.Word2 & ~0x0000FF00u, 0);
            return o[0] == DellSmbios.StatusOk;
        }

        public static bool IsOff(KbdInfo info, KbdState s)
        {
            return info.Levels > 0 ? s.Level == 0 : s.ModeBit == 0;
        }

        // ---- auto-off timeout (state word 1 = battery, word 2 = AC; bits 24-29 value, 30-31 unit) ----
        //      units: 0 seconds, 1 minutes, 2 hours, 3 days; value 0 = never turn off.
        //      Info word 2 bits 8-15 = supported units; info word 3 = max per unit (one byte each).
        //      Separate AC timeouts exist only with token 0x0451 (KBD_LED_AC_TOKEN), as in dell-laptop.c.
        public const ushort AcTimeoutToken = 0x0451;

        static readonly string[] UnitNames = { "s", "m", "h", "d" };

        public static string TimeoutText(uint word)
        {
            int value = (int)((word >> 24) & 0x3F), unit = (int)((word >> 30) & 0x3);
            return value == 0 ? "never" : value + UnitNames[unit];
        }

        /// <summary>"30s", "5m", "1h", "never" -> value/unit; false if malformed or not allowed by the firmware.</summary>
        public static bool ParseTimeout(KbdInfo info, string text, out int value, out int unit, out string error)
        {
            value = 0; unit = 0; error = null;
            text = (text ?? "").Trim().ToLowerInvariant();
            if (text == "never" || text == "0" || text == "off") return true;
            if (text.Length < 2) { error = "use e.g. 30s, 5m, 1h or never"; return false; }
            unit = Array.IndexOf(UnitNames, text.Substring(text.Length - 1));
            if (unit < 0 || !int.TryParse(text.Substring(0, text.Length - 1), out value) || value < 1 || value > 63)
            {
                error = "use e.g. 30s, 5m, 1h or never";
                return false;
            }
            uint units = (info.Raw2 >> 8) & 0xFF;
            int max = (int)((info.Raw3 >> (8 * unit)) & 0xFF);
            if ((units & (1u << unit)) == 0 || max == 0) { error = "this keyboard doesn't support that unit"; return false; }
            if (value > max) { error = "at most " + max + UnitNames[unit] + " here"; return false; }
            return true;
        }

        public static bool HasAcTimeout { get { return SmbiosTokens.Has(AcTimeoutToken); } }

        public static KbdState WithTimeout(KbdState s, bool ac, int value, int unit)
        {
            var t = new KbdState { Word1 = s.Word1, Word2 = s.Word2 };
            uint bits = ((uint)(value & 0x3F) << 24) | ((uint)(unit & 0x3) << 30);
            if (ac) t.Word2 = (t.Word2 & 0x00FFFFFFu) | bits;
            else t.Word1 = (t.Word1 & 0x00FFFFFFu) | bits;
            return t;
        }

        /// <summary>The given state with the backlight off; everything else (timeouts, triggers) kept.</summary>
        public static KbdState OffState(KbdInfo info, KbdState s)
        {
            var off = new KbdState { Word1 = s.Word1, Word2 = s.Word2 };
            if (info.Levels > 0) off.Word2 &= ~0x00FF0000u;
            else off.Word1 = (off.Word1 & 0xFFFF0000u) | 1u;
            return off;
        }

        /// <summary>The given state with the backlight at a level (level-based keyboards) or plain "on".</summary>
        public static KbdState LevelState(KbdInfo info, KbdState s, int level)
        {
            var on = new KbdState { Word1 = s.Word1, Word2 = s.Word2 };
            if (info.Levels > 0)
            {
                if (level < 0) level = 0;
                if (level > info.Levels) level = info.Levels;
                on.Word2 = (on.Word2 & ~0x00FF0000u) | ((uint)level << 16);
            }
            else
            {
                on.Word1 = (on.Word1 & 0xFFFF0000u) | (level == 0 ? 1u : 2u); // bit 0 off, bit 1 on
            }
            return on;
        }
    }
}
