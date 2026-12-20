# Run by the installer, elevated, before the service is first started.
# If this PC has an Apollo install and Pythia Host has no settings of its own yet, carries
# Apollo's over: its settings, its app list and, above all, this PC's identity and the devices
# paired with it, so that nothing has to be paired again. Then takes Apollo out of the way,
# since two hosts cannot listen on the same ports: its service is stopped and disabled, and its
# firewall rules are disabled. Nothing of Apollo is deleted; it can be uninstalled afterwards
# from Windows' own list of apps, or put back in charge by enabling its service again.
#
# On a PC without Apollo this does nothing.
# A record of what was done goes to %ProgramData%\<Name>\moved-from-apollo.json.
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
param(
    [Parameter(Mandatory = $true)][string]$InstallDir,
    [string]$Name = 'Pythia Host',
    [string]$HostExe = 'PythiaHost.exe',
    [string]$OldService = 'ApolloService',
    [string]$OldExe = 'sunshine.exe',
    [string]$OldStateStem = 'sunshine'
)
$ErrorActionPreference = 'Stop'

$old = Get-CimInstance Win32_Service -Filter "Name='$OldService'" -ErrorAction SilentlyContinue
if (-not $old) { Write-Host 'No Apollo on this PC: nothing to carry over'; exit 0 }

# The old service's program is <old install>\tools\sunshinesvc.exe.
$oldSvcExe = $old.PathName.Trim('"')
$OldDir = Split-Path (Split-Path $oldSvcExe -Parent) -Parent
$oldConfig = Join-Path $OldDir 'config'
$newConfig = Join-Path $InstallDir 'config'
$stateRoot = Join-Path $env:ProgramData $Name
New-Item -ItemType Directory -Force $stateRoot | Out-Null
$record = Join-Path $stateRoot 'moved-from-apollo.json'
$utf8 = New-Object Text.UTF8Encoding $false
Write-Host "Apollo found at $OldDir"

# Stopped whatever else happens: both cannot run.
$oldStartType = (Get-Service $OldService).StartType.ToString()
Stop-Service $OldService -Force -ErrorAction SilentlyContinue
Get-Process ([IO.Path]::GetFileNameWithoutExtension($OldExe)) -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
$oldExePath = Join-Path $OldDir $OldExe
if (Test-Path $oldExePath) { try { & $oldExePath --restore-nvprefs-undo | Out-Null } catch { } }

$carried = $false
$hasOwn = @(Get-ChildItem $newConfig -Filter '*state.json' -ErrorAction SilentlyContinue).Count -gt 0
if ((Test-Path $oldConfig) -and -not $hasOwn) {
    Write-Host 'Carrying over settings, the app list and the paired devices'
    robocopy $oldConfig $newConfig /E /XF "$OldStateStem.log" "$OldStateStem.log.backup" /NFL /NDL /NJH /NJS | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copy of Apollo's settings failed (robocopy $LASTEXITCODE)" }
    # The old folder's path, in the three ways it is written, inside what was copied.
    $forms = @(
        @{ Old = $OldDir; New = $InstallDir },
        @{ Old = $OldDir.Replace('\', '\\'); New = $InstallDir.Replace('\', '\\') },
        @{ Old = $OldDir.Replace('\', '/'); New = $InstallDir.Replace('\', '/') }
    )
    foreach ($file in @('apps.json', "$OldStateStem.conf", "${OldStateStem}_state.json")) {
        $path = Join-Path $newConfig $file
        if (-not (Test-Path $path)) { continue }
        $text = [IO.File]::ReadAllText($path)
        $fresh = $text
        foreach ($form in $forms) { $fresh = $fresh.Replace($form.Old, $form.New) }
        if ($fresh -ne $text) { [IO.File]::WriteAllText($path, $fresh, $utf8) }
    }
    $carried = $true
} else {
    Write-Host 'Pythia Host has settings of its own already: Apollo''s are not copied'
}

# Firewall: where Apollo's rules were narrowed to certain addresses, the new program gets the
# same rules in place of the open ones the installer has just made for it.
$newExePath = Join-Path $InstallDir $HostExe
$disabledRules = @()
$madeRules = @()
$oldRules = @(Get-NetFirewallApplicationFilter -Program $oldExePath -ErrorAction SilentlyContinue | Get-NetFirewallRule)
if ($oldRules.Count -gt 0) {
    Get-NetFirewallApplicationFilter -Program $newExePath -ErrorAction SilentlyContinue | Get-NetFirewallRule | Remove-NetFirewallRule -ErrorAction SilentlyContinue
    foreach ($rule in $oldRules) {
        $address = $rule | Get-NetFirewallAddressFilter
        $port = $rule | Get-NetFirewallPortFilter
        $made = New-NetFirewallRule -DisplayName $Name -Group $Name -Direction $rule.Direction -Action $rule.Action `
            -Profile $rule.Profile -Program $newExePath -Protocol $port.Protocol -RemoteAddress $address.RemoteAddress `
            -LocalAddress $address.LocalAddress -Enabled True
        $madeRules += $made.Name
        if ($rule.Enabled -eq 'True') { Disable-NetFirewallRule -Name $rule.Name; $disabledRules += $rule.Name }
    }
    Write-Host "Firewall: $($madeRules.Count) rule(s) copied from Apollo's, $($disabledRules.Count) of Apollo's disabled"
}

Set-Service $OldService -StartupType Disabled
$done = [ordered]@{
    moved = (Get-Date -Format s); by = 'installer'; oldDir = $OldDir; newDir = $InstallDir
    oldService = $OldService; oldStartType = $oldStartType; settingsCarried = $carried
    disabledRules = $disabledRules; madeRules = $madeRules
}
[IO.File]::WriteAllText($record, ($done | ConvertTo-Json), $utf8)
Write-Host "Apollo's service is stopped and disabled. Record: $record"
