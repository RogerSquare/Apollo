<#
.SYNOPSIS
Points SteamVR at the CloudXR driver for the VR proof run, and puts it back exactly as it was.

.DESCRIPTION
  status       what SteamVR is set to now, and whether it matches the copy taken
  snapshot     takes a copy of SteamVR's two files, once, before anything is changed
  use-cloudxr  for the test: our driver is the only extra driver SteamVR loads
  restore      puts both files back byte for byte and checks them

Only one file is changed by this script, through Valve's own vrpathreg: openvrpaths.vrpath, the
list of extra drivers. Other headset drivers on it (KRVR, ALVR) are taken off for the test, since
two headsets in one SteamVR do not work, and come back with restore. SteamVR rewrites
steamvr.vrsettings itself when it exits; restore puts the copy of that back too.

The system-wide OpenXR runtime (a registry value, KRVR's on the PC this was written on) is never
written, only noted. A game that talks to SteamVR directly (OpenVR: Space Pirate Trainer,
Accounting) does not use it. A game that uses OpenXR (Beat Saber) goes to that runtime and not
to SteamVR, so it is not covered by this script.

Everything refuses to run while SteamVR is open.

.EXAMPLE
powershell -ExecutionPolicy Bypass -File steamvr.ps1 status
#>
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet("status", "snapshot", "use-cloudxr", "restore")]
    [string]$Action,
    [string]$Root = "D:\Pythia-VR"
)

$ErrorActionPreference = "Stop"
$Root = [IO.Path]::GetFullPath($Root).TrimEnd('\')
$state = Join-Path $Root "steamvr-before"
$driver = Join-Path $Root "driver"
$pathsFile = Join-Path $env:LOCALAPPDATA "openvr\openvrpaths.vrpath"
$runtimeKey = "HKLM:\SOFTWARE\Khronos\OpenXR\1"

function Read-Paths {
    if (-not (Test-Path $pathsFile)) { throw "$pathsFile is missing: SteamVR has never run for this user" }
    Get-Content $pathsFile -Raw -Encoding UTF8 | ConvertFrom-Json
}

function Get-SettingsFile {
    # Read as an array on purpose: Windows PowerShell hands a one-item JSON array over as a string.
    $config = @((Read-Paths).config)[0]
    Join-Path $config "steamvr.vrsettings"
}

function Get-ExtraDrivers {
    # @() keeps a single driver a list of one (ConvertFrom-Json unwraps it otherwise).
    @((Read-Paths).external_drivers | Where-Object { $_ }) | ForEach-Object { $_.TrimEnd('\') }
}

function Get-OpenXRRuntime {
    $value = (Get-ItemProperty $runtimeKey -Name ActiveRuntime -ErrorAction SilentlyContinue).ActiveRuntime
    if ($value) { $value } else { "(none)" }
}

function Assert-SteamVRClosed {
    $open = Get-Process vrserver, vrmonitor, vrcompositor, vrdashboard, vrwebhelper -ErrorAction SilentlyContinue
    if ($open) { throw "Close SteamVR first ($(($open.Name | Sort-Object -Unique) -join ', ') running)" }
}

function Invoke-VrPathReg {
    $runtime = @((Read-Paths).runtime)[0]
    $exe = Join-Path $runtime "bin\win64\vrpathreg.exe"
    if (-not (Test-Path $exe)) { throw "vrpathreg.exe was not found under $runtime" }
    & $exe @args | Out-Null
    if ($LASTEXITCODE) { throw "vrpathreg $args exited with $LASTEXITCODE" }
}

function Get-Hash([string]$File) { (Get-FileHash $File -Algorithm SHA256).Hash }

function Test-MatchesSnapshot {
    if (-not (Test-Path $state)) { return $false }
    $same = $true
    foreach ($pair in @(@($pathsFile, "openvrpaths.vrpath"), @((Get-SettingsFile), "steamvr.vrsettings"))) {
        $copy = Join-Path $state $pair[1]
        if (-not (Test-Path $copy) -or -not (Test-Path $pair[0]) -or (Get-Hash $copy) -ne (Get-Hash $pair[0])) { $same = $false }
    }
    $same
}

switch ($Action) {
    "status" {
        Write-Host "extra drivers SteamVR loads:"
        $extra = @(Get-ExtraDrivers)
        if ($extra.Count -eq 0) { Write-Host "  (none)" } else { $extra | ForEach-Object { Write-Host "  $_" } }
        Write-Host "system OpenXR runtime: $(Get-OpenXRRuntime)"
        Write-Host "SteamVR open: $([bool](Get-Process vrserver, vrmonitor -ErrorAction SilentlyContinue))"
        if (Test-Path $state) {
            Write-Host "copy taken: $((Get-Item $state).CreationTime.ToString('s')) in $state"
            Write-Host "SteamVR's files match the copy: $(Test-MatchesSnapshot)"
            $noted = Get-Content (Join-Path $state "openxr-runtime.txt") -ErrorAction SilentlyContinue
            Write-Host "system OpenXR runtime as it was: $noted  (same now: $($noted -eq (Get-OpenXRRuntime)))"
        } else {
            Write-Host "copy taken: no"
        }
    }
    "snapshot" {
        Assert-SteamVRClosed
        if (Test-Path $state) { throw "A copy already exists in $state. It is the state to go back to; it is not overwritten" }
        New-Item -ItemType Directory -Force $state | Out-Null
        Copy-Item $pathsFile (Join-Path $state "openvrpaths.vrpath")
        Copy-Item (Get-SettingsFile) (Join-Path $state "steamvr.vrsettings")
        Get-OpenXRRuntime | Set-Content (Join-Path $state "openxr-runtime.txt") -Encoding UTF8
        Write-Host "Copy taken in $state"
        Get-ChildItem $state | ForEach-Object { Write-Host ("  {0}  {1}" -f (Get-Hash $_.FullName), $_.Name) }
    }
    "use-cloudxr" {
        Assert-SteamVRClosed
        if (-not (Test-Path $state)) { throw "Take the copy first: steamvr.ps1 snapshot" }
        if (-not (Test-Path (Join-Path $driver "bin\win64\openxr_cloudxr.dll"))) { throw "No CloudXR driver in $driver. Run build.ps1 -AcceptNvidiaLicense" }
        foreach ($other in @(Get-ExtraDrivers)) {
            if ($other -ne $driver) {
                Invoke-VrPathReg removedriver $other
                Write-Host "taken off for the test: $other"
            }
        }
        if (@(Get-ExtraDrivers) -notcontains $driver) { Invoke-VrPathReg adddriver $driver }
        Write-Host "SteamVR now loads only: $driver"
        Write-Host "Order for a test: start the endpoint, connect from the headset, then start the game."
    }
    "restore" {
        Assert-SteamVRClosed
        if (-not (Test-Path $state)) { throw "No copy in ${state}: nothing to go back to" }
        Copy-Item (Join-Path $state "openvrpaths.vrpath") $pathsFile -Force
        Copy-Item (Join-Path $state "steamvr.vrsettings") (Get-SettingsFile) -Force
        if (-not (Test-MatchesSnapshot)) { throw "SteamVR's files do not match the copy after putting it back" }
        Write-Host "SteamVR's files are back as they were (checked by SHA-256)."
        $noted = Get-Content (Join-Path $state "openxr-runtime.txt")
        if ($noted -ne (Get-OpenXRRuntime)) { Write-Warning "The system OpenXR runtime is '$(Get-OpenXRRuntime)', and was '$noted'. This script never writes it" }
        else { Write-Host "System OpenXR runtime unchanged: $noted" }
    }
}
