# Move this PC's Apollo install across to Pythia Host. Self-elevates (one UAC prompt).
#
# In order, stopping at the first thing that fails and putting back what it had changed:
#   1. Refuses while a device is streaming or an app is running.
#   2. Stops the old service and lets the old program put back any NVIDIA setting it changed.
#   3. Copies the old install (settings folder with the paired devices, drivers, DLLs) into the
#      new folder, then the renamed programs, web console and scripts from the build.
#   4. Rewrites the old install folder's path inside the copied app list, settings and state.
#   5. Gives the old program's firewall rules to the new one, same scope, and disables the old.
#   6. Makes the new Windows service, disables the old one, starts the new one.
#   7. Checks that the new host is up and still knows every paired device.
#
# Nothing of the old install is deleted. move-back-to-apollo.ps1 undoes all of this from the
# record this leaves in %ProgramData%\Pythia Host\moved-from-apollo.json.
# The tray app is a per-user program and is swapped separately, without admin rights.
# Log: %ProgramData%\Pythia Host\move.log
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
param(
    [string]$OldDir = 'C:\Program Files\Apollo',
    [string]$NewDir = 'C:\Program Files\Pythia Host',
    [string]$BuildDir = (Join-Path $PSScriptRoot '..\..\build-pythia'),
    [string]$OldService = 'ApolloService',
    [string]$NewService = 'PythiaHostService',
    [string]$NewName = 'Pythia Host',
    [string]$NewExe = 'PythiaHost.exe',
    [string]$NewServiceExe = 'PythiaHostService.exe',
    [string]$OldTokenDir = 'ApolloFork',
    [string]$StateStem = 'pythia-host',
    [string]$OldStateStem = 'sunshine'
)
$ErrorActionPreference = 'Stop'

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"",
        '-OldDir', "`"$OldDir`"", '-NewDir', "`"$NewDir`"", '-BuildDir', "`"$((Resolve-Path $BuildDir).Path)`"")
    $p = Start-Process powershell.exe -Verb RunAs -ArgumentList $argList -Wait -PassThru
    exit $p.ExitCode
}

$BuildDir = (Resolve-Path $BuildDir).Path
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$stateRoot = Join-Path $env:ProgramData $NewName
New-Item -ItemType Directory -Force $stateRoot | Out-Null
$logFile = Join-Path $stateRoot 'move.log'
$record = Join-Path $stateRoot 'moved-from-apollo.json'
function Log($m) { $line = "[{0}] {1}" -f (Get-Date -Format s), $m; Write-Host $line; Add-Content $logFile $line }

$oldExe = Join-Path $OldDir 'sunshine.exe'
$newExePath = Join-Path $NewDir $NewExe
$newSvcExe = Join-Path $NewDir "tools\$NewServiceExe"
foreach ($need in @($oldExe, (Join-Path $BuildDir $NewExe), (Join-Path $BuildDir "tools\$NewServiceExe"), (Join-Path $BuildDir 'assets\web\index.html'))) {
    if (-not (Test-Path $need)) { throw "Missing: $need" }
}
if (Test-Path $record) { throw "Already moved (found $record). Run move-back-to-apollo.ps1 first to do it again." }
if (Get-Service $NewService -ErrorAction SilentlyContinue) { throw "A service named $NewService already exists." }

# The web console's certificate is the host's own; this only ever talks to this PC.
Add-Type @"
using System.Net; using System.Security.Cryptography.X509Certificates;
public class PythiaMoveTrustLoopback : ICertificatePolicy {
    public bool CheckValidationResult(ServicePoint sp, X509Certificate cert, WebRequest req, int problem) { return req.RequestUri.IsLoopback; }
}
"@
[Net.ServicePointManager]::CertificatePolicy = New-Object PythiaMoveTrustLoopback
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Get-HostSession([string]$tokenDir) {
    # The token is read and sent, never shown.
    $tokenFile = Join-Path $env:ProgramData "$tokenDir\api.token"
    if (-not (Test-Path $tokenFile)) { return $null }
    $token = (Get-Content $tokenFile -Raw).Trim()
    try {
        return Invoke-RestMethod -Uri 'https://localhost:47990/api/session' -Headers @{ 'X-Pythia-Token' = $token; 'X-Apollo-Token' = $token } -TimeoutSec 6
    } catch { return $null }
}
function Get-PairedCount([string]$file) {
    if (-not (Test-Path $file)) { return -1 }
    $state = Get-Content $file -Raw | ConvertFrom-Json
    return @($state.root.named_devices).Count
}
function Write-Text([string]$path, [string]$text) {
    # No byte-order mark: the host's own reader does not expect one.
    [IO.File]::WriteAllText($path, $text, (New-Object Text.UTF8Encoding $false))
}

Log "Moving $OldDir to $NewDir"

# 1. Nothing streaming, nothing running.
$session = Get-HostSession $OldTokenDir
if ($null -eq $session) { throw 'The old host does not answer on this PC, so it cannot be told apart from one that is streaming. Start it, or stop it yourself, then run this again.' }
$streaming = @($session.sessions | Where-Object { $_.running }).Count
if ($streaming -gt 0 -or $null -ne $session.app) { throw "A device is streaming or an app is still running. Quit it first." }
$pairedBefore = Get-PairedCount (Join-Path $OldDir "config\${OldStateStem}_state.json")
Log "Old host is idle. Paired devices: $pairedBefore"

$oldStartType = (Get-Service $OldService).StartType.ToString()
$disabledRules = @()
$madeRules = @()
$serviceMade = $false
try {
    # 2. Stop the old one.
    Log "Stopping $OldService"
    Stop-Service $OldService -Force
    Get-Process sunshine -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 2
    & $oldExe --restore-nvprefs-undo | Out-Null

    # 3. The new folder: the old install's own files first, then the renamed build over them.
    Log 'Copying the old install (settings, paired devices, drivers)'
    robocopy $OldDir $NewDir /E /XF sunshine.exe sunshinesvc.exe Uninstall.exe "$OldStateStem.log" "$OldStateStem.log.backup" /NFL /NDL /NJH /NJS | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copy of the old install failed (robocopy $LASTEXITCODE)" }
    Log 'Copying the renamed programs, web console and scripts'
    Copy-Item (Join-Path $BuildDir $NewExe) $newExePath -Force
    New-Item -ItemType Directory -Force (Join-Path $NewDir 'tools') | Out-Null
    Get-ChildItem (Join-Path $BuildDir 'tools') -Filter *.exe -File | ForEach-Object { Copy-Item $_.FullName (Join-Path $NewDir 'tools') -Force }
    # /MIR so that no file of the old web console stays behind. robocopy follows the shaders junction.
    robocopy (Join-Path $BuildDir 'assets') (Join-Path $NewDir 'assets') /MIR /NFL /NDL /NJH /NJS | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Asset copy failed (robocopy $LASTEXITCODE)" }
    $scripts = Join-Path $NewDir 'scripts'
    New-Item -ItemType Directory -Force $scripts | Out-Null
    Get-ChildItem (Join-Path $BuildDir 'branded-scripts') -Recurse -File | ForEach-Object { Copy-Item $_.FullName $scripts -Force }
    Get-ChildItem (Join-Path $repo 'src_assets\windows\misc\gamepad') -File | ForEach-Object { Copy-Item $_.FullName $scripts -Force }
    Copy-Item (Join-Path $PSScriptRoot 'close-steam-game.ps1') $scripts -Force
    $uhid = Join-Path $repo '..\winuhid\build\Release\x64\WinUHid.dll'
    if (Test-Path $uhid) { Copy-Item (Resolve-Path $uhid).Path $NewDir -Force }
    foreach ($doc in @('LICENSE', 'NOTICE')) { Copy-Item (Join-Path $repo $doc) $NewDir -Force }

    # 4. The old folder's path, in the three ways it is written, inside the copied settings.
    $forms = @(
        @{ Old = $OldDir; New = $NewDir },
        @{ Old = $OldDir.Replace('\', '\\'); New = $NewDir.Replace('\', '\\') },
        @{ Old = $OldDir.Replace('\', '/'); New = $NewDir.Replace('\', '/') }
    )
    foreach ($name in @('apps.json', "$OldStateStem.conf", "${OldStateStem}_state.json")) {
        $file = Join-Path $NewDir "config\$name"
        if (-not (Test-Path $file)) { continue }
        $text = [IO.File]::ReadAllText($file)
        $fresh = $text
        foreach ($form in $forms) { $fresh = $fresh.Replace($form.Old, $form.New) }
        if ($fresh -ne $text) { Write-Text $file $fresh; Log "Rewrote the install folder's path in config\$name" }
    }

    # 5. Firewall: the new program gets the old program's rules, scope and all.
    $oldRules = @(Get-NetFirewallApplicationFilter -Program $oldExe -ErrorAction SilentlyContinue | Get-NetFirewallRule)
    foreach ($rule in $oldRules) {
        $address = $rule | Get-NetFirewallAddressFilter
        $port = $rule | Get-NetFirewallPortFilter
        $made = New-NetFirewallRule -DisplayName $NewName -Group $NewName -Direction $rule.Direction -Action $rule.Action `
            -Profile $rule.Profile -Program $newExePath -Protocol $port.Protocol -RemoteAddress $address.RemoteAddress `
            -LocalAddress $address.LocalAddress -Enabled True
        $madeRules += $made.Name
        if ($rule.Enabled -eq 'True') { Disable-NetFirewallRule -Name $rule.Name; $disabledRules += $rule.Name }
    }
    Log "Firewall: $($madeRules.Count) rule(s) made for the new program, $($disabledRules.Count) of the old program's disabled"

    # 6. The service.
    Log "Creating $NewService"
    # The path is stored with its quotes: a service path with a space in it must not go unquoted.
    New-Service -Name $NewService -BinaryPathName "`"$newSvcExe`"" -DisplayName $NewName -StartupType Automatic `
        -Description "$NewName sends this PC's games to Pythia on Apple Vision Pro and to Moonlight clients." | Out-Null
    $serviceMade = $true
    Set-Service $OldService -StartupType Disabled
    Start-Service $NewService

    # 7. Up, and with the same devices.
    $up = $null
    foreach ($try in 1..20) {
        Start-Sleep -Seconds 1
        $up = Get-HostSession $NewName
        if ($null -ne $up) { break }
    }
    if ($null -eq $up) { throw 'The new host did not answer within 20 seconds.' }
    $pairedAfter = Get-PairedCount (Join-Path $NewDir "config\$StateStem-state.json")
    if ($pairedAfter -ne $pairedBefore) { throw "Paired devices: $pairedBefore before, $pairedAfter after." }
    Log "New host is up. Paired devices: $pairedAfter"

    $done = [ordered]@{
        moved = (Get-Date -Format s); oldDir = $OldDir; newDir = $NewDir
        oldService = $OldService; oldStartType = $oldStartType; newService = $NewService
        disabledRules = $disabledRules; madeRules = $madeRules
    }
    Write-Text $record ($done | ConvertTo-Json)
    $ver = (Get-Item $newExePath).VersionInfo.ProductVersion
    Log "Moved. $NewName $ver is running; the old install is untouched and its service disabled."
} catch {
    Log "FAILED: $($_.Exception.Message)"
    Log 'Putting the old install back in charge'
    if ($serviceMade) {
        Stop-Service $NewService -Force -ErrorAction SilentlyContinue
        Get-Process ([IO.Path]::GetFileNameWithoutExtension($NewExe)) -ErrorAction SilentlyContinue | Stop-Process -Force
        & sc.exe delete $NewService | Out-Null
    }
    foreach ($name in $madeRules) { Remove-NetFirewallRule -Name $name -ErrorAction SilentlyContinue }
    foreach ($name in $disabledRules) { Enable-NetFirewallRule -Name $name -ErrorAction SilentlyContinue }
    Set-Service $OldService -StartupType $oldStartType -ErrorAction SilentlyContinue
    Start-Service $OldService -ErrorAction SilentlyContinue
    Log "Old service: $((Get-Service $OldService).Status)"
    exit 1
}
