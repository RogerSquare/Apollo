# Runs inside the lab VM, elevated, in the signed-in user's session (see New-LabVM.ps1).
# Installs the product on a clean Windows, lets the tray's setup window open by itself, and
# goes through it the way a person would, by pressing its buttons through Windows' UI
# Automation: the check that stops on a PC without a graphics card that makes video, the desk
# monitor choice against the host's stored setting, and pairing with stand-in devices
# (pair-client.ps1), a wrong PIN included. A picture of the window is kept at each step.
# Everything it sees goes to C:\Lab\out\report-firstrun.json.
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
param(
    [Parameter(Mandatory = $true)][string]$Setup,
    [string]$Out = 'C:\Lab\out',
    [string]$In = 'C:\Lab\in',
    [string]$InstallDir = 'C:\Program Files\Pythia Host',
    [string]$Name = 'Pythia Host',
    [string]$TrayExe = 'PythiaHostTray',
    [string]$FileStem = 'pythia-host'
)
$ErrorActionPreference = 'Continue'

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System; using System.Net; using System.Security.Cryptography.X509Certificates;
public class LabTrustLoopback : ICertificatePolicy {
    public bool CheckValidationResult(ServicePoint sp, X509Certificate cert, WebRequest req, int problem) { return req.RequestUri.IsLoopback; }
}
"@
[Net.ServicePointManager]::CertificatePolicy = New-Object LabTrustLoopback
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$AE = [System.Windows.Automation.AutomationElement]
$Scope = [System.Windows.Automation.TreeScope]
$report = [ordered]@{}
$script:shots = 0
$progress = Join-Path $Out 'progress.txt'
function Note([string]$m) { Add-Content -Path $progress -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) }

function Invoke-Bounded([string]$label, [string]$file, [string[]]$arguments, [int]$seconds) {
    $from = Get-Date
    Note "$label starting"
    $p = Start-Process $file -ArgumentList $arguments -PassThru
    $null = $p.Handle
    if ($p.WaitForExit($seconds * 1000)) {
        Note ("$label finished with exit code {0} after {1} s" -f $p.ExitCode, [int]((Get-Date) - $from).TotalSeconds)
        return $p.ExitCode
    }
    Note "$label did not finish within $seconds s"
    return 'timed out'
}
function Get-Web([string]$url) {
    try {
        $req = [Net.WebRequest]::Create($url); $req.Timeout = 6000; $req.AllowAutoRedirect = $false
        $resp = $req.GetResponse(); $code = [int]$resp.StatusCode; $resp.Close(); return $code
    } catch [Net.WebException] {
        if ($_.Exception.Response) { return [int]$_.Exception.Response.StatusCode }
        return 0
    } catch { return 0 }
}
# The host's local interface, with the token it leaves for programs on this PC. The token is
# used here and written nowhere.
function Api([string]$method, [string]$path, $body) {
    try {
        $token = (Get-Content (Join-Path $env:ProgramData "$Name\api.token") -Raw).Trim()
        $req = [Net.WebRequest]::Create("https://localhost:47990/$path")
        $req.Method = $method
        $req.Timeout = 8000
        $req.Headers.Add('X-Pythia-Token', $token)
        if ($null -ne $body) {
            $bytes = [Text.Encoding]::UTF8.GetBytes(($body | ConvertTo-Json -Compress))
            $req.ContentType = 'application/json'
            $req.ContentLength = $bytes.Length
            $s = $req.GetRequestStream(); $s.Write($bytes, 0, $bytes.Length); $s.Close()
        }
        $resp = $req.GetResponse()
        $text = (New-Object IO.StreamReader($resp.GetResponseStream())).ReadToEnd()
        $resp.Close()
        return $text | ConvertFrom-Json
    } catch { return $null }
}

# ---- the window, as Windows' UI Automation sees it ------------------------------------------
function By-Id($root, [string]$id) {
    return $root.FindFirst($Scope::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty, $id)))
}
function Find-Setup {
    $windows = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window)
    foreach ($w in $AE::RootElement.FindAll($Scope::Children, $windows)) {
        try { if ($w.Current.Name -eq $Name -and (By-Id $w 'MainButton')) { return $w } } catch { }
    }
    return $null
}
function Wait-Setup([int]$seconds) {
    $until = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $until) {
        $w = Find-Setup
        if ($w) { return $w }
        Start-Sleep -Milliseconds 500
    }
    return $null
}
function Wait-NoSetup([int]$seconds) {
    $until = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $until) {
        if (-not (Find-Setup)) { return $true }
        Start-Sleep -Milliseconds 300
    }
    return $false
}
function Get-Texts($w) {
    $texts = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
    $all = @()
    foreach ($t in $w.FindAll($Scope::Descendants, $texts)) { try { if ($t.Current.Name) { $all += "$($t.Current.Name)" } } catch { } }
    return $all
}
function Get-Button($w, [string]$id) {
    $b = By-Id $w $id
    if (-not $b) { return 'absent' }
    return '{0}{1}' -f $b.Current.Name, $(if ($b.Current.IsEnabled) { '' } else { ' (off)' })
}
function Get-Status($w) { $s = By-Id $w 'StatusText'; if ($s) { return "$($s.Current.Name)" } else { return '' } }
function Get-Page($w) {
    return [ordered]@{
        status = Get-Status $w
        main   = Get-Button $w 'MainButton'
        other  = Get-Button $w 'OtherButton'
        back   = Get-Button $w 'BackButton'
        texts  = @(Get-Texts $w)
    }
}
function Press($w, [string]$id) {
    $b = By-Id $w $id
    if (-not $b) { Note "no $id to press"; return $false }
    if (-not $b.Current.IsEnabled) { Note "$id is off"; return $false }
    $b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    return $true
}
function Wait-For($w, [string]$pattern, [int]$seconds) {
    $until = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $until) {
        try { if ((((Get-Texts $w) + (Get-Status $w)) -join ' | ') -match $pattern) { return $true } } catch { }
        Start-Sleep -Milliseconds 300
    }
    return $false
}
function Set-Digits($w, [string]$digits) {
    foreach ($i in 0..3) {
        $box = By-Id $w ("D{0}" -f ($i + 1))
        $box.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue([string]$digits[$i])
    }
}
function Test-Selected($w, [string]$id) {
    $r = By-Id $w $id
    if (-not $r) { return 'absent' }
    return [bool]$r.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
}
function Save-Shot($w, [string]$name) {
    try {
        try { $w.SetFocus() } catch { }
        Start-Sleep -Milliseconds 400
        $r = $w.Current.BoundingRectangle
        $bmp = New-Object Drawing.Bitmap ([int]$r.Width), ([int]$r.Height)
        $g = [Drawing.Graphics]::FromImage($bmp)
        $g.CopyFromScreen([int]$r.X, [int]$r.Y, 0, 0, $bmp.Size)
        $g.Dispose()
        $script:shots++
        $bmp.Save((Join-Path $Out ('{0:00}-{1}.png' -f $script:shots, $name)), [Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
    } catch { Note "picture $name failed: $_" }
}
function Get-Tray { return @(Get-Process $TrayExe -ErrorAction SilentlyContinue) }
function Get-Devices {
    $h = Api 'GET' 'api/host' $null
    if (-not $h) { return @('no answer') }
    return @($h.devices | ForEach-Object { '{0} can_play={1}' -f $_.name, $_.can_play })
}
function Start-Device([string]$pin, [string]$device, [string]$log) {
    return Start-Process powershell -WindowStyle Hidden -PassThru -ArgumentList @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $In 'pair-client.ps1'),
        '-Pin', $pin, '-Name', "`"$device`"", '-Log', "`"$log`"")
}
function Get-DeviceResult([string]$log, $process) {
    if ($process -and -not $process.WaitForExit(40000)) { return 'still running after 40 s' }
    $last = Get-Content $log -ErrorAction SilentlyContinue | Where-Object { $_ -match 'RESULT:' } | Select-Object -Last 1
    if ($last) { return ("$last" -replace '^.*RESULT:\s*', '') } else { return 'no result line' }
}

# ---- install ----------------------------------------------------------------------------------
$os = Get-CimInstance Win32_OperatingSystem
$report.windows = '{0} build {1}' -f $os.Caption, $os.BuildNumber
$report.computer = $env:COMPUTERNAME
$report.installExitCode = Invoke-Bounded 'install' $Setup @('/S') 240

Note 'waiting for the setup window to open by itself'
$w = Wait-Setup 120
$report.openedByItself = [bool]$w
$report.trayRunning = (Get-Tray).Count
if (-not $w) {
    Note 'the setup window did not open'
} else {
    # ---- step 1: the check. This VM has no graphics card that makes video. ---------------
    [void](Wait-For $w 'Graphics card' 20)
    Start-Sleep -Seconds 2
    [void](Wait-For $w 'Step 1' 20)
    Start-Sleep -Seconds 3
    Save-Shot $w 'first-start-check'
    $report.check = Get-Page $w
    $report.hostSays = Api 'GET' 'api/host' $null
    Note 'pressing Check again'
    $report.checkAgainPressed = Press $w 'OtherButton'
    Start-Sleep -Seconds 4
    $report.checkAfterAgain = Get-Page $w

    Note 'closing the window; the tray has to stay'
    try { $w.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() } catch { Note "close failed: $_" }
    $report.closed = Wait-NoSetup 10
    Start-Sleep -Seconds 2
    $report.trayAfterClose = (Get-Tray).Count
}

# ---- the later steps, reached the way the tray's own menu reaches them --------------------------
$tray = Join-Path $InstallDir "tray\$TrayExe.exe"
$policyBefore = Api 'GET' 'api/host-policy' $null
$report.monitorBefore = if ($policyBefore) { $policyBefore.global.display } else { 'no answer' }

Note 'opening the window at While you play'
Start-Process $tray -ArgumentList '--setup=play'
$w = Wait-Setup 30
$report.openedAtPlay = [bool]$w
if ($w) {
    [void](Wait-For $w 'While you play' 15)
    Start-Sleep -Seconds 2
    Save-Shot $w 'play'
    $report.play = Get-Page $w
    $report.playMonitorOffChosen = Test-Selected $w 'MonitorOff'
    $report.playSpeakersAsked = [bool](By-Id $w 'SpeakersMute')

    Note 'choosing Leave it on, then Next'
    (By-Id $w 'MonitorOn').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 500
    Save-Shot $w 'play-leave-it-on'
    $report.playNextPressed = Press $w 'MainButton'
    $report.reachedPair = Wait-For $w 'Pair your Vision Pro' 15
    Start-Sleep -Seconds 2
    $policyAfter = Api 'GET' 'api/host-policy' $null
    $report.monitorAfter = if ($policyAfter) { $policyAfter.global.display } else { 'no answer' }
    $conf = Join-Path $InstallDir "config\$FileStem.conf"
    $report.monitorInSettingsFile = @(Get-Content $conf -ErrorAction SilentlyContinue | Where-Object { $_ -match 'host_display_policy' } | ForEach-Object { "$_" })

    # ---- pairing --------------------------------------------------------------------------
    Save-Shot $w 'pair-waiting'
    $report.pair = Get-Page $w

    Note 'digits with nobody asking'
    Set-Digits $w '1234'
    Start-Sleep -Milliseconds 500
    $report.pairButtonWithFourDigits = Get-Button $w 'MainButton'
    [void](Press $w 'MainButton')
    $report.nobodyAsking = Wait-For $w 'No headset is asking to pair' 15
    Save-Shot $w 'pair-nobody-asking'

    Note 'a device asks; the wrong digits are typed'
    $log1 = Join-Path $Out 'device-wrong-pin.log'
    $d1 = Start-Device '4712' 'Lab Headset' $log1
    $report.askingShown = Wait-For $w 'Lab Headset is asking to pair' 40
    $report.askingStatus = Get-Status $w
    $report.hostWhileAsking = (Api 'GET' 'api/host' $null).pairing
    Save-Shot $w 'pair-asking'
    Set-Digits $w '0000'
    Start-Sleep -Milliseconds 400
    [void](Press $w 'MainButton')
    $report.wrongPinSaid = Wait-For $w 'That did not pair' 30
    Save-Shot $w 'pair-wrong-digits'
    $report.wrongPinDevice = Get-DeviceResult $log1 $d1
    $report.devicesAfterWrongPin = Get-Devices

    Note 'another device asks straight after; the right digits are typed'
    $log2 = Join-Path $Out 'device-one.log'
    $d2 = Start-Device '4712' 'Lab Headset One' $log2
    $report.oneAsking = Wait-For $w 'Lab Headset One is asking to pair' 40
    Set-Digits $w '4712'
    Start-Sleep -Milliseconds 400
    [void](Press $w 'MainButton')
    $report.onePairedSaid = Wait-For $w 'Lab Headset One is paired' 30
    Save-Shot $w 'pair-first-device'
    $report.oneDevice = Get-DeviceResult $log2 $d2
    $report.pairAfterOne = Get-Page $w

    Note 'a second device: after the first, a device gets rights only if it is given them'
    $log3 = Join-Path $Out 'device-two.log'
    $d3 = Start-Device '9034' 'Lab Headset Two' $log3
    $report.twoAsking = Wait-For $w 'Lab Headset Two is asking to pair' 40
    Set-Digits $w '9034'
    Start-Sleep -Milliseconds 400
    [void](Press $w 'MainButton')
    $report.twoPairedSaid = Wait-For $w 'Lab Headset Two is paired' 30
    Save-Shot $w 'pair-second-device'
    $report.twoDevice = Get-DeviceResult $log3 $d3

    Note 'a third device, its PIN given the old way, with no rights asked for'
    $log4 = Join-Path $Out 'device-three.log'
    $d4 = Start-Device '5566' 'Lab Console' $log4
    $report.threeAsking = Wait-For $w 'Lab Console is asking to pair' 40
    $given = Api 'POST' 'api/pin' @{ pin = '5566'; name = '' }
    $report.threePinGivenOldWay = if ($given) { $given.status } else { 'no answer' }
    $report.threeDevice = Get-DeviceResult $log4 $d4
    $report.threeNoted = Wait-For $w 'Lab Console may connect but not start games' 20
    Save-Shot $w 'pair-third-may-only-look'
    $report.pairAfterThree = Get-Page $w
    $report.devices = Get-Devices
    $state = Join-Path $InstallDir "config\$FileStem-state.json"
    try {
        $report.rightsInStateFile = @((Get-Content $state -Raw | ConvertFrom-Json).root.named_devices | ForEach-Object { '{0} perm={1}' -f $_.name, $_.perm })
    } catch { $report.rightsInStateFile = @("unreadable: $_") }

    # ---- ready ----------------------------------------------------------------------------
    Note 'Next, to Ready'
    $report.pairNextPressed = Press $w 'MainButton'
    $report.reachedReady = Wait-For $w 'Put the headset on and pick a game' 15
    Start-Sleep -Seconds 2
    Save-Shot $w 'ready'
    $report.ready = Get-Page $w
    Note 'Done'
    [void](Press $w 'MainButton')
    $report.closedByDone = Wait-NoSetup 10
    Start-Sleep -Seconds 2
    $report.trayAfterDone = (Get-Tray).Count
}

# ---- a second start of the tray is not a first start ------------------------------------------
Note 'restarting the tray: the window must not open again by itself'
Get-Tray | ForEach-Object { try { $_.Kill() } catch { } }
Start-Sleep -Seconds 2
# Through Explorer, so that it runs as the signed-in user and not elevated, as at sign-in.
Start-Process explorer.exe -ArgumentList "`"$tray`""
Start-Sleep -Seconds 12
$report.trayAfterRestart = (Get-Tray).Count
$report.openedAgainOnSecondStart = [bool](Find-Setup)

Note 'asking for the window by name: it opens at the first step'
Start-Process $tray -ArgumentList '--setup'
$w = Wait-Setup 20
$report.openedWhenAskedFor = [bool]$w
if ($w) {
    [void](Wait-For $w 'Step 1' 15)
    Start-Sleep -Seconds 3
    $report.checkWhenAskedFor = Get-Status $w
    try { $w.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() } catch { }
}

# ---- what the programs wrote ---------------------------------------------------------------------
$trayLog = Join-Path $env:LOCALAPPDATA "$Name\$FileStem-tray.log"
if (Test-Path $trayLog) {
    Copy-Item $trayLog (Join-Path $Out 'tray.log') -Force
    $report.trayLog = @(Get-Content $trayLog | ForEach-Object { "$_" } | Where-Object { $_ -match 'Setup|ERROR|WARN|starting' } | Select-Object -First 40)
}
$hostLog = Join-Path $InstallDir "config\$FileStem.log"
if (Test-Path $hostLog) { Copy-Item $hostLog (Join-Path $Out 'host.log') -Force }

Note 'writing the report'
[IO.File]::WriteAllText((Join-Path $Out 'report-firstrun.json'), ($report | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding $false))
