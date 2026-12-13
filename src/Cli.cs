using System;
using System.Collections.Generic;
using System.Globalization;
using System.Management;
using System.Security.Principal;
using System.Threading;

namespace AwLite
{
    static class Cli
    {
        const string Usage =
@"awctl - Alienware thermal mode control (run from an elevated terminal)

  awctl status            model, current/default mode, supported modes
  awctl set <mode>        switch mode: name (quiet, balanced, performance, g-mode...) or id
  awctl get               print the current mode (if the firmware reports it)
  awctl watch             print firmware events (BIOSEvent) as they arrive; Ctrl+C to stop
                          press the G-key while this runs to find the GKeyEvent value
  awctl sensors [-w]      fan RPM and temperatures (-w: refresh every 2 s until Ctrl+C)
  awctl kbd               keyboard backlight info/state (Dell SMBIOS class 4/11, read-only)
  awctl kbd off|on|<n>    backlight off, on (max level), or level n
  awctl kbd timeout <t> [ac]  auto-off after the last keypress: 30s, 5m, never (ac: the AC timeout)
  awctl awcc [off|on]     show / pause / resume Alienware Command Center (Dell TechHub service)
  awctl games             show auto-discovered game folders and any detected running game
  awctl token <id>...     raw read of Dell BIOS tokens (hex ids), for diagnostics
  awctl power             power source and charger rating (PowerInformation)
  awctl info <op> [arg]   raw read-only Thermal_Information call, prints argr in hex
";

        static int Main(string[] args)
        {
            if (args.Length == 0 || args[0] == "help" || args[0] == "-h" || args[0] == "--help")
            {
                Console.Write(Usage);
                return args.Length == 0 ? 2 : 0;
            }
            if (string.Equals(args[0], "games", StringComparison.OrdinalIgnoreCase))
            {
                try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }
                return Games();
            }
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            {
                Console.Error.WriteLine("awctl needs an elevated (Run as administrator) terminal: the firmware interface is admin-only.");
                return 5;
            }
            try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }
            try
            {
                switch (args[0].ToLowerInvariant())
                {
                    case "status": return Status();
                    case "list": return Status();
                    case "get": return Get();
                    case "set": return args.Length < 2 ? Fail("usage: awctl set <mode>") : Set(string.Join(" ", args, 1, args.Length - 1));
                    case "watch": return Watch();
                    case "sensors": return Sensors(args.Length > 1 && args[1] == "-w");
                    case "kbd":
                        if (args.Length > 2 && args[1].ToLowerInvariant() == "timeout")
                            return KbdTimeout(args[2], args.Length > 3 && args[3].ToLowerInvariant() == "ac");
                        return Kbd(args.Length > 1 ? args[1].ToLowerInvariant() : null);
                    case "power": return Power();
                    case "token": return Tokens(args);
                    case "awcc": return Awcc_(args.Length > 1 ? args[1].ToLowerInvariant() : null);
                    case "info": return args.Length < 2 ? Fail("usage: awctl info <op> [arg]") : RawInfo(args);
                    default: return Fail("unknown command '" + args[0] + "'\n\n" + Usage);
                }
            }
            catch (AwccException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return ex.AccessDenied ? 5 : 1;
            }
        }

        static int Fail(string message)
        {
            Console.Error.WriteLine(message);
            return 2;
        }

        static string Describe(int id)
        {
            return id > 0 ? string.Format("{0} (0x{1:X2} / {1})", Modes.Name(id), id) : "not reported";
        }

        static int Status()
        {
            Console.WriteLine("Model:          " + Awcc.Model());
            uint counts = Awcc.Info(2, 0);
            Console.WriteLine("Entry counts:   0x{0:X8}", counts);

            var ids = Awcc.ListIds();
            var hex = new List<string>();
            foreach (int id in ids) hex.Add(string.Format("0x{0:X2}", id));
            Console.WriteLine("Listed ids:     " + (hex.Count == 0 ? "none" : string.Join(" ", hex.ToArray())));

            int def = Awcc.GetDefaultMode();
            uint rawCurrent = Awcc.Info(11, 0);
            Console.WriteLine("Default mode:   " + Describe(def));
            Console.WriteLine("Current mode:   " + Describe(Awcc.GetCurrentMode()) + string.Format("   [raw 0x{0:X8}]", rawCurrent));

            Console.WriteLine("Supported modes:");
            foreach (int id in Awcc.ListModes())
                Console.WriteLine("  " + Describe(id) + (id == def ? "  default" : ""));
            return 0;
        }

        static int Get()
        {
            int id = Awcc.GetCurrentMode();
            Console.WriteLine(id > 0 ? Modes.Name(id) : "unknown");
            return id > 0 ? 0 : 1;
        }

        static int Set(string text)
        {
            List<int> available = Awcc.ListModes();
            int id = Modes.Parse(text, available);
            if (id < 0) return Fail("unknown mode '" + text + "'");
            if (!available.Contains(id))
                Console.Error.WriteLine("note: firmware doesn't list " + Describe(id) + "; trying anyway");
            if (!Awcc.SetMode(id))
            {
                Console.Error.WriteLine("firmware rejected " + Describe(id));
                return 1;
            }
            Console.WriteLine("mode set: " + Describe(id));
            return 0;
        }

        static int Watch()
        {
            var done = new ManualResetEvent(false);
            Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e) { e.Cancel = true; done.Set(); };
            using (ManagementEventWatcher watcher = Awcc.CreateBiosEventWatcher())
            {
                watcher.EventArrived += delegate(object s, EventArrivedEventArgs e)
                {
                    string hex = Awcc.BiosEventHex(e.NewEvent);
                    int current = -1;
                    try { Thread.Sleep(300); current = Awcc.GetCurrentMode(); } catch (AwccException) { }
                    Console.WriteLine("{0:HH:mm:ss.fff}  BIOSEvent {1}   mode now: {2}",
                        DateTime.Now, hex.Length == 0 ? "(empty)" : hex, Describe(current));
                };
                watcher.Start();
                Console.WriteLine("Watching firmware events. Press keys (G-key, Fn combos...). Ctrl+C to stop.");
                done.WaitOne();
                watcher.Stop();
            }
            return 0;
        }

        static int Sensors(bool watch)
        {
            List<Awcc.Sensor> sensors = Awcc.ListSensors();
            if (sensors.Count == 0) return Fail("firmware lists no fans or sensors");
            bool stop = false;
            if (watch) Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e) { e.Cancel = true; stop = true; };
            do
            {
                Awcc.ReadSensors(sensors);
                var parts = new List<string>();
                foreach (Awcc.Sensor s in sensors)
                {
                    string text = s.ToString();
                    if (s.IsFan && s.Value >= 0)
                    {
                        int pct = Awcc.GetFanPercent(s.Id);
                        if (pct >= 0) text += " (" + pct + "%)";
                    }
                    parts.Add(text);
                }
                Console.WriteLine((watch ? DateTime.Now.ToString("HH:mm:ss  ") : "") + string.Join("   ", parts.ToArray()));
                if (watch) for (int i = 0; i < 20 && !stop; i++) Thread.Sleep(100);
            } while (watch && !stop);
            return 0;
        }

        static int Kbd(string action)
        {
            Console.WriteLine("SMBIOS buffer size: " + DellSmbios.BufferSize);
            KbdInfo info = KbdBacklight.GetInfo();
            if (info == null)
            {
                Console.WriteLine("Keyboard backlight: not supported through Dell SMBIOS on this machine.");
                return 1;
            }
            KbdState state = KbdBacklight.GetState();
            Console.WriteLine("Info:  " + info);
            Console.WriteLine("State: " + (state == null ? "unreadable" : state.ToString()));
            if (state != null)
                Console.WriteLine("Auto-off: battery " + KbdBacklight.TimeoutText(state.Word1) + ", AC "
                    + KbdBacklight.TimeoutText(state.Word2) + (KbdBacklight.HasAcTimeout ? "" : " (no separate AC timeout)"));
            if (action == null || state == null) return state == null ? 1 : 0;

            KbdState target;
            int level;
            if (action == "off") target = KbdBacklight.OffState(info, state);
            else if (action == "on") target = KbdBacklight.LevelState(info, state, info.Levels > 0 ? info.Levels : 1);
            else if (int.TryParse(action, out level)) target = KbdBacklight.LevelState(info, state, level);
            else return Fail("usage: awctl kbd [off|on|<level>]");

            if (!KbdBacklight.SetState(target)) { Console.Error.WriteLine("firmware rejected the change"); return 1; }
            Thread.Sleep(500); // the firmware applies the change asynchronously
            KbdState after = KbdBacklight.GetState();
            Console.WriteLine("Now:   " + (after == null ? "unreadable" : after.ToString()));
            return 0;
        }

        static int Awcc_(string action)
        {
            if (!AwccServices.Exists()) return Fail("Dell TechHub service not found (AWCC not installed?)");
            if (action == null)
            {
                Console.WriteLine("AWCC (" + AwccServices.ServiceName + "): " + AwccServices.Status());
                return 0;
            }
            string message;
            bool ok;
            if (action == "off" || action == "pause" || action == "stop") ok = AwccServices.Pause(out message);
            else if (action == "on" || action == "resume" || action == "start") ok = AwccServices.Resume(out message);
            else return Fail("usage: awctl awcc [off|on]");
            Console.WriteLine(message);
            return ok ? 0 : 1;
        }

        static int KbdTimeout(string text, bool ac)
        {
            KbdInfo info = KbdBacklight.GetInfo();
            KbdState state = info == null ? null : KbdBacklight.GetState();
            if (state == null) return Fail("keyboard backlight not available");
            if (ac && !KbdBacklight.HasAcTimeout) return Fail("this keyboard has no separate AC timeout");
            int value, unit;
            string error;
            if (!KbdBacklight.ParseTimeout(info, text, out value, out unit, out error)) return Fail(error);
            if (!KbdBacklight.SetState(KbdBacklight.WithTimeout(state, ac, value, unit)))
            {
                Console.Error.WriteLine("firmware rejected the change");
                return 1;
            }
            Thread.Sleep(500);
            KbdState after = KbdBacklight.GetState();
            if (after == null) Console.WriteLine("Timeout now: unreadable");
            else Console.WriteLine("Timeout now: battery " + KbdBacklight.TimeoutText(after.Word1)
                                   + ", AC " + KbdBacklight.TimeoutText(after.Word2));
            return 0;
        }

        static int Tokens(string[] args)
        {
            Console.WriteLine("Tokens in SMBIOS table: " + SmbiosTokens.All.Count);
            var ids = new List<ushort>();
            for (int i = 1; i < args.Length; i++)
            {
                string t = args[i].StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? args[i].Substring(2) : args[i];
                ushort id;
                if (!ushort.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id)) return Fail("token ids are hex, e.g. 0346");
                ids.Add(id);
            }
            if (ids.Count == 0) ids.AddRange(new ushort[] { 0x0341, 0x0342, 0x0343, 0x0346, 0x0347, 0x0349, 0x034A, 0x0451 });
            foreach (ushort id in ids)
            {
                DellToken tok;
                if (!SmbiosTokens.All.TryGetValue(id, out tok)) { Console.WriteLine("0x{0:X4}  not in table", id); continue; }
                Console.Write("0x{0:X4}  location 0x{1:X4} value 0x{2:X4}", id, tok.Location, tok.Value);
                if (tok.Location == 0xFFFF) { Console.WriteLine("   placeholder (not usable)"); continue; }
                foreach (ushort select in new ushort[] { 0, 1, 2 })
                {
                    uint[] o = DellSmbios.Call(0, select, tok.Location, 0, 0, 0);
                    Console.Write("   sel{0}: {1:X8} {2:X8} {3:X8} {4:X8}", select, o[0], o[1], o[2], o[3]);
                }
                Console.WriteLine();
            }
            return 0;
        }

        static int Games()
        {
            Config cfg = Config.Load();
            bool autoScan = cfg.GetBool("AutoScanGames", true);
            bool fullscreen = cfg.GetBool("DetectFullscreenGames", false);
            var listed = GameDetector.ParseList(cfg.Get("GameProcesses", ""));
            var ignored = GameDetector.ParseList(cfg.Get("IgnoreProcesses", ""));
            var folders = GameLibrary.DiscoverFolders(autoScan, cfg.Get("GameFolders", ""));

            Console.WriteLine("AutoScanGames:         " + autoScan);
            Console.WriteLine("DetectFullscreenGames: " + fullscreen);
            Console.WriteLine("Game folders (" + folders.Count + "):");
            if (folders.Count == 0) Console.WriteLine("  (none)");
            else foreach (string f in folders) Console.WriteLine("  " + f);

            string running = GameDetector.Detect(listed, folders, fullscreen, ignored);
            Console.WriteLine("Detected game now:     " + (running ?? "none"));
            return 0;
        }

        static int Power()
        {
            int count = -1, status = -1, watts = -1;
            string raw;
            try { watts = Awcc.AdapterWatts(out count, out status, out raw); }
            catch (AwccException ex) { raw = "PowerInformation error: " + ex.Message; }
            Console.WriteLine("On AC:          " + PowerSource.OnAc());
            Console.WriteLine("Adapters:       " + (count < 0 ? "not reported" : count.ToString()));
            Console.WriteLine("Adapter power:  " + (watts <= 0 ? "not reported" : watts + " W"));
            Console.WriteLine("Raw:            " + raw);
            return 0;
        }

        static int RawInfo(string[] args)
        {
            byte op, arg = 0;
            if (!TryByte(args[1], out op) || (args.Length > 2 && !TryByte(args[2], out arg)))
                return Fail("op and arg must be 0-255 (decimal or 0x hex)");
            Console.WriteLine("0x{0:X8}", Awcc.Info(op, arg));
            return 0;
        }

        static bool TryByte(string s, out byte value)
        {
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return byte.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
            return byte.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }
    }
}
