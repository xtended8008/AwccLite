using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AwLite
{
    public enum PowerKind { Unknown, Battery, LimitedAc, FullAc }

    public static class PowerSource
    {
        [StructLayout(LayoutKind.Sequential)]
        struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
            public int BatteryLifeTime, BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        /// <summary>true = on AC, false = on battery, null = unknown.</summary>
        public static bool? OnAc()
        {
            SYSTEM_POWER_STATUS s;
            if (!GetSystemPowerStatus(out s)) return null;
            if (s.ACLineStatus == 1) return true;
            if (s.ACLineStatus == 0) return false;
            return null;
        }

        /// <summary>
        /// Battery / limited charger (below fullWatts, e.g. 100 W USB-C) / full charger.
        /// If the firmware doesn't report the charger's power, any charger counts as full.
        /// </summary>
        public static string LastRaw = "";

        public static PowerKind Detect(int fullWatts, out int watts)
        {
            watts = -1;
            LastRaw = "";
            bool? ac = OnAc();
            if (ac == false) return PowerKind.Battery;
            if (ac == null) return PowerKind.Unknown;
            try
            {
                int count, status;
                string raw;
                watts = Awcc.AdapterWatts(out count, out status, out raw);
                LastRaw = raw;
            }
            catch (AwccException ex) { LastRaw = "PowerInformation error: " + ex.Message; }
            if (watts > 0 && watts < fullWatts) return PowerKind.LimitedAc;
            return PowerKind.FullAc;
        }

        public static string Describe(PowerKind kind, int watts)
        {
            string w = watts > 0 ? " " + watts + " W" : "";
            switch (kind)
            {
                case PowerKind.Battery: return "Battery";
                case PowerKind.LimitedAc: return "Charger" + w + " (limited)";
                case PowerKind.FullAc: return "Charger" + w;
                default: return "Unknown";
            }
        }
    }

    /// <summary>
    /// Auto-discovers installed game library folders (Steam, XboxGames, Epic, GOG, Battle.net,
    /// Ubisoft, EA, Riot) plus any user-configured GameFolders, so AwLite can identify games by
    /// executable path like AWCC's GameLibrary instead of guessing from fullscreen windows.
    /// </summary>
    public static class GameLibrary
    {
        static readonly Regex VdfPathRx = new Regex(
            "\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex EpicInstallRx = new Regex(
            "\"InstallLocation\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex DrivePathRx = new Regex(
            "[A-Za-z]:[/\\\\][^\\x00-\\x1F\"<>|*\\?\\r\\n]{2,}", RegexOptions.Compiled);

        public static List<string> DiscoverFolders(bool autoScan, string extraFolders)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();

            if (autoScan)
            {
                ScanSteam(seen, list);
                ScanXbox(seen, list);
                ScanEpic(seen, list);
                ScanGog(seen, list);
                ScanBattleNet(seen, list);
                ScanUbisoft(seen, list);
                ScanEa(seen, list);
                ScanRiot(seen, list);
            }

            if (!string.IsNullOrEmpty(extraFolders))
            {
                foreach (string part in extraFolders.Split(new char[] { ',', ';' }))
                {
                    string norm = NormalizeFolder(part);
                    if (norm != null && seen.Add(norm)) list.Add(norm);
                }
            }

            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        static string NormalizeFolder(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string p = path.Trim().Trim('"').Replace('/', '\\');
            while (p.Contains("\\\\") && !p.StartsWith("\\\\")) p = p.Replace("\\\\", "\\");
            p = p.TrimEnd('\\');
            if (p.Length < 3) return null;
            return p + "\\";
        }

        static void AddIfExists(string path, HashSet<string> seen, List<string> list)
        {
            string norm = NormalizeFolder(path);
            if (norm == null || seen.Contains(norm)) return;
            try
            {
                if (Directory.Exists(norm))
                {
                    seen.Add(norm);
                    list.Add(norm);
                }
            }
            catch { }
        }

        static string ReadRegString(RegistryKey root, string subKey, string valueName)
        {
            try
            {
                using (RegistryKey k = root.OpenSubKey(subKey))
                {
                    object v = k == null ? null : k.GetValue(valueName);
                    return v as string;
                }
            }
            catch { return null; }
        }

        static void ScanSteam(HashSet<string> seen, List<string> list)
        {
            var roots = new List<string>();
            string[] candidates =
            {
                ReadRegString(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
                ReadRegString(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                ReadRegString(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath"),
                @"C:\Program Files (x86)\Steam",
            };
            foreach (string c in candidates)
            {
                string norm = NormalizeFolder(c);
                if (norm != null && !roots.Contains(norm) && Directory.Exists(norm)) roots.Add(norm);
            }

            foreach (string steamRoot in roots)
            {
                AddIfExists(Path.Combine(steamRoot, @"steamapps\common"), seen, list);
                string vdf = Path.Combine(steamRoot, @"steamapps\libraryfolders.vdf");
                try
                {
                    if (!File.Exists(vdf)) continue;
                    string text = File.ReadAllText(vdf);
                    foreach (Match m in VdfPathRx.Matches(text))
                    {
                        string lib = m.Groups[1].Value.Replace("\\\\", "\\");
                        AddIfExists(Path.Combine(lib, @"steamapps\common"), seen, list);
                    }
                }
                catch { }
            }
        }

        static void ScanXbox(HashSet<string> seen, List<string> list)
        {
            try
            {
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                    AddIfExists(Path.Combine(d.RootDirectory.FullName, "XboxGames"), seen, list);
                }
            }
            catch { }
            AddIfExists(@"C:\Program Files\ModifiableWindowsApps", seen, list);
        }

        static void ScanEpic(HashSet<string> seen, List<string> list)
        {
            string dir = @"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests";
            try
            {
                if (!Directory.Exists(dir)) return;
                foreach (string file in Directory.GetFiles(dir, "*.item"))
                {
                    try
                    {
                        string text = File.ReadAllText(file);
                        Match m = EpicInstallRx.Match(text);
                        if (!m.Success) continue;
                        string loc = m.Groups[1].Value.Replace("\\\\", "\\").Replace("\\/", "\\");
                        AddIfExists(loc, seen, list);
                    }
                    catch { }
                }
            }
            catch { }
        }

        static void ScanGog(HashSet<string> seen, List<string> list)
        {
            string[] keys = { @"SOFTWARE\WOW6432Node\GOG.com\Games", @"SOFTWARE\GOG.com\Games" };
            foreach (string keyPath in keys)
            {
                try
                {
                    using (RegistryKey root = Registry.LocalMachine.OpenSubKey(keyPath))
                    {
                        if (root == null) continue;
                        foreach (string sub in root.GetSubKeyNames())
                        {
                            string loc = ReadRegString(root, sub, "path") ?? ReadRegString(root, sub, "PATH");
                            AddIfExists(loc, seen, list);
                        }
                    }
                }
                catch { }
            }
        }

        static void ScanBattleNet(HashSet<string> seen, List<string> list)
        {
            string[] uninstallKeys =
            {
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            };
            foreach (string keyPath in uninstallKeys)
            {
                try
                {
                    using (RegistryKey root = Registry.LocalMachine.OpenSubKey(keyPath))
                    {
                        if (root == null) continue;
                        foreach (string sub in root.GetSubKeyNames())
                        {
                            string pub = ReadRegString(root, sub, "Publisher") ?? "";
                            if (pub.IndexOf("Blizzard", StringComparison.OrdinalIgnoreCase) < 0) continue;
                            string name = ReadRegString(root, sub, "DisplayName") ?? "";
                            if (string.Equals(name, "Battle.net", StringComparison.OrdinalIgnoreCase)) continue;
                            AddIfExists(ReadRegString(root, sub, "InstallLocation"), seen, list);
                        }
                    }
                }
                catch { }
            }

            string db = @"C:\ProgramData\Battle.net\Agent\product.db";
            try
            {
                if (!File.Exists(db)) return;
                string raw = Encoding.ASCII.GetString(File.ReadAllBytes(db));
                foreach (Match m in DrivePathRx.Matches(raw))
                {
                    string p = m.Value.Replace('/', '\\').TrimEnd('\\');
                    if (p.IndexOf(@"\ProgramData\Battle.net", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (p.EndsWith(@"\Battle.net", StringComparison.OrdinalIgnoreCase)) continue;
                    AddIfExists(p, seen, list);
                }
            }
            catch { }
        }

        static void ScanUbisoft(HashSet<string> seen, List<string> list)
        {
            string[] keys = { @"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs", @"SOFTWARE\Ubisoft\Launcher\Installs" };
            foreach (string keyPath in keys)
            {
                try
                {
                    using (RegistryKey root = Registry.LocalMachine.OpenSubKey(keyPath))
                    {
                        if (root == null) continue;
                        foreach (string sub in root.GetSubKeyNames())
                            AddIfExists(ReadRegString(root, sub, "InstallDir"), seen, list);
                    }
                }
                catch { }
            }
        }

        static void ScanEa(HashSet<string> seen, List<string> list)
        {
            string[] keys = { @"SOFTWARE\WOW6432Node\EA Games", @"SOFTWARE\EA Games" };
            foreach (string keyPath in keys)
            {
                try
                {
                    using (RegistryKey root = Registry.LocalMachine.OpenSubKey(keyPath))
                    {
                        if (root == null) continue;
                        foreach (string sub in root.GetSubKeyNames())
                            AddIfExists(ReadRegString(root, sub, "Install Dir"), seen, list);
                    }
                }
                catch { }
            }
            AddIfExists(@"C:\Program Files\EA Games", seen, list);
        }

        static void ScanRiot(HashSet<string> seen, List<string> list)
        {
            string root = @"C:\Riot Games";
            try
            {
                if (!Directory.Exists(root)) return;
                foreach (string dir in Directory.GetDirectories(root))
                {
                    string name = Path.GetFileName(dir);
                    if (string.Equals(name, "Riot Client", StringComparison.OrdinalIgnoreCase)) continue;
                    AddIfExists(dir, seen, list);
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// "Is a game running?": a listed process is running, a running process lives inside a
    /// discovered/configured game library folder (like AWCC), or optionally a non-system fullscreen app.
    /// </summary>
    public static class GameDetector
    {
        [DllImport("shell32.dll")]
        static extern int SHQueryUserNotificationState(out int state);
        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageName(IntPtr hProcess, uint flags, StringBuilder exeName, ref uint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr handle);

        const int QUNS_BUSY = 2, QUNS_RUNNING_D3D_FULL_SCREEN = 3;
        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        static readonly string WindowsDir = NormalizePrefix(Environment.GetFolderPath(Environment.SpecialFolder.Windows));

        static readonly HashSet<string> NotGames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer", "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc",
            "vlc", "mpc-hc64", "mpc-be64", "mpv", "potplayermini64", "wmplayer", "Video.UI",
            "Microsoft.Media.Player", "POWERPNT", "Teams", "ms-teams", "zoom", "ApplicationFrameHost",
            "WindowsTerminal", "devenv", "Code",
            "LockApp", "LogonUI", "mstsc", "ShellExperienceHost", "StartMenuExperienceHost",
            "SearchHost", "ScreenClippingHost", "SnippingTool", "ScreenSketch",
            "live", "steamwebhelper", "Battle.net", "EpicGamesLauncher", "EADesktop", "upc", "GalaxyClient",
        };

        // Helper/launcher/crash executables that live inside game folders (same idea as AWCC's launcher.exe check).
        static readonly string[] HelperSubstrings =
        {
            "launcher", "crashreport", "crashhandler", "unins", "redist", "dxsetup",
            "updater", "cefsubprocess", "webhelper", "easyanticheat", "battleye", "beservice",
            "setup", "installer", "cleanup",
        };

        static string NormalizePrefix(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return "";
            return dir.TrimEnd('\\') + "\\";
        }

        static bool IsGameHelper(string processName)
        {
            string lower = processName.ToLowerInvariant();
            for (int i = 0; i < HelperSubstrings.Length; i++)
                if (lower.IndexOf(HelperSubstrings[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        public static string GetProcessPath(uint pid)
        {
            if (pid <= 4) return null;
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(512);
                uint size = (uint)sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
            }
            finally { CloseHandle(h); }
        }

        static bool IsUnderFolder(string exePath, IList<string> folders)
        {
            if (string.IsNullOrEmpty(exePath) || folders == null || folders.Count == 0) return false;
            for (int i = 0; i < folders.Count; i++)
                if (exePath.StartsWith(folders[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Name of the game process if one is detected, else null.</summary>
        public static string Detect(ICollection<string> listed, IList<string> folders, bool fullscreen, ICollection<string> ignored)
        {
            bool scanFolders = folders != null && folders.Count > 0;
            if (listed.Count > 0 || scanFolders)
            {
                string matched = null;
                Process[] procs = Process.GetProcesses();
                for (int i = 0; i < procs.Length; i++)
                {
                    using (Process p = procs[i])
                    {
                        if (matched != null) continue;
                        try
                        {
                            string name = p.ProcessName;
                            if (listed.Contains(name)) { matched = name; continue; }
                            if (!scanFolders || p.SessionId == 0) continue;
                            if (NotGames.Contains(name) || ignored.Contains(name) || IsGameHelper(name)) continue;
                            string path = GetProcessPath((uint)p.Id);
                            if (IsUnderFolder(path, folders)) matched = name;
                        }
                        catch { }
                    }
                }
                if (matched != null) return matched;
            }
            if (!fullscreen) return null;

            int state;
            if (SHQueryUserNotificationState(out state) != 0) return null;
            if (state != QUNS_BUSY && state != QUNS_RUNNING_D3D_FULL_SCREEN) return null;

            uint pid;
            GetWindowThreadProcessId(GetForegroundWindow(), out pid);
            if (pid == 0) return null;
            try
            {
                string path = GetProcessPath(pid);
                if (!string.IsNullOrEmpty(path) && WindowsDir.Length > 1
                    && path.StartsWith(WindowsDir, StringComparison.OrdinalIgnoreCase))
                    return null; // never treat Windows system apps/overlays as games
                using (Process p = Process.GetProcessById((int)pid))
                {
                    string name = p.ProcessName;
                    if (NotGames.Contains(name) || ignored.Contains(name)) return null;
                    return name;
                }
            }
            catch { return null; }
        }

        /// <summary>"a.exe, b" -> {"a", "b"} (process names without .exe).</summary>
        public static HashSet<string> ParseList(string text)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in text.Split(','))
            {
                string t = part.Trim();
                if (t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 4);
                if (t.Length > 0) set.Add(t);
            }
            return set;
        }
    }
}

namespace AwLite
{
    /// <summary>Battery drain while plugged in, from root\WMI BatteryStatus (admin).</summary>
    public static class BatteryDrain
    {
        /// <summary>Discharge rate in mW (&gt; 0 = draining), 0 if not draining, -1 if unknown.</summary>
        public static int DischargeMilliwatts()
        {
            try
            {
                using (var s = new System.Management.ManagementObjectSearcher(@"root\WMI",
                    "SELECT Discharging, DischargeRate FROM BatteryStatus"))
                using (System.Management.ManagementObjectCollection results = s.Get())
                {
                    foreach (System.Management.ManagementObject o in results)
                    {
                        using (o)
                        {
                            bool discharging = o["Discharging"] != null && (bool)o["Discharging"];
                            uint rawRate = o["DischargeRate"] == null ? 0u : Convert.ToUInt32(o["DischargeRate"]);
                            if (!discharging) return 0;
                            // ACPI reports 0xFFFFFFFF for an unknown discharge rate.
                            if (rawRate == 0xFFFFFFFFu || rawRate == 0u) return 1;
                            return rawRate > (uint)int.MaxValue ? int.MaxValue : (int)rawRate;
                        }
                    }
                }
            }
            catch { }
            return -1;
        }
    }

    /// <summary>
    /// CPU turbo boost on AC via the active power plan (Processor performance boost mode,
    /// PERFBOOSTMODE: 0 = off, 1 = on, 2 = aggressive...). The original value is kept in AwLite.boost
    /// so it's restored even after a crash.
    /// </summary>
    public static class CpuBoost
    {
        [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
        [DllImport("powrprof.dll")] static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
        [DllImport("powrprof.dll")] static extern uint PowerWriteACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);
        [DllImport("powrprof.dll")] static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr mem);

        static Guid SubProcessor = new Guid("54533251-82be-4824-96c1-47b60b740d00");
        static Guid BoostMode = new Guid("be337238-0d82-4146-a960-4f3749d470c7");
        static readonly string SavedPath = System.IO.Path.Combine(Config.Dir, "AwLite.boost");

        static bool Active(out Guid scheme)
        {
            scheme = Guid.Empty;
            IntPtr p;
            if (PowerGetActiveScheme(IntPtr.Zero, out p) != 0) return false;
            scheme = (Guid)Marshal.PtrToStructure(p, typeof(Guid));
            LocalFree(p);
            return true;
        }

        public static int Read()
        {
            Guid scheme;
            return Active(out scheme) ? Read(scheme) : -1;
        }

        static int Read(Guid scheme)
        {
            uint v;
            if (PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref BoostMode, out v) != 0) return -1;
            return (int)v;
        }

        static bool Write(Guid scheme, uint value)
        {
            if (PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref BoostMode, value) != 0) return false;
            Guid active;
            if (Active(out active) && active == scheme)
                return PowerSetActiveScheme(IntPtr.Zero, ref scheme) == 0;
            return true;
        }

        public static bool IsLimited { get { return System.IO.File.Exists(SavedPath); } }

        /// <summary>Turn boost off on AC, remembering the scheme and current value.</summary>
        public static bool Limit()
        {
            if (IsLimited) return true;
            Guid scheme;
            if (!Active(out scheme)) return false;
            int current = Read(scheme);
            if (current < 0) return false;
            if (current == 0) return true; // already off; nothing to restore
            try { System.IO.File.WriteAllText(SavedPath, scheme.ToString("D") + "|" + current); } catch { return false; }
            if (!Write(scheme, 0))
            {
                try { System.IO.File.Delete(SavedPath); } catch { }
                return false;
            }
            return true;
        }

        public static bool Restore()
        {
            if (!IsLimited) return true;
            bool ok = false;
            try
            {
                string text = System.IO.File.ReadAllText(SavedPath).Trim();
                Guid scheme;
                int value;
                int sep = text.IndexOf('|');
                if (sep > 0)
                {
                    if (Guid.TryParse(text.Substring(0, sep), out scheme)
                        && int.TryParse(text.Substring(sep + 1), out value) && value >= 0)
                        ok = Write(scheme, (uint)value);
                }
                else if (int.TryParse(text, out value) && value >= 0 && Active(out scheme))
                {
                    ok = Write(scheme, (uint)value);
                }
            }
            catch { ok = false; }
            try { System.IO.File.Delete(SavedPath); } catch { }
            return ok;
        }
    }
}
