using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AwLite
{
    public class Config
    {
        public static readonly string Dir = AppDomain.CurrentDomain.BaseDirectory;
        public static readonly string FilePath = Path.Combine(Dir, "AwLite.ini");
        static readonly string StatePath = Path.Combine(Dir, "AwLite.state");

        const string DefaultText =
@"# AwLite settings. Use ""Reload config"" in the tray menu after editing.

# Global hotkey that cycles through CycleModes, e.g. Ctrl+Alt+F12. Empty = off.
CycleHotkey=Ctrl+Alt+F12

# React to the laptop's Stealth key (toggles Stealth: quiet mode on, previous mode back off).
StealthKey=true

# Also turn the keyboard backlight off during Stealth (restored afterwards), like AWCC.
# Uses the Dell SMBIOS keyboard-backlight call; ignored if the firmware doesn't support it.
LightsOffInStealth=true

# React to the laptop's Performance key (VK F17, AWCC's ""High Performance"" key): toggles
# G-Mode if the machine has it, otherwise Performance; pressing it again goes back.
PerformanceKey=true

# Extra global hotkey for Stealth, e.g. Ctrl+Alt+S. Empty = off.
StealthHotkey=

# Global hotkey that toggles G-Mode on/off (only if your machine has G-Mode). Empty = off.
GModeHotkey=

# Modes to cycle through: names or ids, comma-separated.
# Empty = every supported mode except G-Mode.
CycleModes=

# Show G-Mode in the menu: auto (only if the firmware lists it), true, false.
# Some machines (e.g. Alienware 15 DA15260) support G-Mode without listing it.
ShowGMode=auto

# Hex prefix of the BIOSEvent payload sent when the G-key is pressed.
# Find it with:  awctl watch   (press the key, copy the bytes that appear)
# Empty = AwLite doesn't act on the G-key itself; it only refreshes the shown mode.
GKeyEvent=

# ---- Automatic switching (tray menu: ""Automatic switching"") ----
AutoSwitch=true

# Seconds the power source must stay unchanged before AwLite acts on a plug/unplug. USB-C chargers
# often connect and disconnect a few times while negotiating; this rides through that.
PowerSettleSeconds=15

# Mode per power source. Empty = don't switch for that source.
#   BatteryMode: unplugged.
#   UsbCMode:    a charger weaker than FullPowerWatts (e.g. 100 W USB-C).
#   AcMode:      a full-power charger (e.g. the 180 W barrel charger).
BatteryMode=quiet
UsbCMode=balanced
AcMode=balanced
FullPowerWatts=150

# Mode while a game is running, per power source. Empty = keep the power-source mode.
GameModeAc=performance
GameModeUsbC=balanced
GameModeBattery=

# Drain guard: on a limited charger, if the battery keeps draining for DrainSeconds while
# plugged in, drop to DrainMode and (DrainBoostOff) switch off CPU turbo boost. Both are undone
# when you change charger, unplug, or the game ends.
DrainGuard=true
DrainMode=quiet
DrainBoostOff=true
DrainSeconds=60
# DrainSeconds counts total draining time within the last DrainWindowSeconds, so bursty drains
# (a game peaking above the charger for 30 s at a time) add up.
DrainWindowSeconds=300
# Drain below this (mW) is ignored. If the firmware doesn't report the charger's watts (as on the
# Alienware 15 DA15260), a charger that drains like this is treated as limited (UsbC* modes) until unplugged.
DrainMinMilliwatts=3000

# Game detection: AutoScanGames discovers installed Steam, XboxGames, Epic, GOG, Battle.net,
# Ubisoft, EA and Riot game folders and matches running games by exe path (like AWCC).
# GameFolders adds extra folders (comma-separated, e.g. D:\Games).
# DetectFullscreenGames is an optional fallback that also treats any non-Windows fullscreen app as a game.
AutoScanGames=true
GameFolders=
DetectFullscreenGames=false
GameProcesses=
# Processes never treated as games, e.g. obs64, Photoshop
IgnoreProcesses=

# Re-apply the current mode after waking from sleep.
ReapplyOnResume=true

# Apply the last-used mode when AwLite starts.
ApplyLastModeOnStart=true

# Show a notification when the mode changes.
Notify=true

# Show temperatures and fan speeds in the tray tooltip (refreshed every few seconds).
SensorsInTooltip=true

# ---- Optional extras (all off by default) ----

# Keyboard light auto-off after the last keypress: e.g. 30s, 5m, never. Empty = leave as is.
# KeyboardTimeoutAc only works if the firmware keeps a separate AC timeout.
KeyboardTimeout=
KeyboardTimeoutAc=

# Screen refresh rate on battery: a number (e.g. 60) or ""lowest"". Empty = off.
# The previous rate is restored when you plug in.
BatteryRefreshRate=
";

        readonly Dictionary<string, string> _values =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static Config Load()
        {
            var cfg = new Config();
            if (!File.Exists(FilePath))
            {
                try { File.WriteAllText(FilePath, DefaultText, Encoding.UTF8); } catch { }
            }
            string[] lines;
            try { lines = File.ReadAllLines(FilePath); }
            catch { lines = DefaultText.Split('\n'); }

            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                cfg._values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            return cfg;
        }

        public string Get(string key, string fallback)
        {
            string v;
            return _values.TryGetValue(key, out v) ? v : fallback;
        }

        public bool GetBool(string key, bool fallback)
        {
            string v = Get(key, null);
            if (string.IsNullOrEmpty(v)) return fallback;
            v = v.ToLowerInvariant();
            return v == "true" || v == "1" || v == "yes" || v == "on";
        }

        /// <summary>Change one "key=value" line in the ini file (appended if missing).</summary>
        public void Set(string key, string value)
        {
            _values[key] = value;
            try
            {
                var lines = new List<string>(File.Exists(FilePath) ? File.ReadAllLines(FilePath) : new string[0]);
                bool found = false;
                for (int i = 0; i < lines.Count; i++)
                {
                    string t = lines[i].Trim();
                    int eq = t.IndexOf('=');
                    if (t.Length == 0 || t[0] == '#' || t[0] == ';' || eq <= 0) continue;
                    if (!string.Equals(t.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase)) continue;
                    lines[i] = key + "=" + value;
                    found = true;
                    break;
                }
                if (!found) lines.Add(key + "=" + value);
                File.WriteAllLines(FilePath, lines.ToArray(), Encoding.UTF8);
            }
            catch (Exception ex) { Log.Write("Couldn't save " + key + ": " + ex.Message); }
        }

        public int GetInt(string key, int fallback)
        {
            int v;
            return int.TryParse(Get(key, ""), out v) ? v : fallback;
        }

        /// <summary>State file: "lastMode stealth(0/1) modeBeforeStealth".</summary>
        public static void LoadState(out int lastMode, out bool stealth, out int beforeStealth)
        {
            lastMode = -1; stealth = false; beforeStealth = -1;
            try
            {
                if (!File.Exists(StatePath)) return;
                string[] parts = File.ReadAllText(StatePath).Trim().Split(' ');
                int v;
                if (parts.Length > 0 && int.TryParse(parts[0], out v) && Modes.IsModeId(v)) lastMode = v;
                if (parts.Length > 1) stealth = parts[1] == "1";
                if (parts.Length > 2 && int.TryParse(parts[2], out v) && Modes.IsModeId(v)) beforeStealth = v;
            }
            catch { }
        }

        public static void SaveState(int lastMode, bool stealth, int beforeStealth)
        {
            try { File.WriteAllText(StatePath, lastMode + " " + (stealth ? "1" : "0") + " " + beforeStealth); }
            catch { }
        }
    }

    /// <summary>Keyboard backlight state saved while Stealth has the lights off ("word1 word2" in hex).</summary>
    public static class KbdSaved
    {
        static readonly string PathName = Path.Combine(Config.Dir, "AwLite.kbd");

        public static KbdState Load()
        {
            try
            {
                if (!File.Exists(PathName)) return null;
                string[] p = File.ReadAllText(PathName).Trim().Split(' ');
                if (p.Length < 2) return null;
                return new KbdState
                {
                    Word1 = Convert.ToUInt32(p[0], 16),
                    Word2 = Convert.ToUInt32(p[1], 16),
                };
            }
            catch { return null; }
        }

        public static void Save(KbdState s)
        {
            try
            {
                if (s == null) { if (File.Exists(PathName)) File.Delete(PathName); }
                else File.WriteAllText(PathName, s.Word1.ToString("X8") + " " + s.Word2.ToString("X8"));
            }
            catch { }
        }
    }

    public static class Log
    {
        public static readonly string FilePath = Path.Combine(Config.Dir, "AwLite.log");
        static readonly object Lock = new object();

        public static void Write(string message)
        {
            lock (Lock)
            {
                try
                {
                    var info = new FileInfo(FilePath);
                    if (info.Exists && info.Length > 1024 * 1024)
                    {
                        string old = FilePath + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(FilePath, old);
                    }
                    File.AppendAllText(FilePath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + Environment.NewLine);
                }
                catch { }
            }
        }
    }
}
