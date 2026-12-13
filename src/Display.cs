// Refresh rate of a display via EnumDisplaySettings / ChangeDisplaySettingsEx.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace AwLite
{
    public static class Display
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public int dmFields;
            public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
            public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2;
            public int dmPanningWidth, dmPanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool EnumDisplaySettings(string device, int mode, ref DEVMODE devMode);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int ChangeDisplaySettingsEx(string device, ref DEVMODE devMode, IntPtr hwnd, uint flags, IntPtr lParam);

        const int ENUM_CURRENT_SETTINGS = -1;
        const int DM_DISPLAYFREQUENCY = 0x400000;

        static DEVMODE New()
        {
            var dm = new DEVMODE();
            dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            return dm;
        }

        public static int Current(string device)
        {
            DEVMODE dm = New();
            return EnumDisplaySettings(device, ENUM_CURRENT_SETTINGS, ref dm) ? dm.dmDisplayFrequency : -1;
        }

        /// <summary>Refresh rates available at the current resolution and colour depth, ascending.</summary>
        public static List<int> Rates(string device)
        {
            var rates = new List<int>();
            DEVMODE cur = New();
            if (!EnumDisplaySettings(device, ENUM_CURRENT_SETTINGS, ref cur)) return rates;
            for (int i = 0; ; i++)
            {
                DEVMODE dm = New();
                if (!EnumDisplaySettings(device, i, ref dm)) break;
                if (dm.dmPelsWidth == cur.dmPelsWidth && dm.dmPelsHeight == cur.dmPelsHeight
                    && dm.dmBitsPerPel == cur.dmBitsPerPel && dm.dmDisplayFrequency > 1
                    && !rates.Contains(dm.dmDisplayFrequency))
                    rates.Add(dm.dmDisplayFrequency);
            }
            rates.Sort();
            return rates;
        }

        public static bool Set(string device, int hz)
        {
            DEVMODE dm = New();
            if (!EnumDisplaySettings(device, ENUM_CURRENT_SETTINGS, ref dm)) return false;
            dm.dmDisplayFrequency = hz;
            dm.dmFields = DM_DISPLAYFREQUENCY;
            // Flags = 0: dynamic change only, so a crash or reboot on battery never persists a lowered rate.
            return ChangeDisplaySettingsEx(device, ref dm, IntPtr.Zero, 0, IntPtr.Zero) == 0;
        }
    }
}
