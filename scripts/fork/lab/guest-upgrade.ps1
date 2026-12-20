# Runs inside the lab VM, elevated, in the signed-in user's session (see New-LabVM.ps1).
# The upgrade case: a PC that already runs Apollo, with its firewall rule narrowed by hand.
# Installs Apollo, notes who this PC is to its paired devices, installs Pythia Host over it and
# checks that the identity, the settings and the firewall's narrowing all came across and that
# Apollo is out of the way without having been removed.
# Everything it sees goes to C:\Lab\out\report-upgrade.json.
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
param(
    [Parameter(Mandatory = $true)][string]$Apollo,
    [Parameter(Mandatory = $true)][string]$Setup,
    [string]$Out = 'C:\Lab\out',
    [string]$OldDir = 'C:\Program Files\Apollo',
    [string]$NewDir = 'C:\Program Files\Pythia Host',
    [string]$Scope = '10.0.0.0/255.255.255.0'
)
$ErrorActionPreference = 'Continue'

Add-Type @"
using System.Net; using System.Security.Cryptography.X509Certificates;
public class LabUpgradeTrustLoopback : ICertificatePolicy {
    public bool CheckValidationResult(ServicePoint sp, X509Certificate cert, WebRequest req, int problem) { return req.RequestUri.IsLoopback; }
}
"@
[Net.ServicePointManager]::CertificatePolicy = New-Object LabUpgradeTrustLoopback
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Get-Web([string]$url) {
    try {
        $req = [Net.WebRequest]::Create($url); $req.Timeout = 6000; $req.AllowAutoRedirect = $false
        $resp = $req.GetResponse(); $code = [int]$resp.StatusCode; $resp.Close(); return $code
    } catch [Net.WebException] {
        if ($_.Exception.Response) { return [int]$_.Exception.Response.StatusCode }
        return 0
    } catch { return 0 }
}
function Wait-Web([int]$seconds) {
    foreach ($try in 1..$seconds) { if ((Get-Web 'https://localhost:47990/') -ne 0) { return $true }; Start-Sleep -Seconds 1 }
    return $false
}
function Get-Hash([string]$path) { if (Test-Path $path) { (Get-FileHash $path -Algorithm SHA256).Hash.Substring(0, 16) } else { 'absent' } }
function Get-UniqueId([string]$statePath) {
    # Only a fingerprint of it leaves the VM.
    if (-not (Test-Path $statePath)) { return 'no state file' }
    try {
        $id = ([IO.File]::ReadAllText($statePath) | ConvertFrom-Json).root.uniqueid
        if (-not $id) { return 'no id in state' }
        $bytes = [Text.Encoding]::UTF8.GetBytes([string]$id)
        return ([BitConverter]::ToString((New-Object Security.Cryptography.SHA256Managed).ComputeHash($bytes)) -replace '-', '').Substring(0, 16)
    } catch { return "unreadable: $_" }
}
function Get-StateUser([string]$statePath) {
    # The web console's user name, which lives in the state file beside the paired devices.
    if (-not (Test-Path $statePath)) { return 'no state file' }
    try { return [string]([IO.File]::ReadAllText($statePath) | ConvertFrom-Json).username } catch { return "unreadable: $_" }
}
function Get-ServiceLine([string]$name) {
    $s = Get-Service $name -ErrorAction SilentlyContinue
    if ($s) { '{0}, {1}' -f $s.Status, $s.StartType } else { 'absent' }
}
function Get-Rules([string]$program) {
    $rules = @(Get-NetFirewallApplicationFilter -Program $program -ErrorAction SilentlyContinue | Get-NetFirewallRule)
    if (-not $rules.Count) { return 'none' }
    return (($rules | ForEach-Object { '{0} enabled={1} {2} remote={3}' -f $_.DisplayName, $_.Enabled, ($_ | Get-NetFirewallPortFilter).Protocol, ((($_ | Get-NetFirewallAddressFilter).RemoteAddress) -join ',') }) -join '; ')
}
function Get-AppNames([string]$path) {
    if (-not (Test-Path $path)) { return @('no app list') }
    try { return @(([IO.File]::ReadAllText($path) | ConvertFrom-Json).apps | ForEach-Object { [string]$_.name }) } catch { return @("unreadable: $_") }
}

$r = [ordered]@{}
$progress = Join-Path $Out 'progress.txt'
function Note([string]$m) { Add-Content -Path $progress -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) }
function Invoke-Bounded([string]$label, [string]$file, [int]$seconds) {
    # Waited for with a limit, and only for the installer itself: see guest-test.ps1.
    Note "$label starting"
    $p = Start-Process $file -ArgumentList '/S' -PassThru
    $null = $p.Handle
    if ($p.WaitForExit($seconds * 1000)) { Note "$label finished with exit code $($p.ExitCode)"; return $p.ExitCode }
    Note "$label did not finish within $seconds s"
    return 'timed out'
}

# --- Apollo, as someone would have it
$r.apolloInstallExitCode = Invoke-Bounded 'Apollo install' $Apollo 240
$r.apolloConsoleUp = Wait-Web 60
Start-Sleep -Seconds 5
$oldExe = Join-Path $OldDir 'sunshine.exe'
# Narrow its firewall rules to one network, as a careful owner might.
Get-NetFirewallApplicationFilter -Program $oldExe -ErrorAction SilentlyContinue | Get-NetFirewallRule | Set-NetFirewallRule -RemoteAddress $Scope -ErrorAction SilentlyContinue
# A fresh Apollo has no state file until someone sets its web console's sign-in or pairs a
# device, and the state file is the thing that matters most to carry over. Give it one, the way
# its own first-visit page would: a user name and a throwaway password made here.
$throwaway = [Guid]::NewGuid().ToString('N')
& $oldExe --creds labuser $throwaway | Out-Null
Start-Sleep -Seconds 2
# A marker in its settings, to see that settings come across and are not rewritten.
$oldConf = Join-Path $OldDir 'config\sunshine.conf'
[IO.File]::AppendAllText($oldConf, "sunshine_name = Lab Marker`n")
$r.before = [ordered]@{
    apolloService   = Get-ServiceLine 'ApolloService'
    serverCert      = Get-Hash (Join-Path $OldDir 'config\credentials\cacert.pem')
    serverKey       = Get-Hash (Join-Path $OldDir 'config\credentials\cakey.pem')
    uniqueId        = Get-UniqueId (Join-Path $OldDir 'config\sunshine_state.json')
    stateUser       = Get-StateUser (Join-Path $OldDir 'config\sunshine_state.json')
    apps            = Get-AppNames (Join-Path $OldDir 'config\apps.json')
    apolloFirewall  = Get-Rules $oldExe
    configFiles     = @(Get-ChildItem (Join-Path $OldDir 'config') -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
}

# --- Pythia Host over it
$started = Get-Date
$r.installExitCode = Invoke-Bounded 'Pythia Host install' $Setup 240
$r.installSeconds = [int]((Get-Date) - $started).TotalSeconds
$r.consoleUp = Wait-Web 60
Start-Sleep -Seconds 6

$newExe = Join-Path $NewDir 'PythiaHost.exe'
$newConf = Join-Path $NewDir 'config\pythia-host.conf'
$appsText = if (Test-Path (Join-Path $NewDir 'config\apps.json')) { [IO.File]::ReadAllText((Join-Path $NewDir 'config\apps.json')) } else { '' }
$record = Join-Path $env:ProgramData 'Pythia Host\moved-from-apollo.json'
$r.after = [ordered]@{
    apolloService     = Get-ServiceLine 'ApolloService'
    apolloProcess     = [bool](Get-Process sunshine -ErrorAction SilentlyContinue)
    apolloFolderKept  = Test-Path $oldExe
    hostService       = Get-ServiceLine 'PythiaHostService'
    hostProcess       = [bool](Get-Process PythiaHost -ErrorAction SilentlyContinue)
    serverCert        = Get-Hash (Join-Path $NewDir 'config\credentials\cacert.pem')
    serverKey         = Get-Hash (Join-Path $NewDir 'config\credentials\cakey.pem')
    uniqueId          = Get-UniqueId (Join-Path $NewDir 'config\pythia-host-state.json')
    stateUser         = Get-StateUser (Join-Path $NewDir 'config\pythia-host-state.json')
    oldNamedStateLeft = Test-Path (Join-Path $NewDir 'config\sunshine_state.json')
    apps              = Get-AppNames (Join-Path $NewDir 'config\apps.json')
    appListNamesOldFolder = [bool]($appsText -match 'Program Files\\\\Apollo|Program Files/Apollo')
    markerInSettings  = [bool]((Test-Path $newConf) -and ([IO.File]::ReadAllText($newConf) -match 'Lab Marker'))
    configFiles       = @(Get-ChildItem (Join-Path $NewDir 'config') -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
    hostFirewall      = Get-Rules $newExe
    apolloFirewall    = Get-Rules $oldExe
    recordWritten     = Test-Path $record
    record            = if (Test-Path $record) { [IO.File]::ReadAllText($record) } else { '' }
    serverInfo        = Get-Web 'http://localhost:47989/serverinfo'
}
$hostLog = Join-Path $NewDir 'config\pythia-host.log'
if (Test-Path $hostLog) {
    Copy-Item $hostLog (Join-Path $Out 'host-upgrade.log') -Force
    # Get-Content can read a log its writer still has open; the line is copied into a plain string.
    $r.hostLogFirstLine = "$(Get-Content $hostLog -TotalCount 1)"
}
$r.same = [ordered]@{
    serverCert = ($r.before.serverCert -eq $r.after.serverCert -and $r.before.serverCert -ne 'absent')
    serverKey  = ($r.before.serverKey -eq $r.after.serverKey -and $r.before.serverKey -ne 'absent')
    uniqueId   = ($r.before.uniqueId -eq $r.after.uniqueId)
    stateUser  = ($r.before.stateUser -eq $r.after.stateUser -and $r.after.stateUser -eq 'labuser')
}
Note 'writing the report'
[IO.File]::WriteAllText((Join-Path $Out 'report-upgrade.json'), ($r | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding $false))
