# Deploy a build into the installed Pythia Host (C:\Program Files\Pythia Host). For an install
# that is still Apollo, run move-from-apollo.ps1 once first.
# - Self-elevates (UAC prompt).
# - First run snapshots the original install (minus config) to
#   %ProgramData%\Pythia Host\backup-original.
# - Never touches config\ (settings, app list, state with the paired devices, credentials).
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
param(
    [string]$InstallDir = 'C:\Program Files\Pythia Host',
    [string]$BuildDir = (Join-Path $PSScriptRoot '..\..\build'),
    [string]$Service = 'PythiaHostService',
    [string]$Exe = 'PythiaHost.exe'
)
$ErrorActionPreference = 'Stop'

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"",
        '-InstallDir', "`"$InstallDir`"", '-BuildDir', "`"$((Resolve-Path $BuildDir).Path)`"")
    $p = Start-Process powershell.exe -Verb RunAs -ArgumentList $argList -Wait -PassThru
    exit $p.ExitCode
}

$BuildDir = (Resolve-Path $BuildDir).Path
# Not "$exe": PowerShell names ignore case, so that would be the $Exe parameter itself.
$builtExe = Join-Path $BuildDir $Exe
if (-not (Test-Path $builtExe)) { throw "No build found at $builtExe - run scripts\fork\build.ps1 first" }

$stateRoot = Join-Path $env:ProgramData 'Pythia Host'
$backup = Join-Path $stateRoot 'backup-original'
$logFile = Join-Path $stateRoot 'deploy.log'
New-Item -ItemType Directory -Force $stateRoot | Out-Null
function Log($m) { $line = "[{0}] {1}" -f (Get-Date -Format s), $m; Write-Host $line; Add-Content $logFile $line }

if (-not (Test-Path $backup)) {
    Log "Snapshotting original install to $backup"
    robocopy $InstallDir $backup /E /XD (Join-Path $InstallDir 'config') /NFL /NDL /NJH /NJS | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Backup failed (robocopy $LASTEXITCODE)" }
}

Log "Stopping $Service"
Stop-Service $Service -Force
Get-Process ([IO.Path]::GetFileNameWithoutExtension($Exe)) -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2

try {
    Log "Copying $Exe from $BuildDir"
    Copy-Item $builtExe (Join-Path $InstallDir $Exe) -Force
    Get-ChildItem (Join-Path $BuildDir 'tools') -Filter *.exe -File | ForEach-Object { Copy-Item $_.FullName (Join-Path $InstallDir 'tools') -Force }
    foreach ($dll in Get-ChildItem $BuildDir -Filter *.dll -File) {
        Copy-Item $dll.FullName $InstallDir -Force
    }
    # The virtual Steam Controller needs WinUHid.dll next to the program (see FORK.md). It is
    # built apart from this: take it from a sibling checkout when there is one.
    $uhid = Join-Path $PSScriptRoot '..\..\..\winuhid\build\Release\x64\WinUHid.dll'
    if (Test-Path $uhid) {
        Copy-Item (Resolve-Path $uhid).Path $InstallDir -Force
        Log 'Copied WinUHid.dll'
    }
    # assets: web UI + shaders + images. robocopy follows the shaders junction.
    robocopy (Join-Path $BuildDir 'assets') (Join-Path $InstallDir 'assets') /E /NFL /NDL /NJH /NJS | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Asset copy failed (robocopy $LASTEXITCODE)" }
    # Undo command for the Steam app: closes the game Big Picture started (see FORK.md).
    Copy-Item (Join-Path $PSScriptRoot 'close-steam-game.ps1') (Join-Path $InstallDir 'scripts') -Force
} finally {
    Log "Starting $Service"
    Start-Service $Service
}
$ver = (Get-Item (Join-Path $InstallDir $Exe)).VersionInfo.ProductVersion
Log "Deployed build (version $ver)"
