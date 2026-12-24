# Runs inside the lab VM, elevated, in the signed-in user's session (see New-LabVM.ps1).
# A pass on a PC unlike the one this fork began on: no graphics card that makes video, no
# Steam, and no Handoff. Handoff is what acts on the desk audio setting, so here that setting
# does nothing and must be offered nowhere: not in the setup window, not in the popup by the
# clock, and a streaming device must be told so it leaves its own control out.
# It installs the product, then reads what each part says. Everything it sees goes to
# C:\Lab\out\report-strangers.json, with a picture of each window.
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

# ---- windows, as Windows' UI Automation sees them ---------------------------------------------
function By-Id($root, [string]$id) {
    return $root.FindFirst($Scope::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty, $id)))
}
function By-Name($root, [string]$name) {
    return $root.FindFirst($Scope::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $name)))
}
function Find-Window([string]$marker, [bool]$markerIsId) {
    $windows = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window)
    foreach ($w in $AE::RootElement.FindAll($Scope::Children, $windows)) {
        try {
            if ($w.Current.Name -ne $Name) { continue }
            if ($markerIsId) { if (By-Id $w $marker) { return $w } } else { if (By-Name $w $marker) { return $w } }
        } catch { }
    }
    return $null
}
function Wait-Window([string]$marker, [bool]$markerIsId, [int]$seconds) {
    $until = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $until) {
        $w = Find-Window $marker $markerIsId
        if ($w) { return $w }
        Start-Sleep -Milliseconds 300
    }
    return $null
}
function Get-Texts($w) {
    $texts = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
    $all = @()
    foreach ($t in $w.FindAll($Scope::Descendants, $texts)) { try { if ($t.Current.Name) { $all += "$($t.Current.Name)" } } catch { } }
    return $all
}
function Wait-For($w, [string]$pattern, [int]$seconds) {
    $until = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $until) {
        try { if (((Get-Texts $w) -join ' | ') -match $pattern) { return $true } } catch { }
        Start-Sleep -Milliseconds 300
    }
    return $false
}
function Save-Shot($w, [string]$name, [bool]$focus) {
    try {
        if ($focus) { try { $w.SetFocus() } catch { }; Start-Sleep -Milliseconds 400 }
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
function Close-Window($w) {
    try { $w.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() } catch { Note "close failed: $_" }
}
function Get-Tray { return @(Get-Process $TrayExe -ErrorAction SilentlyContinue) }

# ---- what kind of PC this is ---------------------------------------------------------------------
$os = Get-CimInstance Win32_OperatingSystem
$report.windows = '{0} build {1}' -f $os.Caption, $os.BuildNumber
$report.computer = $env:COMPUTERNAME
$report.displayAdapters = @(Get-CimInstance Win32_VideoController | ForEach-Object { "$($_.Name)" })
$report.steamInstalled = [bool](Test-Path 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam') -or [bool](Test-Path 'HKLM:\SOFTWARE\Valve\Steam')
$run = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -ErrorAction SilentlyContinue
$report.handoffInstalled = [bool]($run -and ($run.PSObject.Properties.Name -contains 'Handoff')) -or [bool](Get-Process Handoff -ErrorAction SilentlyContinue)

# ---- install --------------------------------------------------------------------------------------
$report.installExitCode = Invoke-Bounded 'install' $Setup @('/S') 240
Note 'waiting for the setup window to open by itself'
$w = Wait-Window 'MainButton' $true 120
$report.setupOpenedByItself = [bool]$w
$report.trayRunning = (Get-Tray).Count
if ($w) {
    [void](Wait-For $w 'Step 1' 20)
    Start-Sleep -Seconds 3
    Save-Shot $w 'first-start-check' $true
    Close-Window $w
    Start-Sleep -Seconds 2
}
$tray = Join-Path $InstallDir "tray\$TrayExe.exe"

# ---- what the tray says about this PC, and what it tells devices ----------------------------------
$checkFile = Join-Path $Out 'check-pc.txt'
$report.checkPcExitCode = Invoke-Bounded 'check-pc' $tray @('--check-pc', "`"$checkFile`"") 90
$report.checkPc = @(Get-Content $checkFile -ErrorAction SilentlyContinue | ForEach-Object { "$_" } | Where-Object { $_ -match 'desk sound|streaming devices are told:|steam:|display adapters' })

# ---- what the host has been told, as its web console reads it ------------------------------------
Note 'waiting for the host to hear from the tray about the desk audio setting'
$report.hostDeskSound = 'not said within 90 s'
$until = (Get-Date).AddSeconds(90)
while ((Get-Date) -lt $until) {
    $s = Api 'GET' 'api/session' $null
    if ($s -and ($s.PSObject.Properties.Name -contains 'desk_sound')) { $report.hostDeskSound = [bool]$s.desk_sound; break }
    Start-Sleep -Seconds 2
}
$s = Api 'GET' 'api/session' $null
$report.hostSessionFields = if ($s) { @($s.PSObject.Properties.Name) } else { @('no answer') }

# ---- the setup window's "While you play" step ----------------------------------------------------
Note 'opening the setup window at While you play'
Start-Process $tray -ArgumentList '--setup=play'
$w = Wait-Window 'MainButton' $true 30
$report.playOpened = [bool]$w
if ($w) {
    [void](Wait-For $w 'While you play' 15)
    Start-Sleep -Seconds 2
    Save-Shot $w 'setup-while-you-play' $true
    $report.playSpeakersAsked = [bool](By-Id $w 'SpeakersMute')
    $report.playTexts = @(Get-Texts $w)
    Close-Window $w
    Start-Sleep -Seconds 2
}

# ---- the popup by the clock ----------------------------------------------------------------------
# Starting the tray again with nothing after it asks the running one to show its popup.
Note 'asking the running tray for its popup'
$report.popupTiles = @('popup not found')
foreach ($try in 1..3) {
    Start-Process $tray
    $p = Wait-Window 'Desk monitor' $false 6
    if ($p) {
        $tiles = @()
        foreach ($tile in 'Desk monitor', 'Desk audio', 'Touch mode') { if (By-Name $p $tile) { $tiles += $tile } }
        $report.popupTiles = $tiles
        $report.popupTexts = @(Get-Texts $p)
        Save-Shot $p 'popup' $false
        break
    }
    Note "no popup on try $try"
    Start-Sleep -Seconds 2
}

# ---- what a paired device reads ------------------------------------------------------------------
Note 'a stand-in device pairs and asks for the library, as a headset does'
$deviceLog = Join-Path $Out 'device.log'
$device = Start-Process powershell -WindowStyle Hidden -PassThru -ArgumentList @(
    '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $In 'pair-client.ps1'),
    '-Pin', '4712', '-Name', '"Lab Headset"', '-Log', "`"$deviceLog`"", '-Then', 'library')
$asking = $false
$until = (Get-Date).AddSeconds(40)
while ((Get-Date) -lt $until) {
    $h = Api 'GET' 'api/host' $null
    if ($h -and $h.pairing -and $h.pairing.waiting -gt 0) { $asking = $true; break }
    Start-Sleep -Milliseconds 500
}
$report.deviceAsking = $asking
$given = Api 'POST' 'api/pin' @{ pin = '4712'; name = 'Lab Headset'; rights = 'play' }
$report.pinGiven = if ($given) { $given.status } else { 'no answer' }
if (-not $device.WaitForExit(60000)) { $report.deviceResult = 'still running after 60 s' } else {
    $lines = @(Get-Content $deviceLog -ErrorAction SilentlyContinue | ForEach-Object { "$_" })
    $report.deviceResult = "$($lines | Where-Object { $_ -match 'RESULT:' } | Select-Object -Last 1)" -replace '^.*RESULT:\s*', ''
    $answer = "$($lines | Where-Object { $_ -match 'ANSWER:' } | Select-Object -Last 1)" -replace '^.*ANSWER:\s*', ''
    $report.deviceLibraryAnswer = $answer
    try {
        $library = $answer | ConvertFrom-Json
        $report.deviceToldDeskSound = if ($library.setup -and $library.setup.desk -and ($library.setup.desk.PSObject.Properties.Name -contains 'sound')) { [bool]$library.setup.desk.sound } else { 'not in the answer' }
    } catch { $report.deviceToldDeskSound = 'answer could not be read' }
}

# ---- what the programs wrote -----------------------------------------------------------------------
$trayLog = Join-Path $env:LOCALAPPDATA "$Name\$FileStem-tray.log"
if (Test-Path $trayLog) {
    Copy-Item $trayLog (Join-Path $Out 'tray.log') -Force
    $report.trayLog = @(Get-Content $trayLog | ForEach-Object { "$_" } | Select-Object -First 40)
}
$hostLog = Join-Path $InstallDir "config\$FileStem.log"
if (Test-Path $hostLog) { Copy-Item $hostLog (Join-Path $Out 'host.log') -Force }

Note 'writing the report'
[IO.File]::WriteAllText((Join-Path $Out 'report-strangers.json'), ($report | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding $false))
