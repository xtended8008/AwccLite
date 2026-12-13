using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AwLite
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool created;
            using (var mutex = new Mutex(true, @"Local\AwLiteTray", out created))
            {
                if (!created) return; // already running

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                {
                    Log.Write("Unhandled: " + e.Exception);
                };
                using (var app = new TrayApp())
                    Application.Run(app);
                GC.KeepAlive(mutex);
            }
        }
    }

    class TrayApp : ApplicationContext
    {
        readonly Control _ui = new Control();          // marshals WMI/power events onto the UI thread
        readonly NotifyIcon _tray = new NotifyIcon();
        readonly ContextMenuStrip _menu = new ContextMenuStrip();
        readonly HotkeyWindow _hotkeys = new HotkeyWindow();
        readonly RawKeyboard _rawKeys;
        readonly PowerNotify _powerNotify;
        readonly string _model = Awcc.Model();
        ManagementEventWatcher _watcher;
        Config _cfg;
        HashSet<string> _gameProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> _ignoreProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<string> _gameFolders = new List<string>();
        List<int> _modes = new List<int>();
        bool _gmodeListed;
        bool _currentReadable;
        int _current = -1, _lastNonG = -1, _default = -1;
        bool _stealth;
        int _beforeStealth = -1;
        Icon _iconImage;
        KbdInfo _kbd;                                   // null = no SMBIOS keyboard backlight
        List<Awcc.Sensor> _sensors = new List<Awcc.Sensor>();
        readonly System.Windows.Forms.Timer _sensorTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        readonly System.Windows.Forms.Timer _gameTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        readonly System.Windows.Forms.Timer _powerSettle = new System.Windows.Forms.Timer();
        string _settleWhy = "";
        PowerKind _power = PowerKind.Unknown;
        int _watts = -1;
        string _game;                                   // running game's process name, or null
        readonly List<DateTime> _drainSamples = new List<DateTime>(); // draining samples in the window
        bool _lastSampleDraining;
        DateTime _drainClearSince = DateTime.MinValue;  // when draining stopped while drain guard was active
        bool _drainActive;                              // drain guard has stepped power down
        bool _learnedLimited;                           // this charger couldn't keep up: treat as limited until unplugged
        DateTime _lastResume = DateTime.MinValue;       // deduplicates S3 + Modern Standby resume notifications
        bool _startupEnabled;
        bool _awccBusy;
        readonly HashSet<int> _heldSpecialKeys = new HashSet<int>();

        public TrayApp()
        {
            _ui.CreateControl();
            IntPtr unused = _ui.Handle;

            _tray.ContextMenuStrip = _menu;
            _tray.MouseUp += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) ShowMenu();
            };
            _menu.Opening += delegate { RefreshCurrent(); ReadSensors(); BuildMenu(); };

            Log.Write("AwLite starting on " + _model);
            LoadConfig();
            _startupEnabled = Startup.IsEnabled();
            DiscoverModes();
            ProbeKeyboardLight();
            DiscoverSensors();
            ReadInitialMode();
            BuildMenu();
            UpdateIcon();
            _tray.Visible = true;

            StartBiosWatcher();
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _powerNotify = new PowerNotify(delegate { Post(OnResume); });
            if (!_powerNotify.Registered)
                Log.Write("Modern Standby resume notification failed (error " + _powerNotify.Error + "); falling back to SystemEvents");

            _sensorTimer.Tick += delegate { if (_cfg.GetBool("SensorsInTooltip", true)) { ReadSensors(); UpdateTooltip(); } };
            if (_sensors.Count > 0) _sensorTimer.Start();

            _powerSettle.Tick += delegate { _powerSettle.Stop(); CheckPower(_settleWhy, false); };
            _gameTimer.Tick += delegate { CheckGame(); CheckDrain(); };
            if (CpuBoost.IsLimited && CpuBoost.Restore()) Log.Write("CPU boost restored (left limited by last run)");
            _gameTimer.Start();
            ApplyExtras("startup");
            RestoreRefreshRateIfStale();
            CheckPower("startup", true);
            CheckGame();

            _rawKeys = new RawKeyboard(OnRawKey);
            if (!_rawKeys.Registered)
                Log.Write("Raw keyboard registration failed; the Stealth key won't work (error " + _rawKeys.Error + ")");
        }

        // ---------------------------------------------------------------- setup

        void LoadConfig()
        {
            _cfg = Config.Load();
            _gameProcesses = GameDetector.ParseList(_cfg.Get("GameProcesses", ""));
            _ignoreProcesses = GameDetector.ParseList(_cfg.Get("IgnoreProcesses", ""));
            _gameFolders = GameLibrary.DiscoverFolders(_cfg.GetBool("AutoScanGames", true), _cfg.Get("GameFolders", ""));
            Log.Write("Game folders (" + _gameFolders.Count + "): "
                      + (_gameFolders.Count == 0 ? "none" : string.Join("; ", _gameFolders.ToArray())));
            _hotkeys.UnregisterAll();
            RegisterHotkey("CycleHotkey", "Ctrl+Alt+F12", CycleMode);
            RegisterHotkey("GModeHotkey", "", ToggleGMode);
            RegisterHotkey("StealthHotkey", "", ToggleStealth);
        }

        void RegisterHotkey(string key, string fallback, Action action)
        {
            string spec = _cfg.Get(key, fallback);
            if (spec.Length == 0) return;
            string error;
            if (!_hotkeys.Register(spec, action, out error))
            {
                Log.Write(key + " '" + spec + "': " + error);
                Notify("Hotkey not registered", key + " " + spec + ": " + error, ToolTipIcon.Warning, true);
            }
        }

        void DiscoverModes()
        {
            try
            {
                _default = Awcc.GetDefaultMode();
                List<int> listed = Awcc.ListModes();
                _gmodeListed = listed.Contains(Modes.GMode);
                listed.Remove(Modes.GMode);
                _modes = listed;
                Log.Write("Supported modes: " + Describe(_modes) + (_gmodeListed ? " + G-Mode" : "")
                          + "; default " + Describe(_default));
            }
            catch (AwccException ex)
            {
                Log.Write("Mode discovery failed: " + ex.Message);
                Notify("AwLite", ex.Message, ToolTipIcon.Error, true);
            }
        }

        void ProbeKeyboardLight()
        {
            try
            {
                _kbd = KbdBacklight.GetInfo();
                KbdState state = _kbd == null ? null : KbdBacklight.GetState();
                Log.Write("Keyboard backlight (SMBIOS 4/11): " + (_kbd == null ? "not supported"
                          : _kbd + "; state " + (state == null ? "unreadable" : state.ToString())));
            }
            catch (AwccException ex)
            {
                _kbd = null;
                Log.Write("Keyboard backlight probe failed: " + ex.Message);
            }
        }

        void DiscoverSensors()
        {
            try
            {
                _sensors = Awcc.ListSensors();
                ReadSensors();
                var parts = new List<string>();
                foreach (Awcc.Sensor s in _sensors) parts.Add(s.ToString());
                Log.Write("Sensors: " + (parts.Count == 0 ? "none" : string.Join(", ", parts.ToArray())));
            }
            catch (AwccException ex) { Log.Write("Sensor discovery failed: " + ex.Message); }
        }

        void ReadSensors()
        {
            if (_sensors.Count == 0) return;
            try { Awcc.ReadSensors(_sensors); }
            catch (AwccException) { }
        }

        void ReadInitialMode()
        {
            int current = SafeGetCurrent();
            _currentReadable = current > 0;
            Log.Write("Current mode from firmware: " + (current > 0 ? Describe(current) : "not reported"));
            if (current > 0) SetCurrent(current);

            int last;
            bool stealth;
            int before;
            Config.LoadState(out last, out stealth, out before);
            _beforeStealth = before;
            if (stealth && (last == current || current < 0))
                _stealth = true; // still in the Stealth mode we set last session

            if (_cfg.GetBool("ApplyLastModeOnStart", true) && last > 0 && last != current && IsAvailable(last))
            {
                // If AutoSwitch will immediately pick a mode on startup and Stealth wasn't active,
                // skip restoring the old mode so we don't switch the firmware twice in a row.
                bool autoWillOverride = AutoEnabled && !stealth;
                if (!autoWillOverride && Apply(last, "restore last mode", false, stealth))
                {
                    _stealth = stealth;
                    if (_stealth) LightsOff();
                    SaveState();
                }
            }
        }

        bool ShowGMode
        {
            get
            {
                string v = _cfg.Get("ShowGMode", "auto").ToLowerInvariant();
                if (v == "true" || v == "1" || v == "yes") return true;
                if (v == "false" || v == "0" || v == "no") return false;
                return _gmodeListed;
            }
        }

        bool IsAvailable(int id)
        {
            return _modes.Contains(id) || (id == Modes.GMode && ShowGMode);
        }

        // ---------------------------------------------------------------- actions

        bool Apply(int id, string reason, bool notify)
        {
            return Apply(id, reason, notify, reason == StealthReason);
        }

        bool Apply(int id, string reason, bool notify, bool keepStealth)
        {
            bool ok;
            try { ok = Awcc.SetMode(id); }
            catch (AwccException ex)
            {
                Log.Write("Set " + Describe(id) + " (" + reason + ") error: " + ex.Message);
                Notify("Couldn't change mode", ex.Message, ToolTipIcon.Error, true);
                return false;
            }
            Log.Write("Set " + Describe(id) + " (" + reason + "): " + (ok ? "ok" : "rejected by firmware"));
            if (!ok)
            {
                Notify("Couldn't change mode", "The firmware rejected " + Modes.Name(id) + ".", ToolTipIcon.Warning, true);
                return false;
            }
            SetCurrent(id);
            if (!keepStealth && _stealth)       // picking any other mode ends Stealth, as in AWCC
            {
                _stealth = false;
                RestoreLights();
            }
            if (reason != "drain guard" && reason != "resume" && !reason.StartsWith("auto:"))
                EndDrainGuard(reason);
            SaveState();
            UpdateIcon();
            if (notify) Notify(Modes.Name(id), "Thermal mode changed", ToolTipIcon.None, false);
            return true;
        }

        const string StealthReason = "stealth";

        void SaveState() { Config.SaveState(_current, _stealth, _beforeStealth); }

        int StealthTarget()
        {
            foreach (int id in Modes.StealthCandidates)
                if (_modes.Contains(id)) return id;
            return -1;
        }

        void ToggleStealth()
        {
            if (_stealth)
            {
                int back = _beforeStealth > 0 && IsAvailable(_beforeStealth) ? _beforeStealth
                         : (_default > 0 ? _default : -1);
                _stealth = false;
                RestoreLights();
                if (back > 0 && Apply(back, "stealth off", false))
                    Notify("Stealth off", Modes.Name(back), ToolTipIcon.None, false);
                else { SaveState(); UpdateIcon(); }
                return;
            }

            int target = StealthTarget();
            if (target < 0)
            {
                Notify("Stealth", "This machine has no quiet mode to use for Stealth.", ToolTipIcon.Warning, true);
                return;
            }
            int before = _current;
            if (Apply(target, StealthReason, false))
            {
                _stealth = true;
                _beforeStealth = before > 0 && before != target ? before : _default;
                LightsOff();
                SaveState();
                UpdateIcon();
                Notify("Stealth on", Modes.Name(target), ToolTipIcon.None, false);
            }
        }

        void LightsOff()
        {
            if (_kbd == null || !_cfg.GetBool("LightsOffInStealth", true)) return;
            try
            {
                KbdState state = KbdBacklight.GetState();
                if (state == null || KbdBacklight.IsOff(_kbd, state)) return; // already dark: nothing to restore
                bool ok = KbdBacklight.SetState(KbdBacklight.OffState(_kbd, state));
                Log.Write("Keyboard light off for Stealth (was " + state + "): " + (ok ? "ok" : "rejected"));
                if (ok) KbdSaved.Save(state);
            }
            catch (AwccException ex) { Log.Write("Keyboard light off failed: " + ex.Message); }
        }

        void RestoreLights()
        {
            KbdState saved = KbdSaved.Load();
            if (saved == null) return;
            KbdSaved.Save(null);
            if (_kbd == null) return;
            try
            {
                KbdState now = KbdBacklight.GetState();
                if (now != null && !KbdBacklight.IsOff(_kbd, now)) return; // turned back on by hand meanwhile
                bool ok = KbdBacklight.SetState(saved);
                Log.Write("Keyboard light restored to " + saved + ": " + (ok ? "ok" : "rejected"));
            }
            catch (AwccException ex) { Log.Write("Keyboard light restore failed: " + ex.Message); }
        }

        void SetKeyboardLevel(int level)
        {
            try
            {
                KbdState state = KbdBacklight.GetState();
                if (state == null) return;
                KbdSaved.Save(null); // a manual choice replaces whatever Stealth would restore
                bool ok = KbdBacklight.SetState(level == 0 ? KbdBacklight.OffState(_kbd, state)
                                                           : KbdBacklight.LevelState(_kbd, state, level));
                Log.Write("Keyboard light level " + level + " (menu): " + (ok ? "ok" : "rejected"));
            }
            catch (AwccException ex) { Notify("Keyboard light", ex.Message, ToolTipIcon.Error, true); }
        }

        DateTime _lastLeftWin = DateTime.MinValue;

        // Same rules as AWCC's GameModeServicePlugin.RawInputHandler: Stealth = VK 0x83 (F20),
        // or VK 0xFF with scan code 0x12; key-down only; ignored within 200 ms of a left-Win press.
        void OnRawKey(int vkey, int makeCode, int flags)
        {
            if (vkey == 0x5B) { _lastLeftWin = DateTime.UtcNow; return; }

            bool special = (vkey >= 0x7C && vkey <= 0x87) || vkey == 0xFF; // F13-F24, vendor
            if (!special) return;
            // VK 0xFF with scan code 0x2A/0x36 is the "fake shift" Windows wraps around some E0 keys
            // (arrows, Insert, PrtSc...): not a vendor key, and logging it just floods the log.
            if (vkey == 0xFF && (makeCode == 0x2A || makeCode == 0x36)) return;

            bool keyUp = (flags & 1) != 0; // RI_KEY_BREAK
            if (keyUp)
            {
                _heldSpecialKeys.Remove(vkey);
                return;
            }
            if (!_heldSpecialKeys.Add(vkey)) return; // ignore held-key auto-repeat

            Log.Write(string.Format("Key VK=0x{0:X2} make=0x{1:X2} flags={2}", vkey, makeCode, flags));
            if ((DateTime.UtcNow - _lastLeftWin).TotalMilliseconds < 200) return;

            bool stealthKey = vkey == 0x83 || (vkey == 0xFF && makeCode == 0x12);
            if (stealthKey && _cfg.GetBool("StealthKey", true))
                ToggleStealth();
            else if (vkey == 0x80 && _cfg.GetBool("PerformanceKey", true))
                TogglePerformance();
        }

        void SetCurrent(int id)
        {
            _current = id;
            if (id != Modes.GMode) _lastNonG = id;
        }

        void CycleMode()
        {
            var cycle = new List<int>();
            foreach (string part in _cfg.Get("CycleModes", "").Split(','))
            {
                int id = Modes.Parse(part, _modes);
                if (id > 0 && IsAvailable(id) && !cycle.Contains(id)) cycle.Add(id);
            }
            if (cycle.Count == 0) cycle.AddRange(_modes);
            if (cycle.Count == 0) return;

            int index = cycle.IndexOf(_current);
            Apply(cycle[(index + 1) % cycle.Count], "cycle hotkey", true);
        }

        int _beforeBoost = -1;

        /// <summary>Performance key: G-Mode where available, else the fastest listed mode; again = back.</summary>
        void TogglePerformance()
        {
            if (IsAvailable(Modes.GMode)) { ToggleGMode(); return; }
            int boost = -1;
            foreach (int id in new[] { 161, 152 }) // USTT Performance, classic Performance
                if (_modes.Contains(id)) { boost = id; break; }
            if (boost < 0)
            {
                Notify("Performance", "This machine lists no Performance mode.", ToolTipIcon.Warning, true);
                return;
            }
            if (_current == boost && !_stealth)
            {
                int back = _beforeBoost > 0 && IsAvailable(_beforeBoost) && _beforeBoost != boost ? _beforeBoost : _default;
                if (back > 0 && back != boost) Apply(back, "performance key off", true);
            }
            else
            {
                int before = _stealth ? _beforeStealth : _current;
                if (Apply(boost, "performance key", true)) _beforeBoost = before;
            }
        }

        void ToggleGMode()
        {
            if (!IsAvailable(Modes.GMode))
            {
                Notify("G-Mode", "This machine doesn't list G-Mode (set ShowGMode=true to force it).", ToolTipIcon.Warning, true);
                return;
            }
            if (_current == Modes.GMode)
            {
                int back = _lastNonG > 0 ? _lastNonG : (_default > 0 ? _default : (_modes.Count > 0 ? _modes[0] : -1));
                if (back > 0) Apply(back, "G-Mode off", true);
            }
            else
            {
                int prevBeforeStealth = _stealth ? _beforeStealth : -1;
                if (Apply(Modes.GMode, "G-Mode on", true) && prevBeforeStealth > 0)
                    _lastNonG = prevBeforeStealth;
            }
        }

        int SafeGetCurrent()
        {
            try { return Awcc.GetCurrentMode(); }
            catch (AwccException) { return -1; }
        }

        void RefreshCurrent()
        {
            if (!_currentReadable) return;
            int id = SafeGetCurrent();
            if (id > 0 && id != _current)
            {
                Log.Write("Firmware reports mode changed to " + Describe(id));
                SetCurrent(id);
                if (_stealth) { _stealth = false; RestoreLights(); }
                SaveState();
                UpdateIcon();
            }
        }

        // ---------------------------------------------------------------- events

        void Post(Action action)
        {
            if (_disposed || !_ui.IsHandleCreated) return;
            try { _ui.BeginInvoke((MethodInvoker)delegate { if (!_disposed) action(); }); }
            catch (InvalidOperationException) { } // also covers ObjectDisposedException
        }

        void StartBiosWatcher()
        {
            try
            {
                _watcher = Awcc.CreateBiosEventWatcher();
                _watcher.EventArrived += delegate(object s, EventArrivedEventArgs e)
                {
                    byte[] bytes = Awcc.BiosEventBytes(e.NewEvent);
                    string hex = Awcc.FormatHexTrimmed(bytes);
                    bool powerEvent = Awcc.IsPowerBiosEvent(bytes);
                    Log.Write("BIOSEvent " + hex + (powerEvent ? " (power)" : ""));
                    Post(delegate { OnBiosEvent(hex, powerEvent); });
                };
                _watcher.Start();
            }
            catch (Exception ex)
            {
                Log.Write("BIOSEvent watcher failed: " + ex.Message);
                _watcher = null;
            }
        }

        void OnBiosEvent(string hex, bool powerEvent)
        {
            string gkey = _cfg.Get("GKeyEvent", "").Replace(" ", "").Replace("-", "");
            if (gkey.Length > 0 && hex.StartsWith(gkey, StringComparison.OrdinalIgnoreCase))
            {
                ToggleGMode();
                return;
            }
            // Something else happened in firmware (mode switched itself, charger changed): re-read shortly.
            Delay(500, RefreshCurrent);
            SchedulePowerCheck(powerEvent ? "firmware power event" : "firmware event");
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                Post(OnResume);
            }
            else if (e.Mode == PowerModes.StatusChange)
            {
                Post(delegate { SchedulePowerCheck("power change"); });
            }
        }

        void OnResume()
        {
            // Both PowerRegisterSuspendResumeNotification (S0ix + S3) and SystemEvents (S3) can fire.
            DateTime now = DateTime.UtcNow;
            if ((now - _lastResume).TotalSeconds < 2) return;
            _lastResume = now;
            Log.Write("System resumed");
            // Wait 5 s (same as AWCC's ThermalControl) so BIOS/EC finishes waking, then check power
            // first and only re-apply the previous mode if power didn't already switch it.
            Delay(5000, delegate
            {
                int before = _current;
                bool powerChanged = CheckPower("resume", false);
                if (!powerChanged && _cfg.GetBool("ReapplyOnResume", true) && _current > 0 && _current == before)
                {
                    Apply(_current, "resume", false, _stealth);
                    if (_stealth) LightsOff();
                }
            });
        }

        // ---------------------------------------------------------------- automatic switching

        bool AutoEnabled { get { return _cfg.GetBool("AutoSwitch", true); } }

        /// <summary>
        /// Debounced power check: every plug/unplug or firmware power event restarts a
        /// PowerSettleSeconds countdown, and the power source is only acted on once it has been
        /// quiet that long. USB-C chargers often connect/disconnect several times while negotiating
        /// (seen: 4 flaps ~3-11 s apart on a 100 W charger), which otherwise flips modes each time.
        /// </summary>
        void SchedulePowerCheck(string why)
        {
            _settleWhy = why;
            _powerSettle.Stop();
            _powerSettle.Interval = Math.Max(1, Math.Min(120, _cfg.GetInt("PowerSettleSeconds", 15))) * 1000;
            _powerSettle.Start();
        }

        bool CheckPower(string why, bool force)
        {
            int watts;
            PowerKind kind = PowerSource.Detect(_cfg.GetInt("FullPowerWatts", 150), out watts);
            if (kind == PowerKind.Battery) _learnedLimited = false;              // unplugged: forget
            if (kind == PowerKind.FullAc && watts <= 0 && _learnedLimited) kind = PowerKind.LimitedAc;
            bool changed = kind != _power;
            if (!changed && watts == _watts && !force) return false;
            _power = kind;
            _watts = watts;
            Log.Write("Power: " + PowerSource.Describe(kind, watts) + " (" + why + ")"
                      + (PowerSource.LastRaw.Length > 0 ? "  [" + PowerSource.LastRaw + "]" : ""));
            if (changed || force)
            {
                ApplyAuto(force ? "startup" : PowerSource.Describe(kind, watts), force);
                ApplyRefreshRate();
            }
            return changed;
        }

        void CheckGame()
        {
            bool fullscreen = _cfg.GetBool("DetectFullscreenGames", false);
            bool wanted = fullscreen || _gameProcesses.Count > 0 || _gameFolders.Count > 0;
            string game = null;
            if (wanted)
            {
                try { game = GameDetector.Detect(_gameProcesses, _gameFolders, fullscreen, _ignoreProcesses); }
                catch (Exception ex) { Log.Write("Game check: " + ex.Message); }
            }
            if (string.Equals(game, _game, StringComparison.OrdinalIgnoreCase)) return;
            if (game != null && _game != null)
            {
                // Still in a game, just a different process now (e.g. Wow -> WowVoiceProxy): no mode
                // change, and above all don't reset the drain guard's countdown.
                Log.Write("Game process now: " + game);
                _game = game;
                return;
            }
            _game = game;
            Log.Write(game != null ? "Game detected: " + game : "Game ended");
            ApplyAuto(game != null ? "game: " + game : "game ended", false);
        }

        /// <summary>The mode the rules want right now, or -1 for "leave it".</summary>
        int AutoTarget()
        {
            string powerKey = _power == PowerKind.Battery ? "BatteryMode"
                            : _power == PowerKind.LimitedAc ? "UsbCMode"
                            : _power == PowerKind.FullAc ? "AcMode" : null;
            if (powerKey == null) return -1;
            string powerDefault = _power == PowerKind.Battery ? "quiet" : "balanced";
            string spec = "";
            if (_game != null)
            {
                string gameKey = _power == PowerKind.Battery ? "GameModeBattery"
                               : _power == PowerKind.LimitedAc ? "GameModeUsbC" : "GameModeAc";
                string gameDefault = _power == PowerKind.Battery ? ""
                                   : _power == PowerKind.LimitedAc ? "balanced" : "performance";
                spec = _cfg.Get(gameKey, gameDefault);
            }
            if (spec.Length == 0) spec = _cfg.Get(powerKey, powerDefault);
            return Modes.Parse(spec, _modes);
        }

        void ApplyAuto(string why, bool quiet)
        {
            EndDrainGuard(why);
            if (!AutoEnabled) return;
            if (_stealth) { Log.Write("Auto (" + why + ") skipped: Stealth is on"); return; }
            int id = AutoTarget();
            if (id <= 0 || id == _current) return;
            // G-Mode works on some machines that don't list it, so a configured mode is always tried.
            Apply(id, "auto: " + why, !quiet);
        }

        void CheckDrain()
        {
            // Watched: limited chargers, and chargers whose rating the firmware doesn't report
            // (then a charger that can't keep up is how we find out it's limited).
            bool unknownCharger = _power == PowerKind.FullAc && _watts <= 0;
            bool eligible = (_power == PowerKind.LimitedAc || unknownCharger)
                            && AutoEnabled && !_stealth && _cfg.GetBool("DrainGuard", true);
            if (!eligible) { ResetDrainWindow(); _drainClearSince = DateTime.MinValue; return; }

            int mw = BatteryDrain.DischargeMilliwatts();
            int waitSecs = _cfg.GetInt("DrainSeconds", 60);

            if (_drainActive)
            {
                // During a game, keep drain guard active until the game ends or charger changes
                // so we don't oscillate in and out of boost every minute. Outside a game, recover
                // once the battery has stopped discharging for DrainSeconds.
                if (_game != null || mw != 0) { _drainClearSince = DateTime.MinValue; return; }
                if (_drainClearSince == DateTime.MinValue) { _drainClearSince = DateTime.UtcNow; return; }
                if ((DateTime.UtcNow - _drainClearSince).TotalSeconds < waitSecs) return;
                Log.Write("Drain guard: battery stopped discharging for " + waitSecs + " s; restoring normal power");
                ApplyAuto("drain cleared", true);
                return;
            }

            // Games drain in bursts (seen: 25-50 s at 35-48 W, then the charger catches up), so count
            // the total time spent draining within the last DrainWindowSeconds instead of requiring
            // one continuous stretch. Each sample stands for one timer interval.
            DateTime now = DateTime.UtcNow;
            int window = Math.Max(waitSecs, _cfg.GetInt("DrainWindowSeconds", 300));
            _drainSamples.RemoveAll(delegate(DateTime t) { return (now - t).TotalSeconds > window; });
            bool draining = mw >= _cfg.GetInt("DrainMinMilliwatts", 3000);
            int step = Math.Max(1, _gameTimer.Interval / 1000);
            if (!draining)
            {
                if (_lastSampleDraining)
                    Log.Write("Drain paused; " + _drainSamples.Count * step + " s drained in the last " + window + " s");
                _lastSampleDraining = false;
                return;
            }
            _drainSamples.Add(now);
            int total = _drainSamples.Count * step;
            if (!_lastSampleDraining)
                Log.Write("Draining " + mw + " mW on the charger (" + total + " s of " + waitSecs + " s in the last " + window + " s)");
            _lastSampleDraining = true;
            if (total < waitSecs) return;

            if (unknownCharger)
            {
                _learnedLimited = true;
                _power = PowerKind.LimitedAc;
                Log.Write("Charger can't keep up (draining " + mw + " mW): treating it as limited until unplugged");
            }
            _drainActive = true;
            _drainClearSince = DateTime.MinValue;
            var steps = new List<string>();
            int mode = Modes.Parse(_cfg.Get("DrainMode", "quiet"), _modes);
            if (mode > 0 && mode != _current && Apply(mode, "drain guard", false)) steps.Add(Modes.Name(mode));
            if (_cfg.GetBool("DrainBoostOff", true))
            {
                bool ok = CpuBoost.Limit();
                Log.Write("CPU boost off (drain guard): " + (ok ? "ok" : "failed"));
                if (ok) steps.Add("CPU boost off");
            }
            Log.Write("Drain guard: still draining " + mw + " mW after " + waitSecs + " s -> "
                      + (steps.Count == 0 ? "nothing to change" : string.Join(", ", steps.ToArray())));
            if (steps.Count > 0)
                Notify("Battery draining on charger", "Limited power: " + string.Join(", ", steps.ToArray()), ToolTipIcon.Info, false);
        }

        void ResetDrainWindow()
        {
            _drainSamples.Clear();
            _lastSampleDraining = false;
        }

        void EndDrainGuard(string why)
        {
            ResetDrainWindow();
            _drainClearSince = DateTime.MinValue;
            if (!_drainActive && !CpuBoost.IsLimited) return;
            _drainActive = false;
            if (CpuBoost.IsLimited) Log.Write("CPU boost restored (" + why + "): " + (CpuBoost.Restore() ? "ok" : "failed"));
        }

        // ---------------------------------------------------------------- optional extras

        void ApplyExtras(string why)
        {
            ApplyKeyboardTimeouts(why);
        }

        void ApplyKeyboardTimeouts(string why)
        {
            if (_kbd == null) return;
            string bat = _cfg.Get("KeyboardTimeout", ""), ac = _cfg.Get("KeyboardTimeoutAc", "");
            if (bat.Length == 0 && ac.Length == 0) return;
            try
            {
                KbdState state = KbdBacklight.GetState();
                if (state == null) return;
                KbdState target = state;
                int value, unit;
                string error;
                if (bat.Length > 0)
                {
                    if (KbdBacklight.ParseTimeout(_kbd, bat, out value, out unit, out error))
                        target = KbdBacklight.WithTimeout(target, false, value, unit);
                    else Log.Write("KeyboardTimeout '" + bat + "': " + error);
                }
                if (ac.Length > 0)
                {
                    if (!KbdBacklight.HasAcTimeout) Log.Write("KeyboardTimeoutAc ignored: no separate AC timeout on this keyboard");
                    else if (KbdBacklight.ParseTimeout(_kbd, ac, out value, out unit, out error))
                        target = KbdBacklight.WithTimeout(target, true, value, unit);
                    else Log.Write("KeyboardTimeoutAc '" + ac + "': " + error);
                }
                if (target.Word1 == state.Word1 && target.Word2 == state.Word2) return;
                bool ok = KbdBacklight.SetState(target);
                Log.Write("Keyboard light timeout (" + why + "): battery " + KbdBacklight.TimeoutText(target.Word1)
                          + ", AC " + KbdBacklight.TimeoutText(target.Word2) + ": " + (ok ? "ok" : "rejected"));
                // A saved Stealth state would bring the old timeouts back: carry the new ones over.
                KbdState saved = KbdSaved.Load();
                if (ok && saved != null)
                    KbdSaved.Save(new KbdState
                    {
                        Word1 = (saved.Word1 & 0x00FFFFFFu) | (target.Word1 & 0xFF000000u),
                        Word2 = (saved.Word2 & 0x00FFFFFFu) | (target.Word2 & 0xFF000000u),
                    });
            }
            catch (AwccException ex) { Log.Write("Keyboard light timeout: " + ex.Message); }
        }

        static readonly string HzPath = Path.Combine(Config.Dir, "AwLite.hz");

        /// <summary>Battery: drop to BatteryRefreshRate (remembering the old rate). Otherwise: restore it.</summary>
        void ApplyRefreshRate()
        {
            string spec = _cfg.Get("BatteryRefreshRate", "").Trim().ToLowerInvariant();
            if (_power != PowerKind.Battery || spec.Length == 0) { RestoreRefreshRate(); return; }
            if (File.Exists(HzPath)) return; // already lowered
            try
            {
                string device = Screen.PrimaryScreen.DeviceName;
                int current = Display.Current(device);
                List<int> rates = Display.Rates(device);
                if (current <= 0 || rates.Count == 0) return;
                int target;
                if (spec == "lowest") target = rates[0];
                else if (!int.TryParse(spec, out target)) { Log.Write("BatteryRefreshRate '" + spec + "' isn't a number"); return; }
                else
                {
                    int best = -1;  // closest supported rate at or above the wish, else the highest below it
                    foreach (int r in rates) if (r >= target) { best = r; break; }
                    if (best < 0) best = rates[rates.Count - 1];
                    target = best;
                }
                if (target >= current) return;
                File.WriteAllText(HzPath, device + "|" + current);
                bool ok = Display.Set(device, target);
                Log.Write("Refresh rate on battery: " + current + " -> " + target + " Hz: " + (ok ? "ok" : "failed"));
                if (!ok) File.Delete(HzPath);
            }
            catch (Exception ex) { Log.Write("Refresh rate: " + ex.Message); }
        }

        void RestoreRefreshRate()
        {
            if (!File.Exists(HzPath)) return;
            try
            {
                string[] p = File.ReadAllText(HzPath).Trim().Split('|');
                int hz;
                if (p.Length == 2 && int.TryParse(p[1], out hz))
                {
                    bool ok = Display.Set(p[0], hz);
                    Log.Write("Refresh rate restored to " + hz + " Hz: " + (ok ? "ok" : "failed"));
                }
                File.Delete(HzPath);
            }
            catch (Exception ex) { Log.Write("Refresh rate restore: " + ex.Message); }
        }

        /// <summary>A rate lowered by a previous run is put back if we're not on battery any more.</summary>
        void RestoreRefreshRateIfStale()
        {
            if (File.Exists(HzPath) && PowerSource.OnAc() == true) RestoreRefreshRate();
        }

        void Delay(int ms, Action action)
        {
            var timer = new System.Windows.Forms.Timer { Interval = ms };
            timer.Tick += delegate
            {
                timer.Stop();
                timer.Dispose();
                if (!_disposed) action();
            };
            timer.Start();
        }

        // ---------------------------------------------------------------- UI

        void ShowMenu()
        {
            // NotifyIcon only opens the menu on right-click; reuse its private handler for left-click.
            var mi = typeof(NotifyIcon).GetMethod("ShowContextMenu",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (mi != null) mi.Invoke(_tray, null);
        }

        void BuildMenu()
        {
            var oldItems = new ToolStripItem[_menu.Items.Count];
            _menu.Items.CopyTo(oldItems, 0);
            _menu.Items.Clear();
            foreach (ToolStripItem old in oldItems) old.Dispose();

            var title = new ToolStripMenuItem("AwLite \u00B7 " + _model) { Enabled = false };
            _menu.Items.Add(title);
            foreach (string line in SensorLines())
                _menu.Items.Add(new ToolStripMenuItem(line) { Enabled = false });
            _menu.Items.Add(new ToolStripMenuItem("Power: " + PowerSource.Describe(_power, _watts)
                + (_game != null ? "  \u00B7  Game: " + _game : "")
                + (_drainActive ? "  \u00B7  drain guard on" : "")) { Enabled = false });
            _menu.Items.Add(new ToolStripSeparator());

            var shown = new List<int>(_modes);
            if (ShowGMode) shown.Add(Modes.GMode);
            if (shown.Count == 0)
                _menu.Items.Add(new ToolStripMenuItem("No modes found (see log)") { Enabled = false });

            foreach (int id in shown)
            {
                int mode = id;
                string label = Modes.Name(mode) + (mode == _default ? "  (default)" : "");
                var item = new ToolStripMenuItem(label) { Checked = mode == _current };
                item.Click += delegate { Apply(mode, "menu", false); };
                _menu.Items.Add(item);
            }

            if (StealthTarget() > 0)
            {
                _menu.Items.Add(new ToolStripSeparator());
                var stealth = new ToolStripMenuItem("Stealth") { Checked = _stealth };
                stealth.Click += delegate { ToggleStealth(); };
                _menu.Items.Add(stealth);
            }

            if (_kbd != null)
            {
                KbdState state = null;
                try { state = KbdBacklight.GetState(); } catch (AwccException) { }
                int current = state == null ? -1
                            : KbdBacklight.IsOff(_kbd, state) ? 0
                            : _kbd.Levels > 0 ? state.Level : 1;
                var light = new ToolStripMenuItem("Keyboard light");
                int max = _kbd.Levels > 0 ? _kbd.Levels : 1;
                for (int level = 0; level <= max; level++)
                {
                    int l = level;
                    string label = l == 0 ? "Off" : (_kbd.Levels > 0 ? "Level " + l : "On");
                    var item = new ToolStripMenuItem(label) { Checked = l == current };
                    item.Click += delegate { SetKeyboardLevel(l); };
                    light.DropDownItems.Add(item);
                }
                _menu.Items.Add(light);
            }

            _menu.Items.Add(new ToolStripSeparator());
            var auto = new ToolStripMenuItem("Automatic switching") { Checked = AutoEnabled };
            auto.Click += delegate
            {
                bool enable = !AutoEnabled;
                _cfg.Set("AutoSwitch", enable ? "true" : "false");
                if (enable) ApplyAuto("enabled", false);
                else EndDrainGuard("auto disabled");
            };
            _menu.Items.Add(auto);
            if (AwccServices.Exists())
            {
                bool paused = AwccServices.IsPaused();
                var awcc = new ToolStripMenuItem(_awccBusy ? "Pause AWCC (working...)" : "Pause AWCC")
                {
                    Checked = paused,
                    Enabled = !_awccBusy,
                };
                awcc.ToolTipText = "Stops Alienware Command Center (Dell TechHub service) until you untick this";
                awcc.Click += delegate
                {
                    if (_awccBusy) return;
                    _awccBusy = true;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        string message;
                        bool ok = paused ? AwccServices.Resume(out message) : AwccServices.Pause(out message);
                        Post(delegate
                        {
                            _awccBusy = false;
                            Log.Write(message);
                            Notify("Alienware Command Center", message, ok ? ToolTipIcon.Info : ToolTipIcon.Error, true);
                        });
                    });
                };
                _menu.Items.Add(awcc);
            }
            var startup = new ToolStripMenuItem("Start with Windows") { Checked = _startupEnabled };
            startup.Click += delegate { ToggleStartup(); };
            _menu.Items.Add(startup);
            _menu.Items.Add("Edit config", null, delegate { OpenFile(Config.FilePath); });
            _menu.Items.Add("Reload config", null, delegate
            {
                LoadConfig();
                ApplyExtras("config reloaded");
                ApplyRefreshRate();
                Notify("AwLite", "Config reloaded", ToolTipIcon.Info, true);
            });
            _menu.Items.Add("Open log", null, delegate { OpenFile(Log.FilePath); });
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add("Exit", null, delegate { ExitThread(); });
        }

        void UpdateIcon()
        {
            Icon old = _iconImage;
            _iconImage = _stealth ? DrawIcon("S", Color.FromArgb(60, 60, 70))
                       : _current > 0 ? DrawIcon(Modes.Short(_current), Modes.Color(_current))
                       : DrawIcon("?", Color.Gray);
            _tray.Icon = _iconImage;
            if (old != null) old.Dispose();
            UpdateTooltip();
        }

        void UpdateTooltip()
        {
            string text = "AwLite: " + (_current > 0 ? Modes.Name(_current) : "mode unknown")
                        + (_stealth ? " (Stealth)" : "");
            if (_cfg.GetBool("SensorsInTooltip", true))
                foreach (string line in SensorLines()) text += "\n" + line;
            _tray.Text = text.Length > 63 ? text.Substring(0, 63) : text; // NotifyIcon's limit
        }

        /// <summary>"CPU 54° · GPU 48°" and "Fans 2100 · 1900 RPM" from the last reading.</summary>
        List<string> SensorLines()
        {
            var temps = new List<string>();
            var fans = new List<string>();
            foreach (Awcc.Sensor s in _sensors)
            {
                if (s.Value < 0) continue;
                if (s.IsFan) fans.Add(s.Value.ToString());
                else temps.Add(s.Name + " " + s.Value + "\u00B0");
            }
            var lines = new List<string>();
            if (temps.Count > 0) lines.Add(string.Join(" \u00B7 ", temps.ToArray()));
            bool allStopped = fans.TrueForAll(delegate(string f) { return f == "0"; });
            if (fans.Count > 0)
                lines.Add(allStopped ? "Fans off (idle)" : "Fans " + string.Join(" \u00B7 ", fans.ToArray()) + " RPM");
            return lines;
        }

        [DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr handle);

        static Icon DrawIcon(string label, Color color)
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                using (var fill = new SolidBrush(color))
                using (var font = new Font("Segoe UI", 19f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);
                    g.FillEllipse(fill, 1, 1, 30, 30);
                    g.DrawString(label, font, Brushes.White, new RectangleF(0, 1, 32, 32), fmt);
                }
                IntPtr handle = bmp.GetHicon();
                try { return (Icon)Icon.FromHandle(handle).Clone(); }
                finally { DestroyIcon(handle); }
            }
        }

        void Notify(string title, string text, ToolTipIcon icon, bool always)
        {
            if (!always && !_cfg.GetBool("Notify", true)) return;
            _tray.Visible = true;
            _tray.ShowBalloonTip(1500, title, text, icon);
        }

        void ToggleStartup()
        {
            string error;
            bool ok = _startupEnabled ? Startup.Disable(out error) : Startup.Enable(out error);
            if (ok) _startupEnabled = !_startupEnabled;
            else Notify("Start with Windows", error, ToolTipIcon.Error, true);
        }

        static void OpenFile(string path)
        {
            try
            {
                if (!File.Exists(path)) File.WriteAllText(path, "");
                Process.Start("notepad.exe", "\"" + path + "\"");
            }
            catch (Exception ex) { Log.Write("Open " + path + ": " + ex.Message); }
        }

        static string Describe(int id) { return id > 0 ? string.Format("{0} (0x{1:X2})", Modes.Name(id), id) : "none"; }

        static string Describe(List<int> ids)
        {
            var parts = new List<string>();
            foreach (int id in ids) parts.Add(Describe(id));
            return parts.Count == 0 ? "none" : string.Join(", ", parts.ToArray());
        }

        bool _disposed;

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                if (_powerNotify != null) _powerNotify.Dispose();
                _sensorTimer.Dispose();
                _gameTimer.Dispose();
                _powerSettle.Dispose();
                if (CpuBoost.IsLimited) CpuBoost.Restore();
                if (_watcher != null) { try { _watcher.Stop(); } catch { } _watcher.Dispose(); }
                _hotkeys.Dispose();
                if (_rawKeys != null) _rawKeys.Dispose();
                _tray.Visible = false;
                _tray.Dispose();
                _menu.Dispose();
                if (_iconImage != null) _iconImage.Dispose();
                _ui.Dispose();
                Log.Write("AwLite stopped");
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>Global hotkeys via RegisterHotKey on a message-only window.</summary>
    class HotkeyWindow : NativeWindow, IDisposable
    {
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
        [DllImport("user32.dll")]
        static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        const int WM_HOTKEY = 0x0312;
        const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;

        readonly Dictionary<int, Action> _actions = new Dictionary<int, Action>();
        int _nextId = 1;

        public HotkeyWindow()
        {
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); // HWND_MESSAGE
        }

        public bool Register(string spec, Action action, out string error)
        {
            uint mods = MOD_NOREPEAT;
            Keys key = Keys.None;
            foreach (string raw in spec.Split('+'))
            {
                string t = raw.Trim();
                switch (t.ToLowerInvariant())
                {
                    case "ctrl": case "control": mods |= MOD_CONTROL; continue;
                    case "alt": mods |= MOD_ALT; continue;
                    case "shift": mods |= MOD_SHIFT; continue;
                    case "win": case "windows": mods |= MOD_WIN; continue;
                }
                if (t.Length == 1 && char.IsDigit(t[0])) t = "D" + t;
                try { key = (Keys)Enum.Parse(typeof(Keys), t, true); }
                catch { error = "unknown key '" + raw.Trim() + "'"; return false; }
            }
            if (key == Keys.None) { error = "no key given"; return false; }

            int id = _nextId++;
            if (!RegisterHotKey(Handle, id, mods, (uint)key))
            {
                error = "already in use by another app";
                return false;
            }
            _actions[id] = action;
            error = null;
            return true;
        }

        public void UnregisterAll()
        {
            foreach (int id in _actions.Keys) UnregisterHotKey(Handle, id);
            _actions.Clear();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                Action action;
                if (_actions.TryGetValue(m.WParam.ToInt32(), out action)) action();
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            UnregisterAll();
            DestroyHandle();
        }
    }

    /// <summary>
    /// Keyboard raw input (WM_INPUT) on a message-only window, delivered even when AwLite isn't focused.
    /// Doesn't block or consume keys. Callback gets (vkey, makeCode, flags) on the UI thread.
    /// </summary>
    class RawKeyboard : NativeWindow, IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTDEVICE
        {
            public ushort UsagePage;
            public ushort Usage;
            public uint Flags;
            public IntPtr Target;
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);
        [DllImport("user32.dll")]
        static extern uint GetRawInputData(IntPtr hRawInput, uint command, IntPtr data, ref uint size, uint headerSize);

        const int WM_INPUT = 0x00FF;
        const uint RID_INPUT = 0x10000003, RIM_TYPEKEYBOARD = 1;
        const uint RIDEV_INPUTSINK = 0x00000100, RIDEV_REMOVE = 0x00000001;

        static readonly int HeaderSize = 8 + 2 * IntPtr.Size; // RAWINPUTHEADER

        readonly Action<int, int, int> _callback;
        public bool Registered { get; private set; }
        public int Error { get; private set; }

        public RawKeyboard(Action<int, int, int> callback)
        {
            _callback = callback;
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); // HWND_MESSAGE
            Registered = Register(RIDEV_INPUTSINK, Handle);
            if (!Registered) Error = Marshal.GetLastWin32Error();
        }

        bool Register(uint flags, IntPtr target)
        {
            var device = new RAWINPUTDEVICE { UsagePage = 0x01, Usage = 0x06, Flags = flags, Target = target };
            return RegisterRawInputDevices(new[] { device }, 1, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE)));
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_INPUT) Read(m.LParam);
            base.WndProc(ref m);
        }

        void Read(IntPtr hRawInput)
        {
            uint size = 0;
            GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref size, (uint)HeaderSize);
            if (size == 0 || size > 1024) return;
            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GetRawInputData(hRawInput, RID_INPUT, buffer, ref size, (uint)HeaderSize) != size) return;
                if ((uint)Marshal.ReadInt32(buffer, 0) != RIM_TYPEKEYBOARD) return;
                // RAWKEYBOARD: MakeCode, Flags, Reserved, VKey (all USHORT), Message, ExtraInformation
                int makeCode = (ushort)Marshal.ReadInt16(buffer, HeaderSize);
                int flags = (ushort)Marshal.ReadInt16(buffer, HeaderSize + 2);
                int vkey = (ushort)Marshal.ReadInt16(buffer, HeaderSize + 6);
                _callback(vkey, makeCode, flags);
            }
            catch (Exception ex) { Log.Write("Raw input: " + ex.Message); }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        public void Dispose()
        {
            if (Registered) Register(RIDEV_REMOVE, IntPtr.Zero);
            DestroyHandle();
        }
    }

    /// <summary>
    /// "Start with Windows" as a scheduled task: it starts elevated without a UAC prompt,
    /// keeps running on battery and has no time limit (schtasks' defaults would break all three).
    /// </summary>
    static class Startup
    {
        const string TaskName = "AwLite";

        public static bool IsEnabled()
        {
            string output;
            return Schtasks("/Query /TN " + TaskName, out output) == 0;
        }

        public static bool Enable(out string error)
        {
            string exe = Application.ExecutablePath;
            if (exe.StartsWith(@"\\"))
            {
                error = "Copy AwLite to a local folder first (it's running from a network/WSL path).";
                return false;
            }
            string user = WindowsIdentity.GetCurrent().Name;
            string xml =
"<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" +
"<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\n" +
"  <RegistrationInfo><Description>AwLite thermal mode tray</Description></RegistrationInfo>\n" +
"  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + SecurityElement.Escape(user) + "</UserId><Delay>PT5S</Delay></LogonTrigger></Triggers>\n" +
"  <Principals><Principal id=\"Author\"><UserId>" + SecurityElement.Escape(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\n" +
"  <Settings>\n" +
"    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\n" +
"    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\n" +
"    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\n" +
"    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\n" +
"    <Priority>7</Priority>\n" +
"  </Settings>\n" +
"  <Actions Context=\"Author\"><Exec><Command>\"" + SecurityElement.Escape(exe) + "\"</Command></Exec></Actions>\n" +
"</Task>\n";
            string file = Path.Combine(Path.GetTempPath(), "AwLite-task.xml");
            try
            {
                File.WriteAllText(file, xml, Encoding.Unicode);
                string output;
                int code = Schtasks("/Create /TN " + TaskName + " /XML \"" + file + "\" /F", out output);
                error = code == 0 ? null : output.Trim();
                Log.Write("Startup task create: " + (code == 0 ? "ok" : output.Trim()));
                return code == 0;
            }
            finally { try { File.Delete(file); } catch { } }
        }

        public static bool Disable(out string error)
        {
            string output;
            int code = Schtasks("/Delete /TN " + TaskName + " /F", out output);
            error = code == 0 ? null : output.Trim();
            return code == 0;
        }

        static int Schtasks(string args, out string output)
        {
            var psi = new ProcessStartInfo("schtasks.exe", args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            var err = new StringBuilder();
            using (Process p = Process.Start(psi))
            {
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) err.AppendLine(e.Data);
                };
                p.BeginErrorReadLine();
                string stdout = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                output = stdout + err.ToString();
                return p.ExitCode;
            }
        }
    }

    /// <summary>
    /// Modern Standby (S0ix) + S3/S4 resume notification via powrprof.dll
    /// PowerRegisterSuspendResumeNotification (same API AWCC's OCControl.Service.Common.Events uses).
    /// </summary>
    class PowerNotify : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

        [StructLayout(LayoutKind.Sequential)]
        struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
        {
            public IntPtr Callback;
            public IntPtr Context;
        }

        [DllImport("powrprof.dll")]
        static extern uint PowerRegisterSuspendResumeNotification(
            uint flags, ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient, out IntPtr registrationHandle);
        [DllImport("powrprof.dll")]
        static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);

        const uint DEVICE_NOTIFY_CALLBACK = 2;
        const uint PBT_APMRESUMESUSPEND = 7;
        const uint PBT_APMRESUMEAUTOMATIC = 18;

        readonly DeviceNotifyCallbackRoutine _callback; // kept alive for the lifetime of the registration
        readonly Action _onResume;
        IntPtr _handle;

        public bool Registered { get; private set; }
        public uint Error { get; private set; }

        public PowerNotify(Action onResume)
        {
            _onResume = onResume;
            _callback = OnNotify;
            var p = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
            {
                Callback = Marshal.GetFunctionPointerForDelegate(_callback),
                Context = IntPtr.Zero,
            };
            try
            {
                Error = PowerRegisterSuspendResumeNotification(DEVICE_NOTIFY_CALLBACK, ref p, out _handle);
                Registered = Error == 0 && _handle != IntPtr.Zero;
            }
            catch
            {
                Registered = false;
            }
        }

        uint OnNotify(IntPtr context, uint type, IntPtr setting)
        {
            if (type == PBT_APMRESUMEAUTOMATIC || type == PBT_APMRESUMESUSPEND)
            {
                try { _onResume(); } catch { }
            }
            return 0;
        }

        public void Dispose()
        {
            if (_handle != IntPtr.Zero)
            {
                try { PowerUnregisterSuspendResumeNotification(_handle); } catch { }
                _handle = IntPtr.Zero;
                Registered = false;
            }
        }
    }
}
