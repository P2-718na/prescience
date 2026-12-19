<#
.SYNOPSIS
    Builds Prescience.exe into .\build\, and optionally installs or uninstalls
    Prescience.exe in shell:startup.

.PARAMETER InstallDaemon
    Stops any running Prescience / legacy PrescienceDaemon / LockOnLidClose instances,
    removes legacy executables from shell:startup, copies build\Prescience.exe to
    shell:startup, and starts it (unless -NoStart).

.PARAMETER UninstallDaemon
    Stops Prescience (and legacy PrescienceDaemon / LockOnLidClose) and removes them
    from shell:startup.

.PARAMETER NoStart
    With -InstallDaemon, installs to shell:startup without launching immediately.
#>
[CmdletBinding()]
param(
    [switch]$InstallDaemon,
    [switch]$UninstallDaemon,
    [switch]$NoStart
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$startupDir = [Environment]::GetFolderPath("Startup")
$startupExe = Join-Path $startupDir "Prescience.exe"
$legacyDaemonExe = Join-Path $startupDir "PrescienceDaemon.exe"
$legacyStartupDaemon = Join-Path $startupDir "LockOnLidClose.exe"

function Stop-RunningDaemons {
    foreach ($procName in @("Prescience", "PrescienceDaemon", "LockOnLidClose")) {
        Get-Process -Name $procName -ErrorAction SilentlyContinue | ForEach-Object {
            Stop-Process -Id $_.Id -Force
            Write-Host "Stopped $procName.exe (PID $($_.Id))."
        }
    }
}

if ($UninstallDaemon) {
    Stop-RunningDaemons
    foreach ($path in @($startupExe, $legacyDaemonExe, $legacyStartupDaemon)) {
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path -Force
            Write-Host "Removed $path"
        }
    }
    exit 0
}

$csc = Get-ChildItem "$env:WINDIR\Microsoft.NET\Framework64\v4*\csc.exe" |
    Sort-Object FullName -Descending |
    Select-Object -First 1 -ExpandProperty FullName
if (-not $csc) {
    throw "Could not locate .NET Framework 4 csc.exe."
}

$srcDir = Join-Path $PSScriptRoot "src"
$buildDir = Join-Path $PSScriptRoot "build"
if (-not (Test-Path -LiteralPath $buildDir)) {
    New-Item -ItemType Directory -Path $buildDir | Out-Null
}

$programSource = Join-Path $srcDir "Program.cs"
$daemonSource = Join-Path $srcDir "PrescienceDaemon.cs"
$configSource = Join-Path $srcDir "PrescienceConfig.cs"
$sensorSource = Join-Path $srcDir "PresenceSensor.cs"
$engineSource = Join-Path $srcDir "PresenceLockEngine.cs"
$animSource = Join-Path $srcDir "LockAnimationOverlay.cs"
$profileSource = Join-Path $srcDir "NetworkProfile.cs"
$manifest = Join-Path $srcDir "Prescience.manifest"
$iconPath = Join-Path $PSScriptRoot "assets\prescience.ico"
$outExe = Join-Path $buildDir "Prescience.exe"

& $csc /nologo /target:winexe /optimize+ `
    /reference:System.Windows.Forms.dll `
    /reference:System.Drawing.dll `
    /reference:System.ServiceProcess.dll `
    "/win32manifest:$manifest" `
    "/win32icon:$iconPath" `
    "/out:$outExe" `
    "$programSource" `
    "$daemonSource" `
    "$configSource" `
    "$sensorSource" `
    "$engineSource" `
    "$animSource" `
    "$profileSource"
if ($LASTEXITCODE -ne 0) {
    throw "Failed to compile Prescience.exe (exit code $LASTEXITCODE)."
}

$sizeKB = [Math]::Round((Get-Item -LiteralPath $outExe).Length / 1KB, 1)
Write-Host "Built: $outExe ($sizeKB KB)"

if ($InstallDaemon) {
    Stop-RunningDaemons
    foreach ($legacyPath in @($legacyDaemonExe, $legacyStartupDaemon)) {
        if (Test-Path -LiteralPath $legacyPath) {
            Remove-Item -LiteralPath $legacyPath -Force
            Write-Host "Removed legacy startup executable: $legacyPath"
        }
    }
    Copy-Item -LiteralPath $outExe -Destination $startupExe -Force
    Write-Host "Installed Prescience to: $startupExe"

    if (-not $NoStart) {
        Start-Process -FilePath $startupExe
        Write-Host "Started Prescience.exe in the background."
    }
}
