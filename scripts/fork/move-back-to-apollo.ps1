# Undo move-from-apollo.ps1: put the Apollo install back in charge. Self-elevates (one UAC prompt).
#
# Reads the record the move left in %ProgramData%\Pythia Host\moved-from-apollo.json, then:
#   1. Refuses while a device is streaming or an app is running.
#   2. Stops and removes the Pythia Host service.
#   3. Removes the firewall rules made for the new program and enables the old program's again.
#   4. Gives the old service its start type back and starts it.
# The Pythia Host folder is left where it is unless -RemoveNewFolder is given. Devices paired
# and settings changed while Pythia Host was in charge live in that folder and are not carried
# back: the old install comes back exactly as it was left.
# Log: %ProgramData%\Pythia Host\move.log
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
param(
    [string]$NewName = 'Pythia Host',
    [switch]$RemoveNewFolder
)
$ErrorActionPreference = 'Stop'

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"")
    if ($RemoveNewFolder) { $argList += '-RemoveNewFolder' }
    $p = Start-Process powershell.exe -Verb RunAs -ArgumentList $argList -Wait -PassThru
    exit $p.ExitCode
}

$stateRoot = Join-Path $env:ProgramData $NewName
$logFile = Join-Path $stateRoot 'move.log'
$record = Join-Path $stateRoot 'moved-from-apollo.json'
function Log($m) { $line = "[{0}] {1}" -f (Get-Date -Format s), $m; Write-Host $line; Add-Content $logFile $line }
if (-not (Test-Path $record)) { throw "No record of a move at $record." }
$moved = Get-Content $record -Raw | ConvertFrom-Json
# A move made by the installer leaves no service name in its record, and its service belongs to
# the installer: it is stopped and disabled here, and removed by uninstalling Pythia Host.
$byInstaller = ($moved.by -eq 'installer')
if (-not $moved.newService) { $moved | Add-Member -NotePropertyName newService -NotePropertyValue 'PythiaHostService' }

Add-Type @"
using System.Net; using System.Security.Cryptography.X509Certificates;
public class PythiaMoveBackTrustLoopback : ICertificatePolicy {
    public bool CheckValidationResult(ServicePoint sp, X509Certificate cert, WebRequest req, int problem) { return req.RequestUri.IsLoopback; }
}
"@
[Net.ServicePointManager]::CertificatePolicy = New-Object PythiaMoveBackTrustLoopback
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

Log "Moving back from $($moved.newDir) to $($moved.oldDir)"

# 1. Nothing streaming, nothing running. A host that is not running at all is fine here.
$new = Get-Service $moved.newService -ErrorAction SilentlyContinue
if ($new -and $new.Status -eq 'Running') {
    $tokenFile = Join-Path $stateRoot 'api.token'
    $session = $null
    if (Test-Path $tokenFile) {
        $token = (Get-Content $tokenFile -Raw).Trim()
        try { $session = Invoke-RestMethod -Uri 'https://localhost:47990/api/session' -Headers @{ 'X-Pythia-Token' = $token } -TimeoutSec 6 } catch { }
    }
    if ($null -ne $session) {
        $streaming = @($session.sessions | Where-Object { $_.running }).Count
        if ($streaming -gt 0 -or $null -ne $session.app) { throw 'A device is streaming or an app is still running. Quit it first.' }
    }
}

# 2. The new service goes.
if ($new) {
    Log "Stopping and removing $($moved.newService)"
    Stop-Service $moved.newService -Force -ErrorAction SilentlyContinue
    Get-Process PythiaHost -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 2
    $newExe = Join-Path $moved.newDir 'PythiaHost.exe'
    if (Test-Path $newExe) { & $newExe --restore-nvprefs-undo | Out-Null }
    if ($byInstaller) { Set-Service $moved.newService -StartupType Disabled } else { & sc.exe delete $moved.newService | Out-Null }
}

# 3. Firewall back as it was.
foreach ($name in @($moved.madeRules)) { if ($name) { Remove-NetFirewallRule -Name $name -ErrorAction SilentlyContinue } }
foreach ($name in @($moved.disabledRules)) { if ($name) { Enable-NetFirewallRule -Name $name -ErrorAction SilentlyContinue } }
Log 'Firewall rules put back'

# 4. The old service again.
Set-Service $moved.oldService -StartupType $moved.oldStartType
Start-Service $moved.oldService
Log "$($moved.oldService): $((Get-Service $moved.oldService).Status), start type $($moved.oldStartType)"

Remove-Item $record -Force
if ($RemoveNewFolder -and (Test-Path $moved.newDir)) {
    Remove-Item $moved.newDir -Recurse -Force
    Log "Removed $($moved.newDir)"
}
Log 'Moved back.'
