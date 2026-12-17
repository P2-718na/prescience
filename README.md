# Prescience

> *"Prescience"* — a lightweight Windows toolkit to control ThinkPad presence-sensing and lid-close workstation auto-locking.

Prescience pairs two small, zero-dependency .NET Framework 4 Windows executables:

1. **`PrescienceDaemon.exe`** — A windowless background user-session daemon (`shell:startup`) that:
   - Locks Windows immediately (`LockWorkStation()`) when the laptop lid closes instead of putting the system to sleep (`LIDACTION = 0`).
   - Adds presence-based screen locking rules that Lenovo/Elliptic Labs' built-in Virtual Lock Sensor (`EllipticVLS`) misses:
     - Enables auto-lock when running on AC power.
     - Pauses auto-lock while any user-specified app is running.
     - Pauses auto-lock when an external monitor is connected (including Duplicate/Mirror and Second-Screen-Only settings).

2. **`PrescienceConfig.exe`** — An elevated WinForms configuration utility (`requireAdministrator`) for:
   - Editing `EllipticVLS` away lock timeouts (`LockScreenTimeout`) and dim durations (`DimDuration`) for Plugged In (AC) and On Battery (DC).
   - Allowing presence lock when Windows Sleep is set to `"Never"` (`AllowLeaveWhenSystemTimerDisabled`).
   - Toggling auto-lock suppression when an external monitor is connected (`EnableWithExternalMonitor`).
   - Managing `powercfg /requestsoverride PROCESS <exe> DISPLAY` entries so apps holding display wake requests (e.g. Electron apps) don't unintentionally block presence locking.
   - Managing the list of apps that pause auto-lock while running (`C:\ProgramData\Prescience\disable_autolock_apps.txt`).

---

## Requirements

- Windows 10 or Windows 11 (x64)
- .NET Framework 4.x (built into Windows; `csc.exe` under `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\`)
- For presence-sensing settings: Lenovo ThinkPad with **Elliptic Labs Virtual Lock Sensor** (`EllipticVLS` / `EllipticHPDService`)

---

## Building

No Visual Studio or SDK installation is required — everything compiles directly with Windows' built-in .NET Framework 4 C# compiler (`csc.exe`).

```powershell
# Compile both executables into .\build\
.\build.ps1
```

Outputs:
- `build\PrescienceDaemon.exe`
- `build\PrescienceConfig.exe`

### Installing & Managing the Startup Daemon

```powershell
# Build, remove any legacy LockOnLidClose.exe, copy PrescienceDaemon.exe to shell:startup, and start it
.\build.ps1 -InstallDaemon

# Build and install to shell:startup without starting immediately
.\build.ps1 -InstallDaemon -NoStart

# Stop PrescienceDaemon.exe and remove it from shell:startup
.\build.ps1 -UninstallDaemon
```

### Daemon CLI Flags

`PrescienceDaemon.exe` supports optional flags for testing/debugging:

```powershell
.\build\PrescienceDaemon.exe --dry-run --skip-power-config --log .\daemon.log
```

- `--dry-run`: Logs lid transitions without calling `LockWorkStation()`.
- `--skip-power-config`: Skips applying `powercfg` `LIDACTION = 0` on startup.
- `--log <path>`: Appends timestamped status and state transitions to `<path>`.

---

## Usage

1. Run `.\build.ps1 -InstallDaemon` once to build both binaries and register `PrescienceDaemon.exe` in `shell:startup`.
2. Launch `.\build\PrescienceConfig.exe` (accept the UAC prompt).
3. Adjust timings, checkboxes, and app lists as desired, then click **Save All & Restart Sensor**.

See [MAINTAINERS.md](MAINTAINERS.md) for architecture details, registry/sensor findings, and guidance on extending Prescience.
