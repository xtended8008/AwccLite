using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;

namespace AwLite
{
    // Mode ids from AWCC's OCControl.Contracts.Thermal.ThermalModes enum.
    // A machine normally exposes either the classic (150-153) or the USTT (160-165) set.
    public static class Modes
    {
        public const int First = 150, Last = 199, GMode = 171;

        static readonly Dictionary<int, string> Names = new Dictionary<int, string>
        {
            { 150, "Quiet" }, { 151, "Balanced" }, { 152, "Performance" }, { 153, "Full Speed" },
            { 160, "Balanced" }, { 161, "Performance" }, { 162, "Cool" }, { 163, "Quiet" },
            { 164, "Full Speed" }, { 165, "Battery Saver" }, { 171, "G-Mode" },
        };

        /// <summary>Modes Stealth uses, in AWCC's order of preference (ActivateStealthMode).</summary>
        public static readonly int[] StealthCandidates = { 163, 150 };

        public static bool IsModeId(int id) { return id >= First && id <= Last; }

        public static string Name(int id)
        {
            string n;
            return Names.TryGetValue(id, out n) ? n : string.Format("Mode 0x{0:X2}", id);
        }

        public static string Short(int id)
        {
            switch (id)
            {
                case 150: case 163: return "Q";
                case 151: case 160: return "B";
                case 152: case 161: return "P";
                case 153: case 164: return "F";
                case 162: return "C";
                case 165: return "S";
                case 171: return "G";
                default: return "?";
            }
        }

        public static Color Color(int id)
        {
            switch (id)
            {
                case 150: case 163: return System.Drawing.Color.FromArgb(70, 130, 220);
                case 151: case 160: return System.Drawing.Color.FromArgb(40, 160, 90);
                case 152: case 161: return System.Drawing.Color.FromArgb(230, 130, 20);
                case 153: case 164: return System.Drawing.Color.FromArgb(210, 50, 50);
                case 162: return System.Drawing.Color.FromArgb(20, 160, 180);
                case 165: return System.Drawing.Color.FromArgb(120, 150, 40);
                case 171: return System.Drawing.Color.FromArgb(170, 50, 200);
                default: return System.Drawing.Color.Gray;
            }
        }

        static string Normalize(string s)
        {
            var chars = new List<char>();
            foreach (char c in s.ToLowerInvariant())
                if (char.IsLetterOrDigit(c)) chars.Add(c);
            return new string(chars.ToArray());
        }

        /// <summary>Parse a mode name ("performance", "g-mode") or id ("152", "0x98"). -1 if unknown.</summary>
        public static int Parse(string text, IList<int> available)
        {
            if (string.IsNullOrEmpty(text)) return -1;
            text = text.Trim();
            int id;
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id))
                return IsModeId(id) ? id : -1;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
                return IsModeId(id) ? id : -1;

            string wanted = Normalize(text);
            if (wanted == "g" || wanted == "gmode") return GMode;
            int fallback = -1;
            foreach (var kv in Names)
            {
                if (Normalize(kv.Value) != wanted) continue;
                if (available != null && available.Contains(kv.Key)) return kv.Key;
                if (fallback < 0) fallback = kv.Key;
            }
            return fallback;
        }
    }
}
