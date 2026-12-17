<#
.SYNOPSIS
    Builds PrescienceDaemon.exe and PrescienceConfig.exe into .\build\,
    and optionally installs or uninstalls PrescienceDaemon.exe in shell:startup.

.PARAMETER InstallDaemon
    Stops any running PrescienceDaemon / legacy LockOnLidClose instances,
    removes legacy LockOnLidClose.exe from shell:startup, copies
    build\PrescienceDaemon.exe to shell:startup, and starts it (unless -NoStart).

.PARAMETER UninstallDaemon
    Stops PrescienceDaemon (and legacy LockOnLidClose) and removes them from shell:startup.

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
$startupDaemon = Join-Path $startupDir "PrescienceDaemon.exe"
$legacyStartupDaemon = Join-Path $startupDir "LockOnLidClose.exe"

function Stop-RunningDaemons {
    foreach ($procName in @("PrescienceDaemon", "LockOnLidClose")) {
        Get-Process -Name $procName -ErrorAction SilentlyContinue | ForEach-Object {
            Stop-Process -Id $_.Id -Force
            Write-Host "Stopped $procName.exe (PID $($_.Id))."
        }
    }
}

if ($UninstallDaemon) {
    Stop-RunningDaemons
    foreach ($path in @($startupDaemon, $legacyStartupDaemon)) {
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

$daemonSource = Join-Path $srcDir "PrescienceDaemon.cs"
$daemonExe = Join-Path $buildDir "PrescienceDaemon.exe"
$configSource = Join-Path $srcDir "PrescienceConfig.cs"
$configManifest = Join-Path $srcDir "PrescienceConfig.manifest"
$configExe = Join-Path $buildDir "PrescienceConfig.exe"

& $csc /nologo /target:winexe /optimize+ `
    /reference:System.Windows.Forms.dll `
    "/out:$daemonExe" `
    "$daemonSource"
if ($LASTEXITCODE -ne 0) {
    throw "Failed to compile PrescienceDaemon.cs (exit code $LASTEXITCODE)."
}

& $csc /nologo /target:winexe /optimize+ `
    /reference:System.Windows.Forms.dll `
    /reference:System.Drawing.dll `
    /reference:System.ServiceProcess.dll `
    "/win32manifest:$configManifest" `
    "/out:$configExe" `
    "$configSource"
if ($LASTEXITCODE -ne 0) {
    throw "Failed to compile PrescienceConfig.cs (exit code $LASTEXITCODE)."
}

foreach ($artifact in @($daemonExe, $configExe)) {
    $sizeKB = [Math]::Round((Get-Item -LiteralPath $artifact).Length / 1KB, 1)
    Write-Host "Built: $artifact ($sizeKB KB)"
}

if ($InstallDaemon) {
    Stop-RunningDaemons
    if (Test-Path -LiteralPath $legacyStartupDaemon) {
        Remove-Item -LiteralPath $legacyStartupDaemon -Force
        Write-Host "Removed legacy startup executable: $legacyStartupDaemon"
    }
    Copy-Item -LiteralPath $daemonExe -Destination $startupDaemon -Force
    Write-Host "Installed daemon to: $startupDaemon"

    if (-not $NoStart) {
        Start-Process -FilePath $startupDaemon
        Write-Host "Started PrescienceDaemon.exe in the background."
    }
}
