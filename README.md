# AwccLite

[![CI](https://github.com/xtended8008/AwccLite/actions/workflows/ci.yml/badge.svg)](https://github.com/xtended8008/AwccLite/actions/workflows/ci.yml)

A tiny, zero-dependency replacement for Alienware Command Center's thermal-mode switching: one tray exe
(~80 KB, `AwLite.exe`) and a command-line tool (`awctl.exe`), talking straight to the firmware.

- `AwLite.exe`: tray icon showing the current mode (Q / B / P / F / G, S = Stealth), a menu to pick a
  mode, the laptop's Stealth key, global hotkeys, G-key support, optional auto-switch on charger
  plug/unplug, re-apply after sleep, temperatures and fan speeds in the tooltip and menu, and a keyboard
  backlight submenu (lights go off during Stealth).
- `awctl.exe`: `status`, `set <mode>`, `get`, `watch` (shows firmware key events), `sensors`,
  `kbd`, `games`, `power`, `awcc`, `token`, `info` (raw read).

Both need admin rights: the firmware interface (`root\WMI` `AWCCWmiMethodFunction`) is admin-only.

## Build

- **From Windows PowerShell:** `.\build.ps1` (add `-Install` to copy to `%LOCALAPPDATA%\AwLite`).
- **From WSL:** `./build.sh` (builds and installs to `%LOCALAPPDATA%\AwLite`).

Both use the .NET Framework `csc.exe` that ships with Windows (no .NET SDK needed) and write
`dist\AwLite.exe` and `dist\awctl.exe`. Prebuilt binaries are also attached to
[GitHub Releases](https://github.com/xtended8008/AwccLite/releases).

## First run (do this once)

In an **elevated** PowerShell / Terminal:

```powershell
cd $env:LOCALAPPDATA\AwLite
.\awctl status          # supported modes + whether the firmware reports the current mode
.\awctl set performance # try a switch, then: .\awctl get
.\awctl watch           # press the G-key; note the hex bytes that appear
.\awctl sensors         # temperatures + fan RPM (add -w to keep refreshing)
.\awctl kbd             # read-only: does the firmware expose the keyboard backlight?
.\awctl kbd off         # if it does: lights off; then .\awctl kbd on (or a level number)
```

If `awctl kbd` says "not supported", AwLite leaves the lights alone during Stealth and hides the
**Keyboard light** submenu.

If `watch` prints an event when you press the G-key, put that hex (or its first few bytes) in
`AwLite.ini` as `GKeyEvent=`. If the mode also changes by itself when you press it, the firmware already
handles the key, so leave `GKeyEvent` empty (AwLite will just follow along).

Then start `AwLite.exe` and tick **Start with Windows** in its menu. That creates a scheduled task that
starts it elevated at logon, with no UAC prompt, on battery too.

## Settings

`AwLite.ini` sits next to the exe and is created on first start. Edit it from the tray menu:
hotkeys (`CycleHotkey`, `GModeHotkey`), `CycleModes`, `GKeyEvent`, `AcMode` / `BatteryMode`,
`ReapplyOnResume`, `ApplyLastModeOnStart`, `Notify`, `PerformanceKey`, `LightsOffInStealth`, `SensorsInTooltip`.
Log: `AwLite.log`. Its startup lines show what the keyboard-backlight probe and the sensor list found.

## Automatic switching

AwLite picks a mode from the power source and whether a game is running. It acts only when one of
those changes, so a mode you choose by hand stays until the next change.

| | Battery | USB-C / weak charger | Full charger (180 W) |
|---|---|---|---|
| Normal | `BatteryMode=quiet` | `UsbCMode=balanced` | `AcMode=balanced` |
| Game running | `GameModeBattery=` (keep) | `GameModeUsbC=balanced` | `GameModeAc=performance` |

AwLite acts on a plug or unplug only after the power source has stayed the same for `PowerSettleSeconds` (15). USB-C chargers often connect and disconnect a few times while negotiating. A charger rated below `FullPowerWatts` (150) counts as weak. AwLite reads the rating from the firmware
(`PowerInformation` below). It reads the power again 3 s and 10 s after a plug event, because USB-C
negotiates after you plug in. With `AutoScanGames=true` (default), AwLite discovers your installed game
library folders (Steam, XboxGames, Epic, GOG, Battle.net, Ubisoft, EA, Riot, plus any extra paths in
`GameFolders`) and detects running games by executable path — like AWCC, without false-triggering on
fullscreen apps or overlays like Snipping Tool. You can also list processes in `GameProcesses`, exclude
specific ones with `IgnoreProcesses`, or enable the optional `DetectFullscreenGames=true` fallback. Check
what was found anytime with `awctl games`. Stealth pauses automatic switching. You can turn it off from
the tray menu (**Automatic switching**).

**Drain guard**: a game on a 100 W USB-C charger can draw more than the charger supplies, so the
battery drains while plugged in. On a limited charger AwLite checks root\WMI `BatteryStatus` every 5 s.
If the battery is still discharging after `DrainSeconds` (60), it switches to `DrainMode` (quiet), and
with `DrainBoostOff` it also switches off CPU turbo boost. Turbo boost is the active power plan's AC
"processor performance boost mode". AwLite saves the original value in `AwLite.boost` so it can always
put it back. Changing charger, unplugging or the game ending undoes both. The Alienware 15 DA15260 doesn't support `PowerInformation` (it
returns `0xFFFFFFFF`), so the charger's rating is unknown there. In that case AwLite treats any charger as
full power. If the battery drains by at least `DrainMinMilliwatts` for a total of `DrainSeconds` within the last `DrainWindowSeconds` (300), so short bursts add up, while plugged in,
AwLite treats that charger as limited until you unplug it.

G-Mode (171) works on the Alienware 15 DA15260 even though the firmware doesn't list it. Set
`ShowGMode=true` there.

## Optional extras (off by default)

There's no battery charge limit. On the Alienware 15 DA15260 the BIOS lists the charge-mode tokens
only as unusable placeholders (location `0xFFFF`), and importing Dell's `DellBIOSProvider` PowerShell
module froze the machine until it rebooted. **Don't load that module on this laptop.**

- **Keyboard light timeout**: `KeyboardTimeout=30s` / `5m` / `never`, and `KeyboardTimeoutAc` if the
  keyboard has a separate AC timeout (token 0x0451). CLI: `awctl kbd timeout 5m [ac]`.
- **Refresh rate on battery**: `BatteryRefreshRate=60` (or `lowest`) lowers the main display's refresh
  rate when you unplug and restores it when you plug back in. The saved rate is in `AwLite.hz`.

## Living alongside AWCC

To pause AWCC without uninstalling it, tick **Pause AWCC** in the tray menu or run `awctl awcc off`.
Every AWCC process is started by the Dell TechHub service (`DellTechHub`), so pausing sets that service
to Disabled, stops it, and ends any AWCC process left over. Untick the menu item or run `awctl awcc on`
to set it back to Automatic and start it. While paused, the SupportAssist / Dell Update agents that
TechHub hosts are also off.

AWCC's background services also set modes, for example on power events, and can override AwLite. Once
AwLite works, uninstall the Alienware Command Center app (keep the Dell drivers and BIOS) or disable its
startup.

## How it works

Recovered from AWCC's `OCControl.Service.Common.dll` (`Thermal` class). Each call takes a UInt32
`arg2 = (argument << 8) | op` and returns `argr`, where `0xFFFFFFFF` means failure.

| Method | op | Meaning |
|---|---|---|
| `Thermal_Control` | 1 | activate mode `argument` (returns 0 on success) |
| `Thermal_Information` | 2 | entry counts, one per byte |
| `Thermal_Information` | 3 | id of entry #`argument` (fans 50-99, modes 150-199) |
| `Thermal_Information` | 4 | temperature (°C) of sensor id `argument` (Linux alienware-wmi) |
| `Thermal_Information` | 5 | RPM of fan id `argument` (Linux alienware-wmi) |
| `Thermal_Information` | 6 | fan speed percentage (0–100) of fan id `argument` (AWCC `GetFanRPMPercent`) |
| `Thermal_Information` | 10 | default mode |
| `PowerInformation` | 1 | number of power adapters (OCControl.Service.Common `PowerInformation`) |
| `PowerInformation` | 2 | power rating of adapter #`argument` |
| `PowerInformation` | 4 | adapter status (AWCC's "undersized adapter" input) |
| `Thermal_Information` | 11 | current mode (from the Linux alienware-wmi driver; AWCC doesn't use it) |

Mode ids: Quiet 150, Balanced 151, Performance 152, Full Speed 153; USTT Balanced 160,
Performance 161, Cool 162, Quiet 163, Full Speed 164, Battery Saver 165; G-Mode 171.

Firmware key events arrive as WMI `BIOSEvent` (`root\WMI`), whose payload is `Data` (`byte[]`) or
`Data.Bytes` (128 bytes). Resume after sleep uses `PowerRegisterSuspendResumeNotification` so
`ReapplyOnResume` works on Windows 11 Modern Standby (S0ix) as well as S3 sleep.

The **Stealth key** is not a firmware event but an ordinary keypress, read via raw input
(`AWCC.RawInputManager.dll` and `GameModeServicePlugin.RawInputHandler`). It arrives as VK `0x83` (F20),
or as VK `0xFF` with scan code `0x12` on some models. Only key-down counts, and a press within 200 ms of
left-Win is ignored. Stealth on applies the first supported of USTT Quiet (163) or Quiet (150); Stealth
off restores the previous mode (`OCControl.Service.Thermal` `ActivateStealthMode`). AWCC's "High
Performance" key is VK `0x80` (F17). AwLite uses it to toggle G-Mode, or Performance on machines
without G-Mode, and to switch back on a second press (`PerformanceKey=true`).

AWCC also turns the lighting off in Stealth. This laptop has no USB AlienFX controller (no VID `187C`
device), so AwLite uses Dell's SMBIOS calling interface over WMI. That is the same interface Linux's
`dell-smbios-wmi` / `dell-laptop` use, present here as `root\WMI` `BFn.DoBFn`
(GUID `A80593CE-…`), with its buffer size taken from the `WMI_Query` descriptor (GUID `8D9DDCBC-…`).
The keyboard backlight is class 4 / select 11: `input[0]` = 0 for info, 1 to get the state, 2 to set it.
When Stealth turns on, AwLite saves the state word for word (in `AwLite.kbd`) and sets the level to 0, or
the mode to off on keyboards without levels. It writes the saved state back when Stealth ends, unless
you've already turned the light back on. Confirmed working on the Alienware 15 DA15260 (2 brightness
levels, trigger mode, battery auto-off timeout). On models whose lighting isn't exposed here, the call
reports "not supported" and nothing changes.
