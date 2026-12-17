# Maintainers & Architecture Guide

This document records all empirical findings, Windows/Elliptic Labs internals, architectural decisions, and extension guidelines for **Prescience**, written so future maintainers or coding agents can resume development without re-investigating the platform.

---

## 1. Hardware & Platform Context

- **Tested Device:** Lenovo ThinkPad T14 Gen 4 (Windows 11, Italian OS locale)
- **Presence Sensor Stack:** Elliptic Labs ultrasonic/AI Virtual Lock Sensor
  - Service 1: `EllipticHPDService` (launches `EllipticHPDDaemon`)
  - Service 2: `EllipticVLS` (`VirtualLockSensor.exe`)
- **Non-English Locale Note:** On non-English Windows (e.g., Italian `"Nessuna."` instead of `"None."`), `powercfg /requests` localizes section empty-state text, while section headers (`DISPLAY:`, `SYSTEM:`) and `[PROCESS]` prefixes remain in English. Parsing in `PrescienceConfig.cs` intentionally only inspects `[PROCESS]` lines under `DISPLAY:`.

---

## 2. Key Technical Findings

### A. Why Presence Lock Fails When Sleep Is "Never"
Even when Lenovo Commercial Vantage / Windows presence settings are enabled, `VirtualLockSensor.exe` checks:
- `AllowLeaveWhenSystemTimerDisabled` under `UserSettings\{PluggedIn,OnBattery}`.
- Default value is `0`. When AC (or DC) power plan Sleep timeout is set to `"Never"`, `VirtualLockSensor.exe` suppresses presence locking when `AllowLeaveWhenSystemTimerDisabled == 0`.
- Setting `AllowLeaveWhenSystemTimerDisabled = 1` enables presence dim & lock regardless of the OS sleep timeout.

### B. Dual Registry Mirroring Requirement (`SOFTWARE` + `Services`)
`EllipticVLS` stores configuration in **two** HKLM locations:
1. `HKLM\SOFTWARE\Elliptic Labs\Virtual Lock Sensor\`
   - `UserSettings\PluggedIn` (`LockScreenTimeout`, `AllowLeaveWhenSystemTimerDisabled`, `EnableWithExternalMonitor`, `EnableWithDisplayRequired`, `Enable`, `EnableAlwaysRequireSignIn`)
   - `UserSettings\OnBattery` (same keys)
   - `SystemSettings\PluggedIn` (`DimDuration`, `ResetOsIdleTimer`)
   - `SystemSettings\OnBattery` (`DimDuration`, `ResetOsIdleTimer`)
   - `SystemSettings` (`DebugMode`, `LockAfterDisplayOff`, `OutputDirectory`, `SleepAfterDisplayOff`)
2. `HKLM\SYSTEM\CurrentControlSet\Services\EllipticVLS\` (mirrors `UserSettings\*` and `SystemSettings\*`).

**Crucial:** Changes must be written to **both** trees and the `EllipticVLS` Windows service must be restarted (`ServiceController.Stop()` / `Start()`) for `VirtualLockSensor.exe` to reload them. `PrescienceConfig.WriteDwordBoth()` handles both keys atomically before restarting `EllipticVLS`.

### C. Apps Holding `DISPLAY` Requests Block Presence Lock
`VirtualLockSensor.exe` has `EnableWithDisplayRequired = 0` by default. Any application holding a `DISPLAY` power request (visible via `powercfg /requests` — notably Electron apps such as `Antigravity.exe`) prevents `EllipticVLS` from dimming/locking.
- **Fix for apps that should NOT block lock:** `powercfg /requestsoverride PROCESS "<exe>" DISPLAY`.
- **Listing active overrides:** `powercfg /requestsoverride` prints them under `[PROCESS]`.
- **Removing an override:** `powercfg /requestsoverride PROCESS "<exe>"`.

### D. Using `ES_DISPLAY_REQUIRED` to Deliberately Pause Auto-Lock
`EllipticVLS` has no built-in process blocklist registry key. However, verified via `CallNtPowerInformation(SystemExecutionState=16)`:
- Calling `SetThreadExecutionState(ES_CONTINUOUS | ES_DISPLAY_REQUIRED)` (`0x80000002`) from a **non-elevated** user-session process sets bit `0x2` in Windows `SystemExecutionState`.
- Calling `SetThreadExecutionState(ES_CONTINUOUS)` (`0x80000000`) immediately clears bit `0x2`.
- Because `EllipticHPDService` and `EllipticVLS` (`EnableWithDisplayRequired = 0`) both honor `ES_DISPLAY_REQUIRED`, `PrescienceDaemon.exe` can cleanly pause and resume presence auto-lock from the user's normal session without needing UAC/admin privileges at runtime.

### E. Why `EllipticVLS`'s Native `EnableWithExternalMonitor = 0` Is Incomplete
Setting `EnableWithExternalMonitor = 0` in `EllipticVLS` only disables auto-lock when Windows reports multiple logical monitors (`Screen.AllScreens.Length > 1`). When an external HDMI/DisplayPort monitor is connected in **Duplicate/Mirror** or **Second Screen Only** mode, `Screen.AllScreens.Length` is `1` (`\\.\DISPLAY13`), so `VirtualLockSensor.exe` still dims and locks.
- **Solution in `PrescienceDaemon.cs`:** Check `Screen.AllScreens.Length > 1` first, then fall back to `QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS)` in `user32.dll`. If any active path has an `outputTechnology` other than internal panel types:
  - `0x80000000` (`D3DKMDT_VOT_INTERNAL`)
  - `6` (`LVDS`)
  - `11` (`DISPLAYPORT_EMBEDDED`)
  - `13` (`UDI_EMBEDDED`)
  an external monitor is active, and when `EnableWithExternalMonitor == 0` in HKLM, `PrescienceDaemon.exe` holds `ES_CONTINUOUS | ES_DISPLAY_REQUIRED`.

### F. Lid-Close Lock Without Sleep or Console Flash
- On startup (unless `--skip-power-config`), `PrescienceDaemon.exe` runs `powercfg.exe` with `CreateNoWindow = true` to set `LIDACTION = 0` ("Do nothing") on both AC and DC for `SCHEME_CURRENT`.
- Compiled with `/target:winexe`, `PrescienceMonitor` inherits `NativeWindow`, calls `RegisterPowerSettingNotification(Handle, ref GUID_LIDSWITCH_STATE_CHANGE, DEVICE_NOTIFY_WINDOW_HANDLE)`, handles `WM_POWERBROADCAST` (`0x0218`) / `PBT_POWERSETTINGCHANGE` (`0x8013`), and calls `LockWorkStation()` on `Open -> Closed` (`previous != 0 && state == 0`).
- Wait on initial startup state (`!_lastState.HasValue`) avoids locking if the daemon launches while the lid is already closed.

---

## 3. Architecture & Data Flow

```text
+------------------------------+        HKLM\SOFTWARE\Elliptic Labs\Virtual Lock Sensor
|  PrescienceConfig.exe (UAC)  | -----> HKLM\SYSTEM\CurrentControlSet\Services\EllipticVLS
|  WinForms GUI                | -----> powercfg /requestsoverride PROCESS <exe> DISPLAY
|  (run on demand to configure)| -----> C:\ProgramData\Prescience\disable_autolock_apps.txt
+------------------------------+                         |
               |                                         | (polled every 5s via LastWriteTimeUtc)
               v (restarts service on Save All)          v
+------------------------------+        +-----------------------------------+
|      EllipticVLS Service     | <===== |  PrescienceDaemon.exe (Startup)   |
|  (VirtualLockSensor.exe)     | paused |  - Reads blocklist & HKLM ext flag|
+------------------------------+  when  |  - Polls processes & QueryDisplay |
                                  0x2   |  - Holds ES_DISPLAY_REQUIRED      |
                                  set   |  - Locks via LockWorkStation()    |
                                        +-----------------------------------+
```

### Privilege & Storage Split
- **`PrescienceConfig.exe`** uses `src/PrescienceConfig.manifest` (`requireAdministrator`) because writing to `HKLM`, restarting `EllipticVLS`, running `powercfg /requestsoverride`, and creating files under `C:\ProgramData\` require elevation.
- **`C:\ProgramData\Prescience\disable_autolock_apps.txt`** is readable by non-elevated users, allowing `PrescienceDaemon.exe` to run unprivileged in `shell:startup`. Both tools include a read fallback to the legacy path `C:\ProgramData\PresenceLockConfig\disable_autolock_apps.txt`.

---

## 4. Repository & Symbol Map

```text
prescience/
├── .github/workflows/build.yml   # GitHub Actions: builds on push to master & uploads artifacts
├── .gitignore                    # Excludes build/, *.exe, *.pdb, *.log, traces, IDE dirs
├── build.ps1                     # Local & CI build/install script using .NET 4 csc.exe
├── README.md                     # User-facing overview, build, and CLI instructions
├── MAINTAINERS.md                # This technical reference
└── src/
    ├── PrescienceDaemon.cs       # Namespace Prescience.Daemon: Program, PrescienceMonitor
    ├── PrescienceConfig.cs       # Namespace Prescience.Config: Program, MainForm
    └── PrescienceConfig.manifest # UAC requireAdministrator + Win10/11 compatibility manifest
```

Key entry points and methods:
- `Prescience.Daemon.Program.Main`: Parses `--dry-run`, `--skip-power-config`, `--log <path>`; acquires `Local\PrescienceDaemon_Mutex`; calls `ConfigurePowerPlan`; runs WinForms message loop (`Application.Run()`).
- `Prescience.Daemon.PrescienceMonitor.EvaluateAutoLockSuppression`: Timer callback (5000 ms) checking `_blocklistApps` and `(IsDisableOnExternalMonitorEnabled() && HasExternalMonitorConnected())`, toggling `SetThreadExecutionState`.
- `Prescience.Daemon.PrescienceMonitor.HandlePowerSettingChange`: Handles `GUID_LIDSWITCH_STATE_CHANGE` transitions and locks workstation.
- `Prescience.Config.MainForm.LoadState` / `SaveAllAndRestart`: Reads/writes `LockScreenTimeout`, `DimDuration`, `AllowLeaveWhenSystemTimerDisabled`, `EnableWithExternalMonitor`, syncs `disable_autolock_apps.txt`, and restarts `EllipticVLS`.

---

## 5. How to Add New Features

1. **Adding a new EllipticVLS registry toggle:**
   - Verify the key exists in `HKLM\SOFTWARE\Elliptic Labs\Virtual Lock Sensor\{UserSettings,SystemSettings}\{PluggedIn,OnBattery}`.
   - Add a `CheckBox` or `NumericUpDown` in `PrescienceConfig.cs` (`BuildUi()`), load it in `LoadState()`, and persist it in `SaveAllAndRestart()` using `WriteDwordBoth(...)`.

2. **Adding a new runtime auto-lock suppression condition (battery level, full-screen app, VPN, Wi-Fi SSID, etc.):**
   - Implement the check in `PrescienceMonitor` (`src/PrescienceDaemon.cs`) and combine it into `shouldHold` inside `EvaluateAutoLockSuppression()`.
   - If the feature needs configuration, store user-readable config in `C:\ProgramData\Prescience\` (written by `PrescienceConfig.cs`) or HKLM `SOFTWARE\Elliptic Labs\...` (readable without elevation).
   - Keep polling intervals conservative (5s is plenty) and wrap external/Win32 queries in `try/catch` so transient errors never crash the daemon.
   - If a new .NET assembly is needed (e.g., `System.Management.dll`), add `/reference:...` to **both** compilation commands in `build.ps1` as needed so local builds and GitHub Actions stay in sync.

3. **Updating the UI or Build:**
   - Remember `PresenceLockConfig` / `PrescienceConfig` targets .NET Framework 4 `csc.exe` (`C# 5` language syntax — avoid C# 6+ syntax like `$""` string interpolation, `?.`, `nameof()`, or expression-bodied members so `.NET Framework 4\csc.exe` compiles cleanly out of the box on both local Windows and `windows-latest` runners).

---

## 6. Known Caveats & Future Improvements

- **Ephemeral shell job objects:** Launching `PrescienceDaemon.exe` via `Start-Process` inside certain automation shells/subprocesses causes Windows Job Objects to terminate the child daemon when the parent shell exits. Running `.\build.ps1 -InstallDaemon` from an interactive PowerShell terminal or Explorer (or rebooting / signing in via `shell:startup`) keeps it alive persistently.
- **Potential enhancements:**
  - Optional checkbox/config to enable or disable lid-close locking independently of presence rules.
  - Optional system tray icon (`NotifyIcon`) with status ("Paused: app / external monitor" vs "Active") and quick pause toggle.
  - Reacting to `WM_DISPLAYCHANGE` / `WM_DEVICECHANGE` in `WndProc` in addition to the 5s timer for instant external-monitor plug/unplug response.
  - GitHub Releases publishing in `.github/workflows/build.yml` on version tags (`v*`).
