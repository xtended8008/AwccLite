# AwccLite

[![CI](https://github.com/xtended8008/AwccLite/actions/workflows/ci.yml/badge.svg)](https://github.com/xtended8008/AwccLite/actions/workflows/ci.yml)

A small replacement for the parts of Alienware Command Center (AWCC) most people use: switching
thermal modes, the Stealth and Performance keys, and picking a mode automatically for your power source
and for games. It has no dependencies and talks straight to the laptop firmware over WMI.

| File | What it is |
|---|---|
| `AwLite.exe` (~95 KB) | Tray app: shows the current mode, handles the keys, switches modes automatically. |
| `awctl.exe` (~75 KB) | Command-line tool: the same firmware calls, plus diagnostics. |

> **Tested on one machine only:** Alienware 15 DA15260 (SKU `0E55`), Windows 11. Other Alienware
> models with the AWCC WMI interface should work, but they haven't been tested. Run the
> [first-run checks](#3-first-run-checks) before you rely on it.

## Contents

1. [Requirements](#1-requirements)
2. [Install](#2-install): [download a release](#option-a-download-a-release) or [build from source](#option-b-build-from-source)
3. [First-run checks](#3-first-run-checks)
4. [Using the tray app](#4-using-the-tray-app)
5. [Automatic switching](#5-automatic-switching) and the [drain guard](#drain-guard)
6. [Settings reference](#6-settings-reference)
7. [awctl reference](#7-awctl-reference)
8. [Living alongside AWCC](#8-living-alongside-awcc)
9. [Files AwLite writes](#9-files-awlite-writes)
10. [Uninstall](#10-uninstall)
11. [How it works](#11-how-it-works)

## 1. Requirements

- **Windows 10 or 11, 64-bit**, on an Alienware laptop whose firmware exposes the `AWCCWmiMethodFunction`
  WMI class. Check from an elevated PowerShell:

  ```powershell
  Get-CimInstance -Namespace root\WMI -ClassName AWCCWmiMethodFunction
  ```

  If this prints an instance, the firmware interface is there. If it reports "Invalid class" or
  "Not found", AwLite can't control this machine.
- **Administrator rights to run it.** The firmware interface is admin-only. You don't need admin
  rights to build.
- **To build:** nothing extra. Windows already includes the .NET Framework 4.x C# compiler (`csc.exe`).
  You don't need a .NET SDK, Visual Studio or NuGet.

## 2. Install

Both options put the two exes in `%LOCALAPPDATA%\AwLite`
(`C:\Users\<you>\AppData\Local\AwLite`). The settings and log files are created in the same folder.

### Option A: download a release

1. Open [Releases](https://github.com/xtended8008/AwccLite/releases) and download
   `AwccLite-<version>-win-x64.zip` and `SHA256SUMS.txt`.
2. Verify the download in PowerShell, from your Downloads folder:

   ```powershell
   (Get-FileHash .\AwccLite-<version>-win-x64.zip -Algorithm SHA256).Hash.ToLower()
   ```

   The hash must match the zip's line in `SHA256SUMS.txt`.
3. Unblock the zip, then extract it into the install folder:

   ```powershell
   Unblock-File .\AwccLite-<version>-win-x64.zip
   Expand-Archive .\AwccLite-<version>-win-x64.zip -DestinationPath $env:LOCALAPPDATA\AwLite -Force
   ```

   The exes aren't code-signed. Without `Unblock-File`, SmartScreen shows "Windows protected your PC"
   (choose **More info → Run anyway**), and the UAC prompt names the publisher as **Unknown**.

A release can be older than `main`. To get the latest changes, build from source.

### Option B: build from source

**From Windows (PowerShell 5.1 or 7):**

1. Check that the compiler is present. This must print `True`:

   ```powershell
   Test-Path "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
   ```

2. Get the source, using either of these:

   ```powershell
   git clone https://github.com/xtended8008/AwccLite.git
   cd AwccLite
   ```

   or download **Code → Download ZIP** on GitHub, extract it and `cd` into the extracted folder.

3. Build and install. A normal, non-elevated PowerShell is fine:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Install
   ```

   - `-ExecutionPolicy Bypass` applies to this one command only. It's needed because Windows blocks
     unsigned scripts by default.
   - Leave out `-Install` to build without copying. The exes are then only in `.\dist\`.
   - Add `-WarningsAsErrors` to fail on compiler warnings, as CI does.

   A successful build prints exactly these lines, with no compiler messages before them:

   ```text
   Built <repo>\dist\AwLite.exe and <repo>\dist\awctl.exe
   Installed to C:\Users\<you>\AppData\Local\AwLite
   ```

**From WSL** (Windows mounted at `/mnt/c`):

```bash
git clone https://github.com/xtended8008/AwccLite.git
cd AwccLite
./build.sh
```

`build.sh` copies `src/` to `%LOCALAPPDATA%\AwLite\build` and compiles there, because `csc.exe` can't
read `\\wsl$` paths reliably. It then writes `dist/AwLite.exe` and `dist/awctl.exe` and installs both.
It always installs; there's no build-only switch.

**If the install step fails:** AwLite is probably running, and it locks its own exe. Exit it from the
tray (**Exit**) and run the build again. AwLite runs elevated, so a normal `taskkill` can't stop it.

**What the build runs:** both scripts compile with the same flags, shown below. If you add a source
file, add it to both scripts.

```text
csc /nologo /optimize+ /warn:4 /r:System.Management.dll /r:System.Drawing.dll /r:System.ServiceProcess.dll
    /target:winexe /out:AwLite.exe /win32manifest:AwLite.manifest /r:System.Windows.Forms.dll
    Awcc.cs AwccServices.cs DellSmbios.cs SmbiosTokens.cs Display.cs Power.cs Modes.cs Config.cs Tray.cs

csc /nologo /optimize+ /warn:4 /r:System.Management.dll /r:System.Drawing.dll /r:System.ServiceProcess.dll
    /target:exe /out:awctl.exe /win32manifest:awctl.manifest
    Awcc.cs AwccServices.cs DellSmbios.cs SmbiosTokens.cs Power.cs Modes.cs Config.cs Cli.cs
```

The source must stay **C# 5**, because that's the language version this compiler supports. These
aren't available: `$"..."`, `?.`, `nameof`, `=>` members, `out var`, tuples or pattern matching. See
[`AGENTS.md`](AGENTS.md) for the full contributor notes.

## 3. First-run checks

Open an **elevated** PowerShell (Run as administrator) and run:

```powershell
cd $env:LOCALAPPDATA\AwLite
.\awctl status            # model, supported modes, and whether the current mode can be read
.\awctl set performance   # try a switch...
.\awctl get               # ...and confirm it took
.\awctl sensors           # temperatures and fan RPM (-w keeps refreshing)
.\awctl kbd               # read-only: is the keyboard backlight exposed?
.\awctl games             # game folders found and any game running now
```

| If you see | It means |
|---|---|
| `awctl` exits with code 5 and an admin message | The terminal isn't elevated. |
| `kbd` says "not supported" | AwLite won't touch the lights during Stealth and hides the **Keyboard light** menu. |
| Fans at 0 RPM in Balanced or Quiet | Normal: the fans stop at idle in those modes. |
| A mode missing from `status` that you know exists (e.g. G-Mode) | Set `ShowGMode=true`. The DA15260 supports G-Mode without listing it. |

**G-key (optional):** run `.\awctl watch` and press the G-key. If a line of hex appears, copy it, or
just its first few bytes, into `GKeyEvent=` in `AwLite.ini`. If the mode changes by itself when you
press the key, the firmware already handles it, so leave `GKeyEvent` empty.

Then start `AwLite.exe` and tick **Start with Windows** in its menu. That creates a scheduled task
called `AwLite`, which starts AwLite elevated when you sign in. It shows no UAC prompt, runs on battery
too and has no time limit.

## 4. Using the tray app

The tray icon shows a letter for the current mode:

| Letter | Mode |
|---|---|
| `Q` | Quiet |
| `B` | Balanced |
| `P` | Performance |
| `F` | Full Speed |
| `G` | G-Mode |
| `S` | Stealth |

Hover over the icon to see temperatures and fan speeds.

| Input | Action |
|---|---|
| **Stealth key** (VK `0x83` / F20) | Switches Stealth on: Quiet mode and keyboard light off. Press again to restore the previous mode and light. |
| **Performance key** (VK `0x80` / F17) | Toggles G-Mode, or Performance on machines without G-Mode. |
| `Ctrl+Alt+F12` | Cycles through `CycleModes`. |
| Tray menu | Lets you pick a mode, Stealth, **Keyboard light**, **Automatic switching**, **Pause AWCC**, **Start with Windows**, **Edit config**, **Reload config**, **Open log** or **Exit**. |

After editing `AwLite.ini`, choose **Reload config**. You don't need to restart AwLite.

## 5. Automatic switching

AwLite picks a mode from the power source and whether a game is running. It acts only when one of
those changes, so a mode you choose by hand stays until the next change. Stealth pauses automatic
switching. To turn it off completely, untick **Automatic switching**.

| | Battery | Weak charger (e.g. 100 W USB-C) | Full charger (e.g. 180 W) |
|---|---|---|---|
| **Normal** | `BatteryMode=quiet` | `UsbCMode=balanced` | `AcMode=balanced` |
| **Game running** | `GameModeBattery=` (empty: keep `BatteryMode`) | `GameModeUsbC=balanced` | `GameModeAc=performance` |

- **Plug and unplug:** AwLite acts only after the power source has stayed the same for
  `PowerSettleSeconds` (15 s). USB-C chargers often connect and disconnect several times while they
  negotiate. On the DA15260 the 100 W charger did that 4 times in 36 s.
- **Weak or full charger:** a charger rated below `FullPowerWatts` (150) is weak. The rating comes from
  the firmware (`PowerInformation`). If the firmware doesn't report it, as on the DA15260, every charger
  starts as "full" until the [drain guard](#drain-guard) shows it can't keep up.
- **Games:** with `AutoScanGames=true`, AwLite finds your game library folders (Steam, Xbox, Epic, GOG,
  Battle.net, Ubisoft, EA and Riot) and treats any running exe inside them as a game. Launchers and helper
  exes are excluded. To change what counts:
  - add folders with `GameFolders`;
  - name processes with `GameProcesses`;
  - exclude processes with `IgnoreProcesses`;
  - set `DetectFullscreenGames=true` to treat any fullscreen app as a game.

  Run `awctl games` to see what was found.

### Drain guard

A game on a 100 W USB-C charger can draw more power than the charger supplies, so the battery drains
even though it's plugged in. While a charger is weak or unrated, AwLite reads
`root\WMI BatteryStatus` every 5 s:

1. Any reading of at least `DrainMinMilliwatts` (3000 mW) counts as draining.
2. Games drain in bursts, so AwLite adds up the draining time across the last `DrainWindowSeconds`
   (300 s). The time doesn't have to be continuous.
3. When the total reaches `DrainSeconds` (60 s), AwLite:
   - treats an unrated charger as **weak** until you unplug it, so the `UsbC*` modes apply;
   - switches to `DrainMode` (quiet);
   - with `DrainBoostOff=true`, switches off CPU turbo boost. AwLite changes the active power plan's
     AC "Processor performance boost mode" and saves the old value in `AwLite.boost`;
   - shows a notification.
4. Unplugging, changing charger or the game ending undoes all of this. Exiting AwLite restores turbo
   boost.

## 6. Settings reference

AwLite creates `AwLite.ini` next to the exe the first time it starts. Each setting has a comment there.
Use **Edit config** and then **Reload config** to change them. A key missing from an older ini uses the
default shown here.

| Setting | Default | Meaning |
|---|---|---|
| `CycleHotkey` | `Ctrl+Alt+F12` | Global hotkey that cycles `CycleModes`. Empty = off. |
| `StealthKey` | `true` | React to the Stealth key. |
| `LightsOffInStealth` | `true` | Turn the keyboard light off during Stealth and restore it afterwards. |
| `PerformanceKey` | `true` | React to the Performance key (G-Mode or Performance toggle). |
| `StealthHotkey` / `GModeHotkey` | empty | Extra global hotkeys, e.g. `Ctrl+Alt+S`. |
| `CycleModes` | empty | Modes to cycle, comma-separated names or ids. Empty = all except G-Mode. |
| `ShowGMode` | `auto` | Show G-Mode: `auto` (if the firmware lists it), `true` or `false`. |
| `GKeyEvent` | empty | Hex prefix of the G-key `BIOSEvent` (see `awctl watch`). |
| `AutoSwitch` | `true` | Automatic switching on or off. |
| `PowerSettleSeconds` | `15` | Seconds the power source must stay unchanged before AwLite acts on it. |
| `BatteryMode` / `UsbCMode` / `AcMode` | `quiet` / `balanced` / `balanced` | Mode per power source. Empty = don't switch. |
| `FullPowerWatts` | `150` | A charger rated below this is weak. |
| `GameModeAc` / `GameModeUsbC` / `GameModeBattery` | `performance` / `balanced` / empty | Mode while a game runs. Empty = keep the power-source mode. |
| `DrainGuard` | `true` | Drain guard on or off. |
| `DrainMode` | `quiet` | Mode the drain guard switches to. |
| `DrainBoostOff` | `true` | Also switch off CPU turbo boost. |
| `DrainSeconds` | `60` | Draining time needed to trigger. |
| `DrainWindowSeconds` | `300` | Window that draining time is added up over. |
| `DrainMinMilliwatts` | `3000` | Smaller drains are ignored. |
| `AutoScanGames` | `true` | Find game library folders automatically. |
| `GameFolders` | empty | Extra game folders, comma-separated, e.g. `D:\Games`. |
| `GameProcesses` | empty | Process names that always count as games. |
| `IgnoreProcesses` | empty | Process names that never count, e.g. `obs64`. |
| `DetectFullscreenGames` | `false` | Treat any fullscreen app (outside `C:\Windows\`) as a game. |
| `ReapplyOnResume` | `true` | Re-apply the mode after sleep, including Modern Standby. |
| `ApplyLastModeOnStart` | `true` | Apply the last-used mode when AwLite starts. |
| `Notify` | `true` | Show a notification when the mode changes. |
| `SensorsInTooltip` | `true` | Temperatures and fan speeds in the tooltip. |
| `KeyboardTimeout` / `KeyboardTimeoutAc` | empty (off) | Keyboard light auto-off, e.g. `30s`, `5m` or `never`. `Ac` only works if the firmware keeps a separate AC timeout. |
| `BatteryRefreshRate` | empty (off) | Screen refresh rate on battery: a number (e.g. `60`) or `lowest`. Restored when you plug in. |

There's no battery charge limit setting. On the DA15260 the BIOS charge-mode tokens are unusable
placeholders (location `0xFFFF`). **Don't import Dell's `DellBIOSProvider` PowerShell module to work
around this.** On the DA15260 it froze the laptop until it rebooted.

## 7. awctl reference

Run from an **elevated** terminal. Without admin rights, `awctl` exits with code 5.

| Command | What it does |
|---|---|
| `awctl status` | Model, current and default mode, supported modes. |
| `awctl set <mode>` | Switch mode, by name (`quiet`, `balanced`, `performance`, `g-mode`, …) or id. |
| `awctl get` | Print the current mode, if the firmware reports it. |
| `awctl watch` | Print firmware events (`BIOSEvent`) as they arrive. Stop with Ctrl+C. |
| `awctl sensors [-w]` | Fan RPM and temperatures. `-w` refreshes every 2 s. |
| `awctl kbd` | Keyboard backlight info and state (read-only). |
| `awctl kbd off\|on\|<n>` | Backlight off, on (maximum level) or level `n`. |
| `awctl kbd timeout <t> [ac]` | Keyboard light auto-off: `30s`, `5m` or `never`. `ac` sets the AC timeout. |
| `awctl awcc [off\|on]` | Show, pause or resume AWCC (the Dell TechHub service). |
| `awctl games` | Game folders found and any game running now. Doesn't need admin. |
| `awctl power` | Power source and charger rating (`PowerInformation`). |
| `awctl token <id>...` | Raw read of Dell BIOS tokens (hex ids), for diagnostics. |
| `awctl info <op> [arg]` | Raw read-only `Thermal_Information` call; prints the result in hex. |
| `awctl help` | Usage. |

## 8. Living alongside AWCC

AWCC's background services also set modes, for example on power events, and can override AwLite.

- **Pause AWCC** (tray) or `awctl awcc off`: sets the Dell TechHub service (`DellTechHub`), which starts
  every AWCC process, to Disabled, stops it and ends any leftover AWCC processes. SupportAssist and
  Dell Update agents hosted by TechHub stop too.
- **Resume:** untick **Pause AWCC** or run `awctl awcc on`. The service is set back to Automatic and
  started.
- **Permanent:** uninstall the *Alienware Command Center* app. Keep the Dell drivers and BIOS.

## 9. Files AwLite writes

All of these are in `%LOCALAPPDATA%\AwLite`:

| File | Contents |
|---|---|
| `AwLite.ini` | Your settings. |
| `AwLite.log` | Every action and decision; renamed to `AwLite.log.old` at 1 MB. Check here first when something seems wrong. |
| `AwLite.state` | Last mode, Stealth on or off, and the mode before Stealth. |
| `AwLite.kbd` | Keyboard light state saved during Stealth. |
| `AwLite.boost` | Original CPU boost value while the drain guard has it off. |
| `AwLite.hz` | Display and refresh rate saved while the battery refresh rate is applied. |

The last three files exist only while a change is in effect. If AwLite crashes, it uses them to put
things back the next time it starts.

## 10. Uninstall

1. In the tray menu, untick **Start with Windows**. This deletes the `AwLite` scheduled task.
2. If you paused AWCC, untick **Pause AWCC**, or run `awctl awcc on` elevated.
3. Choose **Exit**. This restores CPU boost if the drain guard had it off.
4. Delete `%LOCALAPPDATA%\AwLite`.

## 11. How it works

### Thermal modes

These calls were recovered from AWCC's `OCControl.Service.Common.dll` (`Thermal` and `PowerInformation`
classes) and cross-checked with the Linux `alienware-wmi` driver. They are methods of `root\WMI`
`AWCCWmiMethodFunction`. Each method takes a UInt32 `arg2 = (argument << 8) | op` and returns `argr`;
`0xFFFFFFFF` means failure.

| Method | op | Meaning | Source |
|---|---|---|---|
| `Thermal_Control` | 1 | Activate mode `argument`; returns 0 on success. | AWCC |
| `Thermal_Information` | 2 | Entry counts, one per byte: `[0]` fans, `[1]` sensors, `[3]` modes. | AWCC |
| `Thermal_Information` | 3 | Id of entry #`argument` (fans 50–99, modes 150–199). | AWCC |
| `Thermal_Information` | 4 | Temperature (°C) of sensor id `argument`. | Linux |
| `Thermal_Information` | 5 | RPM of fan id `argument`. | Linux |
| `Thermal_Information` | 6 | Fan speed percent (0–100) of fan id `argument`. | AWCC `GetFanRPMPercent` |
| `Thermal_Information` | 10 | Default mode. | AWCC |
| `Thermal_Information` | 11 | Current mode. | Linux |
| `PowerInformation` | 1 / 2 / 4 | Adapter count, rating of adapter #`argument`, adapter status. Returns `0xFFFFFFFF` on the DA15260. | AWCC |

Mode ids:

| Group | Modes |
|---|---|
| Classic | Quiet 150, Balanced 151, Performance 152, Full Speed 153 |
| USTT | Balanced 160, Performance 161, Cool 162, Quiet 163, Full Speed 164, Battery Saver 165 |
| Other | G-Mode 171 |

### Keys

The Stealth and Performance keys are ordinary keypresses read through raw input, as in AWCC's
`GameModeServicePlugin.RawInputHandler`. They aren't firmware events:

- **Stealth** is VK `0x83` (F20), or VK `0xFF` with scan code `0x12` on some models.
  - Stealth on applies the first supported of USTT Quiet (163) and Quiet (150).
  - Stealth off restores the previous mode.
- **Performance** is VK `0x80` (F17).
- Only key-down counts, and a press within 200 ms of left-Win is ignored.

Other firmware events arrive as WMI `BIOSEvent` (`root\WMI`). Its payload is `Data` (`byte[]`) or
`Data.Bytes` (128 bytes).

### Keyboard backlight

The DA15260 has no USB AlienFX controller (no VID `187C` device). AwLite uses Dell's SMBIOS calling
interface over WMI instead, the same one the Linux `dell-smbios-wmi` and `dell-laptop` drivers use:

- It's exposed as `root\WMI BFn.DoBFn` (GUID `A80593CE-A997-11DA-B012-B622A1EF5492`).
- The buffer size comes from the `WMI_Query` descriptor (GUID `8D9DDCBC-…`).
- The keyboard backlight is class 4, select 11. `input[0]` is 0 for info, 1 to get the state and
  2 to set it.

On the DA15260 the keyboard has 2 brightness levels, trigger mode and a battery auto-off timeout. On
models where this isn't exposed, the call reports "not supported" and AwLite changes nothing.

### Sleep

Windows 11 laptops use Modern Standby (S0ix), where the usual .NET resume event doesn't fire. AwLite
registers with `PowerRegisterSuspendResumeNotification`, as AWCC does, and re-applies the mode 5 s after
resume.

## License

[MIT](LICENSE)
