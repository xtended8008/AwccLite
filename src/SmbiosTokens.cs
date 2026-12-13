// Dell SMBIOS tokens: BIOS settings addressed through the SMBIOS calling interface (DellSmbios).
//
// The token table is SMBIOS structure type 0xDA (Dell calling interface), read from the raw
// SMBIOS data (GetSystemFirmwareTable 'RSMB'):
//   header (type, length, handle: 4 bytes), u16 cmdIOAddress, u8 cmdIOCode, u32 supportedCmds,
//   then { u16 id, u16 location, u16 value } entries from offset 11, ended by id 0xFFFF.
// Read a token:  class 0 (CLASS_TOKEN_READ),  select 0 (std), input[0] = location -> output[1]
// Write a token: class 1 (CLASS_TOKEN_WRITE), select 0 (std), input[0] = location, input[1] = value
// A "mode" token is active when its read value equals its table value; activating writes that value.
// Same as Linux dell-smbios-base.c / dell-laptop.c.
//
// Battery charge-mode tokens (0x0341-0x034A in dell-laptop.c) exist on the Alienware 15 DA15260
// only as 0xFFFF placeholders, and Dell's DellBIOSProvider module hung that machine on import, so
// AwLite has no charge-limit feature.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace AwLite
{
    public struct DellToken
    {
        public ushort Id, Location, Value;
    }

    public static class SmbiosTokens
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint GetSystemFirmwareTable(uint provider, uint tableId, byte[] buffer, uint size);

        const uint RSMB = 0x52534D42;
        static Dictionary<ushort, DellToken> _tokens;

        public static Dictionary<ushort, DellToken> All
        {
            get
            {
                if (_tokens == null) _tokens = Load();
                return _tokens;
            }
        }

        static Dictionary<ushort, DellToken> Load()
        {
            var tokens = new Dictionary<ushort, DellToken>();
            uint size = GetSystemFirmwareTable(RSMB, 0, null, 0);
            if (size == 0) return tokens;
            var buf = new byte[size];
            if (GetSystemFirmwareTable(RSMB, 0, buf, size) != size || size < 8) return tokens;

            int end = Math.Min(8 + BitConverter.ToInt32(buf, 4), buf.Length);
            int pos = 8;
            while (pos + 4 <= end)
            {
                byte type = buf[pos], len = buf[pos + 1];
                if (len < 4 || pos + len > end) break;
                if (type == 0xDA && len >= 11)
                {
                    for (int t = pos + 11; t + 6 <= pos + len; t += 6)
                    {
                        ushort id = BitConverter.ToUInt16(buf, t);
                        if (id == 0xFFFF) break;
                        tokens[id] = new DellToken
                        {
                            Id = id,
                            Location = BitConverter.ToUInt16(buf, t + 2),
                            Value = BitConverter.ToUInt16(buf, t + 4),
                        };
                    }
                }
                if (type == 127) break; // end-of-table
                int s = pos + len;      // skip the string set (ends with two zero bytes)
                while (s + 1 < end && !(buf[s] == 0 && buf[s + 1] == 0)) s++;
                pos = s + 2;
            }
            return tokens;
        }

        /// <summary>
        /// True if the token exists with a real location. Many BIOSes (e.g. Alienware 15 DA15260) list
        /// tokens at location 0xFFFF, value 0: placeholders that fail every read and write.
        /// </summary>
        public static bool Has(ushort id)
        {
            DellToken t;
            return All.TryGetValue(id, out t) && t.Location != 0xFFFF;
        }

        /// <summary>The token's current value, or -1 if missing/unreadable.</summary>
        public static long Read(ushort id)
        {
            DellToken t;
            if (!All.TryGetValue(id, out t) || t.Location == 0xFFFF) return -1;
            uint[] o = DellSmbios.Call(0, 0, t.Location, 0, 0, 0);
            return o[0] == DellSmbios.StatusOk ? (long)o[1] : -1;
        }

        public static bool Write(ushort id, uint value)
        {
            DellToken t;
            if (!All.TryGetValue(id, out t) || t.Location == 0xFFFF) return false;
            uint[] o = DellSmbios.Call(1, 0, t.Location, value, 0, 0);
            return o[0] == DellSmbios.StatusOk;
        }

        public static bool IsActive(ushort id)
        {
            DellToken t;
            return All.TryGetValue(id, out t) && Read(id) == t.Value;
        }

        public static bool Activate(ushort id)
        {
            DellToken t;
            return All.TryGetValue(id, out t) && Write(id, t.Value);
        }
    }
}
