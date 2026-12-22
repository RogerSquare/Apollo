<#
.SYNOPSIS
Stops the Pythia Host service for the VR proof run, and starts it again.

.DESCRIPTION
NVIDIA's CloudXR and Pythia Host want the same TCP port, 48010: CloudXR is built on the same
streaming technology that Pythia Host's protocol comes from. Only one of them can have it, so
for a test the service is stopped and afterwards started again. While it is stopped, ordinary
Pythia streaming from this PC is off.

stop and start need administrator rights and ask for them once each (one Windows prompt on this
PC's own screen). status needs nothing.

.EXAMPLE
powershell -ExecutionPolicy Bypass -File host.ps1 stop
#>
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet("stop", "start", "status")]
    [string]$Action,
    [string]$Service = "PythiaHostService"
)

$ErrorActionPreference = "Stop"

function Show-Status {
    $state = (Get-Service $Service).Status
    $holder = Get-NetTCPConnection -State Listen -LocalPort 48010 -ErrorAction SilentlyContinue | Select-Object -First 1
    $who = if ($holder) { (Get-Process -Id $holder.OwningProcess -ErrorAction SilentlyContinue).Name } else { "nobody" }
    Write-Host "$Service is $state; TCP 48010 is held by $who"
}

if ($Action -eq "status") { Show-Status; return }

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
    # One prompt. If it is turned down or times out, nothing has been changed.
    $arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" $Action -Service `"$Service`""
    try { $run = Start-Process powershell -Verb RunAs -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden }
    catch { throw "Administrator rights were not given; the service is as it was" }
    if ($run.ExitCode) { throw "The elevated run failed with exit code $($run.ExitCode)" }
    Show-Status
    return
}

if ($Action -eq "stop") { Stop-Service $Service -Force }
else { Start-Service $Service }
(Get-Service $Service).WaitForStatus($(if ($Action -eq "stop") { "Stopped" } else { "Running" }), [TimeSpan]::FromSeconds(30))
