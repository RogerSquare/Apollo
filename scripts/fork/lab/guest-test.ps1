# Runs inside the lab VM, elevated, in the signed-in user's session (see New-LabVM.ps1).
# Installs the product silently, looks at what that left on the PC, removes it again and looks
# once more. Everything it sees goes to C:\Lab\out\report.json; logs are copied beside it.
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
param(
    [Parameter(Mandatory = $true)][string]$Setup,
    [string]$Out = 'C:\Lab\out',
    [string]$InstallDir = 'C:\Program Files\Pythia Host',
    [string]$Service = 'PythiaHostService',
    [string]$Name = 'Pythia Host',
    [string]$HostExe = 'PythiaHost',
    [string]$TrayExe = 'PythiaHostTray',
    [string]$FileStem = 'pythia-host',
    [switch]$SkipUninstall
)
$ErrorActionPreference = 'Continue'

Add-Type @"
using System; using System.Net; using System.Runtime.InteropServices; using System.Security.Cryptography.X509Certificates;
public class LabTrustLoopback : ICertificatePolicy {
    public bool CheckValidationResult(ServicePoint sp, X509Certificate cert, WebRequest req, int problem) { return req.RequestUri.IsLoopback; }
}
public static class LabToken {
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(IntPtr token, int cls, out int info, int len, out int ret);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    // 1 elevated, 0 not, -1 could not be read.
    public static int Elevated(int pid) {
        IntPtr p = OpenProcess(0x1000, false, pid);
        if (p == IntPtr.Zero) return -1;
        try {
            IntPtr t;
            if (!OpenProcessToken(p, 0x0008, out t)) return -1;
            try { int v, n; return GetTokenInformation(t, 20, out v, 4, out n) ? (v != 0 ? 1 : 0) : -1; }
            finally { CloseHandle(t); }
        } finally { CloseHandle(p); }
    }
}
"@
[Net.ServicePointManager]::CertificatePolicy = New-Object LabTrustLoopback
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Get-Web([string]$url) {
    try {
        $req = [Net.WebRequest]::Create($url)
        $req.Timeout = 6000
        $req.AllowAutoRedirect = $false
        $resp = $req.GetResponse()
        $code = [int]$resp.StatusCode
        $resp.Close()
        return $code
    } catch [Net.WebException] {
        if ($_.Exception.Response) { return [int]$_.Exception.Response.StatusCode }
        return 0
    } catch { return 0 }
}
function Get-Device([string]$hardwareId) {
    $found = @(Get-PnpDevice -ErrorAction SilentlyContinue | Where-Object { $_.HardwareID -contains $hardwareId })
    if ($found.Count -eq 0) { return 'absent' }
    return (($found | ForEach-Object { '{0} [{1}{2}]' -f $_.FriendlyName, $_.Status, $(if ($_.Problem -and $_.Problem -ne 'CM_PROB_NONE') { ' ' + $_.Problem } else { '' }) }) -join '; ')
}
function Get-Listing([string]$dir) {
    if (-not (Test-Path $dir)) { return @() }
    return @(Get-ChildItem $dir -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
}
function Get-Snapshot {
    $s = [ordered]@{}
    $svc = Get-Service $Service -ErrorAction SilentlyContinue
    $s.service = if ($svc) { '{0}, {1}' -f $svc.Status, $svc.StartType } else { 'absent' }
    $wmi = Get-CimInstance Win32_Service -Filter "Name='$Service'" -ErrorAction SilentlyContinue
    $s.servicePath = if ($wmi) { $wmi.PathName } else { '' }
    $s.serviceShownAs = if ($svc) { $svc.DisplayName } else { '' }
    foreach ($proc in $HostExe, $Service, $TrayExe) {
        $running = @(Get-Process $proc -ErrorAction SilentlyContinue)
        $s["process_$proc"] = if ($running.Count) { ($running | ForEach-Object { 'pid {0} session {1} elevated {2}' -f $_.Id, $_.SessionId, [LabToken]::Elevated($_.Id) }) -join '; ' } else { 'not running' }
    }
    $s.installDir = Get-Listing $InstallDir
    $s.config = Get-Listing (Join-Path $InstallDir 'config')
    $s.tools = Get-Listing (Join-Path $InstallDir 'tools')
    $s.scripts = Get-Listing (Join-Path $InstallDir 'scripts')
    $s.trayFiles = (Get-Listing (Join-Path $InstallDir 'tray')).Count
    $s.drivers = Get-Listing (Join-Path $InstallDir 'drivers')
    $rules = @(Get-NetFirewallRule -DisplayName $Name -ErrorAction SilentlyContinue)
    $s.firewall = if ($rules.Count) { ($rules | ForEach-Object { '{0} {1} enabled={2} {3} program={4}' -f $_.Direction, $_.Action, $_.Enabled, ($_ | Get-NetFirewallPortFilter).Protocol, ($_ | Get-NetFirewallApplicationFilter).Program }) -join '; ' } else { 'none' }
    $s.deviceVirtualScreen = Get-Device 'root\sudomaker\sudovda'
    $s.deviceSteamController = Get-Device 'Root\WinUHid'
    $s.deviceGamepadBus = Get-Device 'Nefarius\ViGEmBus\Gen1'
    $entry = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -eq $Name }
    $s.appsAndFeatures = if ($entry) { ($entry | ForEach-Object { '{0} | {1} | {2} | key {3}' -f $_.DisplayName, $_.Publisher, $_.DisplayVersion, $_.PSChildName }) -join '; ' } else { 'absent' }
    $s.startMenu = @(Get-ChildItem "$env:ProgramData\Microsoft\Windows\Start Menu\Programs", "$env:APPDATA\Microsoft\Windows\Start Menu\Programs" -Recurse -Filter '*.lnk' -ErrorAction SilentlyContinue | Where-Object { $_.FullName -match 'Pythia' } | ForEach-Object { $_.FullName })
    $run = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -ErrorAction SilentlyContinue).$Name
    $s.autostart = if ($run) { $run } else { 'absent' }
    $machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $s.onPath = [bool]($machinePath -like "*$InstallDir*")
    $s.webConsole = Get-Web 'https://localhost:47990/'
    $s.serverInfo = Get-Web 'http://localhost:47989/serverinfo'
    $s.tokenFile = Test-Path (Join-Path $env:ProgramData "$Name\api.token")
    $oldNames = @(Get-ChildItem $InstallDir -Recurse -ErrorAction SilentlyContinue | Where-Object { $_.Name -match 'apollo|sunshine' } | ForEach-Object { $_.FullName.Substring($InstallDir.Length) })
    $s.filesWithOldNames = $oldNames
    return $s
}

$report = [ordered]@{}
$os = Get-CimInstance Win32_OperatingSystem
$report.windows = '{0} build {1}' -f $os.Caption, $os.BuildNumber
$report.setupFile = '{0} ({1:N1} MB)' -f (Split-Path $Setup -Leaf), ((Get-Item $Setup).Length / 1MB)
$report.thisJobElevated = [LabToken]::Elevated($PID)
$report.before = Get-Snapshot

$started = Get-Date
$p = Start-Process $Setup -ArgumentList '/S' -Wait -PassThru
$report.installExitCode = $p.ExitCode
$report.installSeconds = [int]((Get-Date) - $started).TotalSeconds

# Give the service, the web console and the tray up to a minute to come up.
foreach ($try in 1..30) {
    if ((Get-Web 'https://localhost:47990/') -ne 0 -and (Get-Process $TrayExe -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Seconds 2
}
Start-Sleep -Seconds 5
$report.afterInstall = Get-Snapshot

$conf = Join-Path $InstallDir "config\$FileStem.conf"
$report.settings = if (Test-Path $conf) { @(Get-Content $conf) } else { @() }
$appsFile = Join-Path $InstallDir 'config\apps.json'
if (Test-Path $appsFile) {
    try { $report.apps = @((Get-Content $appsFile -Raw | ConvertFrom-Json).apps | ForEach-Object { $_.name }) } catch { $report.apps = @("unreadable: $_") }
}
$hostLog = Join-Path $InstallDir "config\$FileStem.log"
if (Test-Path $hostLog) {
    Copy-Item $hostLog (Join-Path $Out 'host.log') -Force
    $lines = @(Get-Content $hostLog)
    $report.hostLogFirstLine = $lines | Select-Object -First 1
    $report.hostLogProblems = @($lines | Where-Object { $_ -match '\]: (Fatal|Error):' } | Select-Object -First 25)
}
$trayLog = Join-Path $env:LOCALAPPDATA "$Name\$FileStem-tray.log"
if (Test-Path $trayLog) { Copy-Item $trayLog (Join-Path $Out 'tray.log') -Force; $report.trayLog = @(Get-Content $trayLog | Select-Object -First 15) }
$svcLog = Join-Path $env:SystemRoot "Temp\$FileStem-service.log"
if (Test-Path $svcLog) { Copy-Item $svcLog (Join-Path $Out 'service.log') -Force }

if (-not $SkipUninstall) {
    $uninstall = Join-Path $InstallDir 'Uninstall.exe'
    if (Test-Path $uninstall) {
        $started = Get-Date
        # "_?=" keeps the uninstaller in place so that it can be waited for.
        $u = Start-Process $uninstall -ArgumentList '/S', "_?=$InstallDir" -Wait -PassThru
        $report.uninstallExitCode = $u.ExitCode
        $report.uninstallSeconds = [int]((Get-Date) - $started).TotalSeconds
        Start-Sleep -Seconds 5
        $report.afterUninstall = Get-Snapshot
    } else {
        $report.uninstallExitCode = 'no Uninstall.exe'
    }
}

[IO.File]::WriteAllText((Join-Path $Out 'report.json'), ($report | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding $false))
