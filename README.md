# <img src="assets/prescience.png" alt="Prescience icon" width="36" align="absmiddle" /> Prescience

> *"Prescience"* — a lightweight Windows toolkit to control ThinkPad presence-sensing and lid-close workstation auto-locking.

Prescience compiles into a single, zero-dependency .NET Framework 4 Windows executable (**`Prescience.exe`**) with two modes:

1. **Background Tray Daemon (`Prescience.exe` in `shell:startup`)** — Runs unprivileged in the user session with a system tray icon:
   - **Lid Closing:** Locks Windows immediately (`LockWorkStation()`) when the laptop lid closes instead of putting the system to sleep (`LIDACTION = 0`), with an option to skip locking when an external monitor is connected (clamshell mode).
   - **Presence Sensing:** Adds rules that Lenovo/Elliptic Labs' built-in Virtual Lock Sensor (`EllipticVLS`) misses:
     - Allows auto-lock when running on AC power and when Sleep is set to `"Never"`.
     - Pauses auto-lock while any user-specified app is running.
     - Pauses auto-lock when an external monitor is connected (including Duplicate/Mirror and Second-Screen-Only settings).
   - **Tray Icon:** Left-click or right-click to open the quick menu with **Open Configuration...**, **Pause Presence Auto-Lock**, **Pause Lid Auto-Lock**, live status, and **Exit**.

2. **Configuration Utility (`Prescience.exe --config`)** — Self-elevates via UAC (`runas`) and can run concurrently alongside the tray daemon, organized into **Presence Sensing** and **Lid Closing** sections:
   - **Presence Sensing:** Editing `EllipticVLS` away lock timeouts (`LockScreenTimeout`) and dim durations (`DimDuration`) for Plugged In (AC) and On Battery (DC); allowing presence lock when Sleep is `"Never"` (`AllowLeaveWhenSystemTimerDisabled`); toggling presence auto-lock suppression on external monitors (`EnableWithExternalMonitor`); managing `powercfg /requestsoverride PROCESS <exe> DISPLAY` entries; and managing `C:\ProgramData\Prescience\disable_autolock_apps.txt`.
   - **Lid Closing:** Toggling whether lid-close workstation locking is disabled when an external monitor is connected.

---

## Requirements

- Windows 10 or Windows 11 (x64)
- .NET Framework 4.x (built into Windows)
- For presence-sensing settings: Lenovo ThinkPad with **Elliptic Labs Virtual Lock Sensor** (`EllipticVLS` / `EllipticHPDService`)

---

## Installing

### Option 1: Download Prebuilt Release

1. Download `Prescience.exe` from the [GitHub Releases](https://github.com/P2-718na/prescience/releases) page.
2. Press `Win+R`, type `shell:startup`, and press Enter to open your Windows Startup folder.
   *(If upgrading from an older version, exit and delete any legacy `PrescienceDaemon.exe` or `LockOnLidClose.exe` from this folder.)*
3. Move `Prescience.exe` into the Startup folder and double-click it to start the tray daemon.

### Option 2: Build from Source

No Visual Studio or SDK installation is required — everything compiles directly with Windows' built-in .NET Framework 4 C# compiler (`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`).

```powershell
# Compile Prescience.exe into .\build\
.\build.ps1

# Build, remove any legacy PrescienceDaemon.exe / LockOnLidClose.exe, copy Prescience.exe to shell:startup, and start it
.\build.ps1 -InstallDaemon

# Build and install to shell:startup without starting immediately
.\build.ps1 -InstallDaemon -NoStart
```

Build output: `build\Prescience.exe`.

---

## Uninstalling

### Prebuilt Release

1. Right-click the **Prescience** icon in the system tray and click **Exit**.
2. Press `Win+R`, run `shell:startup`, and delete `Prescience.exe`.
3. *(Optional)* Remove saved app blocklists/settings by deleting `C:\ProgramData\Prescience\` and the `HKLM\SOFTWARE\Prescience` registry key.

### From Source

```powershell
# Stop Prescience.exe and remove it from shell:startup
.\build.ps1 -UninstallDaemon
```

---

## Usage

1. Start `Prescience.exe` (by rebooting or by double-clicking it).
2. Click the **Prescience** icon in the system tray to open the quick menu, then click **Open Configuration...** (or run `Prescience.exe --config`) and accept the UAC prompt.
3. Adjust timings, checkboxes, and app lists as desired, then click **Save All & Restart Sensor**.

### CLI Flags

`Prescience.exe` supports the following optional flags:

```powershell
# Open the configuration GUI directly (prompts for UAC if not already elevated)
.\build\Prescience.exe --config

# Run the daemon in dry-run test mode with logging
.\build\Prescience.exe --dry-run --skip-power-config --log .\daemon.log
```

- `--config`: Opens the configuration window (auto-elevates via UAC; if the daemon is already running and you launch `Prescience.exe` with no arguments, it also opens the configuration window).
- `--dry-run`: Logs lid transitions without calling `LockWorkStation()`.
- `--skip-power-config`: Skips applying `powercfg` `LIDACTION = 0` on startup.
- `--log <path>`: Appends timestamped status and state transitions to `<path>`.

---

## Documentation & License

- Architecture details, registry/sensor findings, and extension notes: [MAINTAINERS.md](MAINTAINERS.md)
- License: GNU Affero General Public License v3.0 (AGPL-3.0) — see [LICENSE](LICENSE).
