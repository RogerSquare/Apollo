<#
.SYNOPSIS
Gets and builds the PC pieces of the VR proof run (feat-playhouse-vr-proof-001) into a folder
of their own. Installs nothing and registers nothing: SteamVR, KRVR and the system are untouched.

.DESCRIPTION
Layout under -Root:
  src\StreamingSession   Apple's sample (MIT), at the pinned commit
  src\OpenVR-CloudXR     the SteamVR driver (MIT), at the pinned commit   [needs -AcceptNvidiaLicense]
  downloads\             NVIDIA's runtime and Stream Manager, from NVIDIA  [needs -AcceptNvidiaLicense]
  endpoint\              Apple's Windows endpoint, built; NVIDIA's files added when present
  driver\                the SteamVR driver, built                        [needs -AcceptNvidiaLicense]
  build\                 scratch

Everything of NVIDIA's is behind -AcceptNvidiaLicense. The driver's source pulls in NVIDIA's
CloudXR SDK as a submodule, and the runtime comes from NVIDIA's NGC; both fall under the NVIDIA
CloudXR Software License Agreement:
  https://developer.download.nvidia.com/cloudxr/EULA/NVIDIA_CloudXR_GA_License_without_Data_Collection_25Feb2025.pdf
Pass the switch only when the PC's owner has read and accepted that agreement. Without it, only
Apple's endpoint is fetched and built, which is enough to check that it builds.

.EXAMPLE
powershell -ExecutionPolicy Bypass -File build.ps1
powershell -ExecutionPolicy Bypass -File build.ps1 -AcceptNvidiaLicense
#>
param(
    [string]$Root = "D:\Pythia-VR",
    # The headset app the endpoint advertises itself for.
    [string]$BundleId = "dev.rogersquare.pythia",
    # Play with bare hands. The driver takes hand input only through its own hand tracking, which
    # ships off; and CloudXR presents bare hands a second time, as controllers, so as shipped the two
    # keep swapping. On: hand tracking on, and a tracked hand always stays in control (driver-pythia.patch).
    [bool]$HandTracking = $true,
    # A hand keeps its place as the game's controller also while tracking has lost it for a moment, where
    # it would otherwise be swapped for the controller CloudXR makes of the same hand, and back
    # (driver-pythia.patch). This is what the driver does when Pythia Host says nothing; a Pythia Host that
    # knows about the headset's controllers says hands or controllers itself, as often as it changes.
    [bool]$HandsOnly = $true,
    # The rate the driver tells SteamVR and holds (driver-pythia.patch). 0: guess, as shipped.
    [int]$RefreshRate = 90,
    # Rebuild the driver and nothing else: for when the endpoint is running and its files are in use.
    [switch]$DriverOnly,
    # Build our windowless endpoint and nothing else. It can be built while the sample's is running.
    [switch]$HeadlessOnly,
    [switch]$AcceptNvidiaLicense
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

# Pinned: what was read and reviewed for the research task.
$pins = @{
    StreamingSession = @{ Url = "https://github.com/apple/StreamingSession.git";    Commit = "b8a3b7502f5f3a46553f957ec0a841c6b27ab069" }
    Driver           = @{ Url = "https://github.com/mbucchia/OpenVR-CloudXR.git";   Commit = "1d40058" }
}
$nvidia = @{
    Runtime = @{ Version = "6.2.3"; File = "CloudXR-6.2.3-Win64-sdk.zip"
                 Url = "https://api.ngc.nvidia.com/v2/resources/org/nvidia/cloudxr-runtime/6.2.3/files?redirect=true&path=CloudXR-6.2.3-Win64-sdk.zip" }
    Manager = @{ Version = "6.1.0"; File = "Stream-Manager-6.1.0-win64.zip"
                 Url = "https://api.ngc.nvidia.com/v2/resources/org/nvidia/cloudxr-stream-manager/6.1.0/files?redirect=true&path=Stream-Manager-6.1.0-win64.zip" }
}

$Root = [IO.Path]::GetFullPath($Root).TrimEnd('\')
$src = Join-Path $Root "src"
$work = Join-Path $Root "build"
foreach ($dir in $Root, $src, $work) { New-Item -ItemType Directory -Force $dir | Out-Null }
$notes = New-Object System.Collections.Generic.List[string]

function Invoke-Checked([string]$What, [scriptblock]$Run) {
    & $Run
    if ($LASTEXITCODE) { throw "$What failed with exit code $LASTEXITCODE" }
}

function Get-Source([string]$Name, [string]$Url, [string]$Commit, [switch]$Submodules) {
    $dir = Join-Path $src $Name
    if (-not (Test-Path (Join-Path $dir ".git"))) {
        Invoke-Checked "git clone $Name" { git clone --quiet $Url $dir }
    }
    if ($Commit) {
        Invoke-Checked "git fetch $Name" { git -C $dir fetch --quiet origin }
        Invoke-Checked "git checkout $Name" { git -C $dir checkout --quiet --detach $Commit }
    }
    if ($Submodules) {
        Invoke-Checked "git submodule $Name" { git -C $dir submodule update --init --recursive --quiet }
    }
    $at = (git -C $dir rev-parse HEAD).Trim()
    $notes.Add("$Name at $at")
    $dir
}

# ---- the Pythia VR endpoint: Apple's classes, without the window -------------------------------
$endpoint = Join-Path $Root "endpoint"

# Apple's sample is a window with a Start button, which nothing but a person can press. Its session,
# pairing, discovery and CloudXR classes are separate from the window; ours (endpoint\PythiaVrEndpoint.cs)
# takes the place of the one class that tied them to it, so that Pythia Host can run the endpoint.
function Build-PythiaEndpoint([string]$Sample) {
    $from = Join-Path $Sample "StreamingSession-WindowsApp"
    $dir = Join-Path $work "pythia-endpoint-src"
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
    New-Item -ItemType Directory -Force (Join-Path $dir "apple") | Out-Null
    foreach ($file in "SessionManagementConnection.cs", "CloudXRConnection.cs", "BonjourConnection.cs", "NvCloudXR.cs",
                      "ProcessJobObject.cs", "tcpMessageClasses.cs", "LogBuffer.cs", "FileLogBuffer.cs") {
        Copy-Item (Join-Path $from $file) (Join-Path $dir "apple\$file")
    }
    Copy-Item (Join-Path $PSScriptRoot "endpoint\PythiaVrEndpoint.cs"), (Join-Path $PSScriptRoot "endpoint\PythiaVrEndpoint.csproj") $dir
    # One change to our copy of Apple's files: a dropped connection opened a message box, on the very task
    # that listens for the next connection. With no window and nobody at the PC, the endpoint would wait
    # for that box to be closed for ever. Whoever runs the endpoint has already been told of the drop.
    $path = Join-Path $dir "apple\SessionManagementConnection.cs"
    $text = [IO.File]::ReadAllText($path)
    $box = [regex]'MessageBox\.Show\([\s\S]*?MessageBoxImage\.Error\);'
    if ($box.Matches($text).Count -ne 1) { throw "SessionManagementConnection.cs no longer has its one message box: the sample changed, look at it again" }
    [IO.File]::WriteAllText($path, $box.Replace($text, '/* Pythia: no message box. Nobody is there to close it. */'), (New-Object Text.UTF8Encoding $true))
    $out = Join-Path $work "pythia-endpoint-out"
    Invoke-Checked "building the windowless endpoint" {
        dotnet build (Join-Path $dir "PythiaVrEndpoint.csproj") -c Release -o $out --nologo -v quiet
    }
    New-Item -ItemType Directory -Force $endpoint | Out-Null
    # It goes beside the sample's program, where NVIDIA's files are. The libraries are the same ones the
    # sample uses: one already there (and maybe in use) is left alone.
    Get-ChildItem $out -File | ForEach-Object {
        $to = Join-Path $endpoint $_.Name
        if ($_.Name -like "PythiaVrEndpoint.*" -or -not (Test-Path $to)) { Copy-Item $_.FullName $to -Force }
    }
    $notes.Add("windowless endpoint built: " + (Join-Path $endpoint "PythiaVrEndpoint.exe"))
}

# The game's own frame rate, for the headset's panel: a small program that asks SteamVR (stats\PythiaVrStats.cs).
# Ours alone; it loads SteamVR's library from the SteamVR on the PC when it runs.
function Build-PythiaStats {
    $out = Join-Path $work "pythia-stats-out"
    Invoke-Checked "building the VR numbers program" {
        dotnet build (Join-Path $PSScriptRoot "stats\PythiaVrStats.csproj") -c Release -o $out --nologo -v quiet
    }
    New-Item -ItemType Directory -Force $endpoint | Out-Null
    Get-ChildItem $out -File -Filter "PythiaVrStats.*" | ForEach-Object { Copy-Item $_.FullName (Join-Path $endpoint $_.Name) -Force }
    $notes.Add("VR numbers program built: " + (Join-Path $endpoint "PythiaVrStats.exe"))
}

if ($HeadlessOnly) {
    Build-PythiaEndpoint (Get-Source "StreamingSession" $pins.StreamingSession.Url $pins.StreamingSession.Commit)
    Build-PythiaStats
    $notes | ForEach-Object { Write-Host $_ }
    return
}

# ---- Apple's Windows endpoint, as a window: for looking at, and for comparison ------------------
if (-not $DriverOnly) {
$sample = Get-Source "StreamingSession" $pins.StreamingSession.Url $pins.StreamingSession.Commit
$endpointSrc = Join-Path $work "endpoint-src"
if (Test-Path $endpointSrc) { Remove-Item $endpointSrc -Recurse -Force }
Copy-Item (Join-Path $sample "StreamingSession-WindowsApp") $endpointSrc -Recurse
# The sample's own project wants the .NET Framework 4.7.2 targeting pack and nuget.exe. Ours builds
# the same files with the .NET SDK. Its project file must not sit beside ours: two in one folder
# is an error for some commands.
Remove-Item (Join-Path $endpointSrc "FoveatedStreamingSample.csproj"), (Join-Path $endpointSrc "FoveatedStreamingSample.sln") -ErrorAction SilentlyContinue
Copy-Item (Join-Path $PSScriptRoot "Endpoint.csproj") (Join-Path $endpointSrc "Endpoint.csproj")
# Two changes to our copy of the sample, none to Apple's files in src\:
# - it starts with our app's bundle ID filled in, so there is nothing to type on the PC;
# - its "Fix" button is switched off. It would make CloudXR the OpenXR runtime for the whole PC,
#   which belongs to whatever VR software is installed (KRVR here). The SteamVR driver loads
#   CloudXR from its own folder and does not need it.
function Edit-Copy([string]$File, [string]$Old, [string]$New) {
    $path = Join-Path $endpointSrc $File
    $text = [IO.File]::ReadAllText($path)
    if (-not $text.Contains($Old)) { throw "$File no longer contains '$Old': the sample changed, look at it again" }
    [IO.File]::WriteAllText($path, $text.Replace($Old, $New), (New-Object Text.UTF8Encoding $true))
}
Edit-Copy "Properties\Settings.Designer.cs" 'DefaultSettingValueAttribute("com.company.placeHolderBundleID")' "DefaultSettingValueAttribute(`"$BundleId`")"
Edit-Copy "MainWindow.xaml" '<Button Content="Fix"' '<Button Content="Fix" IsEnabled="False" ToolTip="Switched off for this test: it would change the OpenXR runtime for the whole PC"'
$endpointBuild = Join-Path $work "endpoint-out"
Invoke-Checked "building Apple's endpoint" {
    dotnet build (Join-Path $endpointSrc "Endpoint.csproj") -c Release -o $endpointBuild --nologo -v quiet
}
New-Item -ItemType Directory -Force $endpoint | Out-Null
# Only the built program is replaced: NVIDIA's files from an earlier run stay where they are.
Copy-Item (Join-Path $endpointBuild "*") $endpoint -Recurse -Force
$notes.Add("endpoint built: " + (Join-Path $endpoint "FoveatedStreamingSample.exe"))
Build-PythiaEndpoint $sample
Build-PythiaStats
}

if ($DriverOnly -and -not $AcceptNvidiaLicense) { throw "-DriverOnly needs -AcceptNvidiaLicense: the driver is built on NVIDIA's SDK" }
if (-not $AcceptNvidiaLicense) {
    $notes.Add("NVIDIA's parts were not fetched: the driver and the runtime need -AcceptNvidiaLicense, which is the PC owner's to give")
    $notes | ForEach-Object { Write-Host $_ }
    return
}

# ---- the SteamVR driver's source, with NVIDIA's SDK as a submodule ---------------------------
$driverSrc = Get-Source "OpenVR-CloudXR" $pins.Driver.Url $pins.Driver.Commit -Submodules
# Our changes to the driver's code, kept as one patch beside this script and put on clean files. The file
# the patch adds has to be gone first: a patch does not make a file that is already there.
$patch = Join-Path $PSScriptRoot "driver-pythia.patch"
Invoke-Checked "resetting the patched files" { git -C $driverSrc checkout --quiet -- driver_cloudxr/HmdDriver.cpp driver_cloudxr/HandDriver.cpp driver_cloudxr/ControllerDriver.cpp }
$addedFile = Join-Path $driverSrc "driver_cloudxr\PythiaHost.h"
if (Test-Path $addedFile) { Remove-Item $addedFile -Force }
Invoke-Checked "applying driver-pythia.patch" { git -C $driverSrc apply $patch }
$notes.Add("driver source carries driver-pythia.patch")
# The endpoint's runtime and the one the driver loads should be the same version: take the one
# the driver was written against, when NVIDIA still offers it.
$sdkVersion = Join-Path $driverSrc "external\cloudxr\runtime\VERSION"
if (Test-Path $sdkVersion) {
    $wanted = (Get-Content $sdkVersion -Raw).Trim()
    if ($wanted -match '^\d+\.\d+\.\d+$' -and $wanted -ne $nvidia.Runtime.Version) {
        $notes.Add("runtime version taken from the driver's SDK: $wanted (the script's own was $($nvidia.Runtime.Version))")
        $nvidia.Runtime.Version = $wanted
        $nvidia.Runtime.File = "CloudXR-$wanted-Win64-sdk.zip"
        $nvidia.Runtime.Url = "https://api.ngc.nvidia.com/v2/resources/org/nvidia/cloudxr-runtime/$wanted/files?redirect=true&path=CloudXR-$wanted-Win64-sdk.zip"
    }
}

# ---- NVIDIA's runtime and Stream Manager, from NVIDIA ----------------------------------------
function Test-Zip([string]$File) {
    if (-not (Test-Path $File) -or (Get-Item $File).Length -lt 1000) { return $false }
    $head = New-Object byte[] 2
    $stream = [IO.File]::OpenRead($File)
    try { [void]$stream.Read($head, 0, 2) } finally { $stream.Dispose() }
    $head[0] -eq 0x50 -and $head[1] -eq 0x4B   # "PK"
}
$downloads = Join-Path $Root "downloads"
New-Item -ItemType Directory -Force $downloads | Out-Null
foreach ($part in $nvidia.Runtime, $nvidia.Manager) {
    $file = Join-Path $downloads $part.File
    if (-not (Test-Zip $file)) {
        Write-Host "Downloading $($part.File) from NVIDIA"
        # NVIDIA's address answers with a redirect to the file. curl follows it; Windows
        # PowerShell's own web request kept the redirect's few bytes instead.
        & curl.exe -sSL --fail -o $file $part.Url
        if ($LASTEXITCODE) { throw "Downloading $($part.File) failed (curl exit code $LASTEXITCODE)" }
        if (-not (Test-Zip $file)) { throw "$($part.File) from NVIDIA is not a zip file" }
    }
    $notes.Add("$($part.File) sha256 " + (Get-FileHash $file -Algorithm SHA256).Hash)
}
$unpacked = Join-Path $work "nvidia"
if (Test-Path $unpacked) { Remove-Item $unpacked -Recurse -Force }
Expand-Archive (Join-Path $downloads $nvidia.Runtime.File) (Join-Path $unpacked "runtime")
Expand-Archive (Join-Path $downloads $nvidia.Manager.File) (Join-Path $unpacked "manager")
if (-not $DriverOnly) {
# The layout Apple's sample asks for (StreamingSession-WindowsApp\README.md): the Stream Manager
# only finds a runtime inside a folder named after its version.
$server = Join-Path $endpoint "Server"
$runtimeDir = Join-Path $server ("releases\" + $nvidia.Runtime.Version)
if (Test-Path $server) { Remove-Item $server -Recurse -Force }
New-Item -ItemType Directory -Force $runtimeDir | Out-Null
Copy-Item (Join-Path $unpacked "manager\Server\*") $server -Recurse
Copy-Item (Join-Path $unpacked "runtime\*") $runtimeDir -Recurse
Copy-Item (Join-Path $unpacked "manager\SampleClient\NvStreamManagerClient.dll") $endpoint -Force
$notes.Add("endpoint has NVIDIA's Stream Manager $($nvidia.Manager.Version) and runtime $($nvidia.Runtime.Version)")
}

# ---- the SteamVR driver, built ---------------------------------------------------------------
$msbuild = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" | Select-Object -First 1
if (-not $msbuild) { throw "MSBuild was not found (Visual Studio Build Tools 2022 with the C++ workload is needed)" }
$solution = Get-ChildItem $driverSrc -Filter *.sln | Select-Object -First 1
if (-not $solution) { throw "No solution file in $driverSrc" }
# The driver's project lists its one NuGet package the old way (packages.config), which a plain
# build does not fetch and nuget.exe is not on this PC: MSBuild can, when asked like this.
Invoke-Checked "fetching the driver's NuGet package" {
    & $msbuild $solution.FullName -t:Restore -p:RestorePackagesConfig=true -nologo -v:minimal -p:Configuration=Release -p:Platform=x64
}
Invoke-Checked "building the SteamVR driver" {
    & $msbuild $solution.FullName -m -nologo -v:minimal -p:Configuration=Release -p:Platform=x64
}
$built = Join-Path $driverSrc "bin\distribution"
if (-not (Test-Path $built)) { throw "The driver build left no $built" }
$driver = Join-Path $Root "driver"
if (Test-Path $driver) { Remove-Item $driver -Recurse -Force }
Copy-Item $built $driver -Recurse
# The driver loads the runtime from its own folder: give it the same files the endpoint has.
$driverBin = Join-Path $driver "bin\win64"
if (-not (Test-Path $driverBin)) { throw "The built driver has no bin\win64 folder" }
Get-ChildItem (Join-Path $unpacked "runtime") -File | Where-Object Extension -ne ".lib" | Copy-Item -Destination $driverBin -Force
# The hand of someone holding a Touch controller, as SteamVR itself poses it: read from the SteamVR on
# this PC (its own file of hand poses for that controller), so Valve's figures are not kept in this repo.
#
# Gives: Wrist (seven numbers as text: where the wrist bone is, seen from the controller's tracked point),
# Rest and Trigger (31 bones x 7 numbers each, as one line of text: the resting grip, and the same with the
# index finger pulled), in the form a SteamVR driver gives bones for a right hand. Nothing when the file is
# not there or is not what is expected.
function Get-TouchHandPose {
    $pathsFile = Join-Path $env:LOCALAPPDATA "openvr\openvrpaths.vrpath"
    if (-not (Test-Path $pathsFile)) { return $null }
    $runtime = @((Get-Content $pathsFile -Raw | ConvertFrom-Json).runtime)[0]
    if (-not $runtime) { return $null }
    $file = Join-Path $runtime "drivers\oculus\resources\anims\touch_poses_right.glb"
    if (-not (Test-Path $file)) { return $null }
    $bytes = [IO.File]::ReadAllBytes($file)
    if ($bytes.Length -lt 28 -or [Text.Encoding]::ASCII.GetString($bytes, 0, 4) -ne "glTF") { return $null }
    $jsonLength = [BitConverter]::ToUInt32($bytes, 12)
    $doc = [Text.Encoding]::UTF8.GetString($bytes, 20, $jsonLength) | ConvertFrom-Json
    $binary = 20 + $jsonLength + 8

    # The 31 bones follow "REF:Root" in the file, in SteamVR's own order: root, wrist, thumb (4), index,
    # middle, ring and little finger (5 each), then five helper bones.
    $nodes = @($doc.nodes)
    $root = -1
    for ($i = 0; $i -lt $nodes.Count; $i++) { if ($nodes[$i].name -eq "REF:Root") { $root = $i } }
    $animation = @($doc.animations)[0]
    if ($root -lt 0 -or $nodes.Count -lt $root + 31 -or -not $animation) { return $null }
    if ($nodes[$root + 1].name -ne "REF:wrist_r" -or $nodes[$root + 6].name -notlike "REF:finger_index_*") { return $null }

    # Where each bone's numbers start in the file, and how many poses it has.
    $samplers = @($animation.samplers); $accessors = @($doc.accessors); $views = @($doc.bufferViews)
    $track = @{}
    foreach ($channel in @($animation.channels)) {
        $accessor = $accessors[$samplers[$channel.sampler].output]
        $view = $views[$accessor.bufferView]
        $track["$($channel.target.node) $($channel.target.path)"] = @{
            At = $binary + [int]$view.byteOffset + [int]$accessor.byteOffset; Count = [int]$accessor.count
        }
    }
    $poses = [int](($track.Values | ForEach-Object { $_.Count } | Measure-Object -Maximum).Maximum)
    if ($poses -lt 1) { return $null }

    # One bone in one pose: x y z, then its turn as x y z w. A bone the poses do not move keeps the
    # file's standing figures, which are in hundredths of the poses' unit.
    $read = {
        param([int]$index, [int]$pose)
        $node = $root + $index
        $out = New-Object 'double[]' 7
        $out[6] = 1
        $t = $track["$node translation"]; $r = $track["$node rotation"]
        if ($t) {
            $f = [Math]::Min($pose, $t.Count - 1)
            for ($k = 0; $k -lt 3; $k++) { $out[$k] = [BitConverter]::ToSingle($bytes, $t.At + 4 * (3 * $f + $k)) }
        } elseif ($nodes[$node].translation) {
            for ($k = 0; $k -lt 3; $k++) { $out[$k] = 100 * [double]@($nodes[$node].translation)[$k] }
        }
        if ($r) {
            $f = [Math]::Min($pose, $r.Count - 1)
            for ($k = 0; $k -lt 4; $k++) { $out[3 + $k] = [BitConverter]::ToSingle($bytes, $r.At + 4 * (4 * $f + $k)) }
        } elseif ($nodes[$node].rotation) {
            for ($k = 0; $k -lt 4; $k++) { $out[3 + $k] = [double]@($nodes[$node].rotation)[$k] }
        }
        return ,$out
    }
    # How far a bone turns between two poses, in degrees.
    $turned = {
        param([double[]]$a, [double[]]$b)
        $dot = [Math]::Abs($a[3] * $b[3] + $a[4] * $b[4] + $a[5] * $b[5] + $a[6] * $b[6])
        return 2 * [Math]::Acos([Math]::Min(1.0, $dot)) * 180 / [Math]::PI
    }

    # Where the index fingertip is in a pose, seen from the controller's tracked point: each bone is given
    # relative to the one before it, so the chain from the wrist is followed out to the tip.
    $times = {
        param([double[]]$a, [double[]]$b)       # two turns, one after the other (x y z w)
        return , @(($a[3] * $b[0] + $a[0] * $b[3] + $a[1] * $b[2] - $a[2] * $b[1]),
                   ($a[3] * $b[1] - $a[0] * $b[2] + $a[1] * $b[3] + $a[2] * $b[0]),
                   ($a[3] * $b[2] + $a[0] * $b[1] - $a[1] * $b[0] + $a[2] * $b[3]),
                   ($a[3] * $b[3] - $a[0] * $b[0] - $a[1] * $b[1] - $a[2] * $b[2]))
    }
    $indexTip = {
        param([int]$pose)
        $p = @(0.0, 0.0, 0.0); $q = @(0.0, 0.0, 0.0, 1.0)
        foreach ($b in 1, 6, 7, 8, 9, 10) {
            $v = & $read $b $pose
            if ($b -eq 1) { $v = @(-$v[0], $v[1], -$v[2], $v[5], $v[6], -$v[3], -$v[4]) }
            $moved = & $times (& $times $q @($v[0], $v[1], $v[2], 0.0)) @(-$q[0], -$q[1], -$q[2], $q[3])
            $p = @(($p[0] + $moved[0]), ($p[1] + $moved[1]), ($p[2] + $moved[2]))
            $q = & $times $q @($v[3], $v[4], $v[5], $v[6])
        }
        return , $p
    }
    # The middle of a Touch's grip, seen from the same point (SteamVR's own figure, openxr_grip).
    $grip = @(-0.007, -0.00182941, 0.1019482)
    $fromGrip = {
        param([double[]]$p)
        return [Math]::Sqrt([Math]::Pow($p[0] - $grip[0], 2) + [Math]::Pow($p[1] - $grip[1], 2) + [Math]::Pow($p[2] - $grip[2], 2))
    }

    # The pose with the trigger pulled: of the poses in which the thumb and the other fingers stay where
    # they rest, the one that brings the index fingertip nearest the grip. (Another such pose takes the
    # finger off the trigger and points it; that one moves the tip away.)
    $otherBones = @(2, 3, 4) + (11..14) + (16..19) + (21..24)
    $rest = 0..30 | ForEach-Object { , (& $read $_ 0) }
    $restTip = & $fromGrip (& $indexTip 0)
    $trigger = 0; $nearest = 0.002
    for ($pose = 1; $pose -lt $poses; $pose++) {
        $others = 0.0
        foreach ($b in $otherBones) { $others += & $turned $rest[$b] (& $read $b $pose) }
        if ($others -ge 15) { continue }
        $nearer = $restTip - (& $fromGrip (& $indexTip $pose))
        if ($nearer -gt $nearest) { $nearest = $nearer; $trigger = $pose }
    }

    # As a driver gives them. The file looks down +z and a driver's bones look down -z: half a turn about
    # y for the bones that hang from the root (the wrist and the five helper bones). The rest are given
    # relative to the bone before them, and stay as they are.
    $asDriver = {
        param([int]$pose)
        $words = New-Object 'System.Collections.Generic.List[string]'
        for ($b = 0; $b -le 30; $b++) {
            $v = & $read $b $pose
            if ($b -eq 1 -or $b -ge 26) { $v = @(-$v[0], $v[1], -$v[2], $v[5], $v[6], -$v[3], -$v[4]) }
            foreach ($number in $v) { $words.Add(([double]$number).ToString("0.00000", [Globalization.CultureInfo]::InvariantCulture)) }
        }
        return ($words -join " ")
    }
    $restWords = & $asDriver 0
    $numbers = $restWords.Split(" ")
    $wrist = [ordered]@{}
    $names = "px", "py", "pz", "qx", "qy", "qz", "qw"
    for ($k = 0; $k -lt 7; $k++) { $wrist[$names[$k]] = $numbers[7 + $k] }
    return @{ Wrist = $wrist; Rest = $restWords; Trigger = (& $asDriver $trigger); TriggerPose = $trigger; Poses = $poses }
}

# SteamVR's own open hand, every finger held straight, as one line of text like the poses above: 31 bones
# x 7 numbers (x y z, then the turn as x y z w). The driver shows a game the hand that holds one of the
# headset's controllers with each finger somewhere between this and the hand on a Touch. Only the fingers'
# turns are used from it, each given relative to the bone before, so nothing is turned round here as it is
# for the bones that hang from the root above. Nothing when the file is not there or not what is expected.
function Get-OpenHandPose {
    $pathsFile = Join-Path $env:LOCALAPPDATA "openvr\openvrpaths.vrpath"
    if (-not (Test-Path $pathsFile)) { return $null }
    $runtime = @((Get-Content $pathsFile -Raw | ConvertFrom-Json).runtime)[0]
    if (-not $runtime) { return $null }
    $file = Join-Path $runtime "resources\anims\hand_right_poses.glb"
    if (-not (Test-Path $file)) { return $null }
    $bytes = [IO.File]::ReadAllBytes($file)
    if ($bytes.Length -lt 28 -or [Text.Encoding]::ASCII.GetString($bytes, 0, 4) -ne "glTF") { return $null }
    $jsonLength = [BitConverter]::ToUInt32($bytes, 12)
    $doc = [Text.Encoding]::UTF8.GetString($bytes, 20, $jsonLength) | ConvertFrom-Json
    $binary = 20 + $jsonLength + 8

    $nodes = @($doc.nodes)
    $root = -1
    for ($i = 0; $i -lt $nodes.Count; $i++) { if ($nodes[$i].name -eq "REF:Root") { $root = $i } }
    $animation = @($doc.animations)[0]
    if ($root -lt 0 -or $nodes.Count -lt $root + 31 -or -not $animation) { return $null }
    if ($nodes[$root + 1].name -ne "REF:wrist_r" -or $nodes[$root + 6].name -notlike "REF:finger_index_*") { return $null }

    $samplers = @($animation.samplers); $accessors = @($doc.accessors); $views = @($doc.bufferViews)
    $track = @{}
    foreach ($channel in @($animation.channels)) {
        $accessor = $accessors[$samplers[$channel.sampler].output]
        $view = $views[$accessor.bufferView]
        $track["$($channel.target.node) $($channel.target.path)"] = $binary + [int]$view.byteOffset + [int]$accessor.byteOffset
    }

    # The first pose in the file is the open hand (checked when this was written: each fingertip as far from
    # its knuckle as the finger is long).
    $words = New-Object 'System.Collections.Generic.List[string]'
    for ($b = 0; $b -le 30; $b++) {
        $node = $root + $b
        $v = New-Object 'double[]' 7
        $v[6] = 1
        $t = $track["$node translation"]; $r = $track["$node rotation"]
        if ($t) { for ($k = 0; $k -lt 3; $k++) { $v[$k] = [BitConverter]::ToSingle($bytes, $t + 4 * $k) } }
        elseif ($nodes[$node].translation) { for ($k = 0; $k -lt 3; $k++) { $v[$k] = 100 * [double]@($nodes[$node].translation)[$k] } }
        if ($r) { for ($k = 0; $k -lt 4; $k++) { $v[3 + $k] = [BitConverter]::ToSingle($bytes, $r + 4 * $k) } }
        elseif ($nodes[$node].rotation) { for ($k = 0; $k -lt 4; $k++) { $v[3 + $k] = [double]@($nodes[$node].rotation)[$k] } }
        foreach ($number in $v) { $words.Add(([double]$number).ToString("0.00000", [Globalization.CultureInfo]::InvariantCulture)) }
    }
    return ($words -join " ")
}

# A controller profile of our own for a bare hand, put beside the driver's other profiles. SteamLink's hand
# profile, which the driver uses otherwise, has no thumbstick. Ours (hand-profile\ beside this script) adds
# one and maps it onto the controllers games know. A profile also needs two binding files, one for SteamVR's
# own menus and one for old games; those are made here from SteamVR's own for a tracked hand, so Valve's
# files are not kept in this repo. True when everything is in place.
function Install-HandProfile([string]$Driver) {
    $own = Join-Path $PSScriptRoot "hand-profile"
    $pathsFile = Join-Path $env:LOCALAPPDATA "openvr\openvrpaths.vrpath"
    if (-not (Test-Path $own) -or -not (Test-Path $pathsFile)) { return $false }
    $runtime = @((Get-Content $pathsFile -Raw | ConvertFrom-Json).runtime)[0]
    if (-not $runtime) { return $false }
    $theirs = Join-Path $runtime "drivers\vrlink\resources\input"
    $menus = Join-Path $theirs "vrcompositor_bindings_svl_hand_interaction_augmented.json"
    $legacy = Join-Path $theirs "legacy_bindings_svl_hand_interaction_augmented.json"
    if (-not (Test-Path $menus) -or -not (Test-Path $legacy)) { return $false }

    $to = Join-Path $Driver "resources\input"
    Copy-Item (Join-Path $own "pythia_hand_profile.json"), (Join-Path $own "pythia_hand_remapping.json") -Destination $to -Force
    $text = [IO.File]::ReadAllText($menus).Replace("svl_hand_interaction_augmented", "pythia_hand")
    [IO.File]::WriteAllText((Join-Path $to "vrcompositor_binding_pythia_hand.json"), $text)

    # Old games read a controller's stick as "axis 0": give them the thumbstick there.
    $stick = ""
    foreach ($hand in "left", "right") {
        $stick += '{"inputs":{"position":{"output":"/actions/legacy/in/' + $hand + '_axis0_value"},' +
            '"click":{"output":"/actions/legacy/in/' + $hand + '_axis0_press"},' +
            '"touch":{"output":"/actions/legacy/in/' + $hand + '_axis0_touch"}},' +
            '"mode":"joystick","path":"/user/hand/' + $hand + '/input/thumbstick"},'
    }
    $text = [IO.File]::ReadAllText($legacy).Replace("svl_hand_interaction_augmented", "pythia_hand")
    $text = ([regex]'("sources"\s*:\s*\[)').Replace($text, ('${1}' + $stick), 1)
    [IO.File]::WriteAllText((Join-Path $to "legacy_binding_pythia_hand.json"), $text)
    return $true
}

# The driver's own defaults, in our copy of it: SteamVR's settings file is not touched.
$defaults = Join-Path $driver "resources\settings\default.vrsettings"
if (-not (Test-Path $defaults)) { throw "The built driver has no resources\settings\default.vrsettings" }
$text = [IO.File]::ReadAllText($defaults)
$off = '"enable_hand_tracking": false'
$on = '"enable_hand_tracking": true'
if ($HandTracking) {
    if ($text.Contains($off)) { [IO.File]::WriteAllText($defaults, $text.Replace($off, $on)) }
    elseif (-not $text.Contains($on)) { throw "default.vrsettings has no enable_hand_tracking setting: the driver changed, look at it again" }
}
if ($RefreshRate -gt 0) {
    $text = [IO.File]::ReadAllText($defaults)
    $last = '"running_start": 1'
    if (-not $text.Contains($last)) { throw "default.vrsettings no longer ends with ${last}: the driver changed, look at it again" }
    [IO.File]::WriteAllText($defaults, $text.Replace($last, "$last,`r`n    `"fixed_refresh_rate`": $RefreshRate"))
}
if ($HandTracking) {
    $text = [IO.File]::ReadAllText($defaults)
    $last = '"running_start": 1'
    if (-not $text.Contains($last)) { throw "default.vrsettings no longer has ${last}: the driver changed, look at it again" }
    # A game without bindings for bare hands is told by SteamVR that each hand is an Oculus Touch, and draws
    # its gun and glove for one. hand_pose_like 2: the "controller" sits in the hand exactly as SteamVR's own
    # pose of a hand on a Touch has it. hand_skeleton 1: the game is given that same hand, holding the
    # controller, for the glove it draws. The pose is read here from the SteamVR on this PC. Without that
    # file, hand_pose_like 1 (the same from an estimate) and the wearer's own fingers.
    $pose = Get-TouchHandPose
    $added = "$last,`r`n    `"prefer_hands`": true,`r`n    `"hands_only`": $(if ($HandsOnly) { 'true' } else { 'false' }),`r`n    `"hand_pose_like`": $(if ($pose) { 2 } else { 1 })"
    if ($pose) {
        foreach ($name in $pose.Wrist.Keys) { $added += ",`r`n    `"touch_wrist_$name`": $($pose.Wrist[$name])" }
        $added += ",`r`n    `"touch_hand_pose`": `"$($pose.Rest)`",`r`n    `"touch_hand_trigger`": `"$($pose.Trigger)`""
        $added += ",`r`n    `"hand_skeleton`": 1"
        # The hand that holds one of the headset's controllers, finger by finger: the hand on a Touch above,
        # with each finger opened toward SteamVR's open hand by as much as the wearer's own is.
        # controller_fingers 0 switches it off.
        $open = Get-OpenHandPose
        if ($open) { $added += ",`r`n    `"open_hand_pose`": `"$open`",`r`n    `"controller_fingers`": 1" }
    }
    # hand_settings_file: where Pythia Host keeps the hand numbers and choices for the driver, once it does.
    # Until that file is there, the driver goes by SteamVR's own settings.
    $handFile = (Join-Path $env:ProgramData "Pythia Host\vr-hands.txt").Replace("\", "/")
    $added += ",`r`n    `"hand_settings_file`": `"$handFile`""
    # hand_profile 1: the hand goes by a controller profile of our own, which has a thumbstick.
    $ownProfile = Install-HandProfile $driver
    if ($ownProfile) { $added += ",`r`n    `"hand_profile`": 1" }
    [IO.File]::WriteAllText($defaults, $text.Replace($last, $added))
}
$notes.Add("driver built: $driver (runtime $($nvidia.Runtime.Version) beside it, hand tracking $(if ($HandTracking) { "on, hands stay in control, held as $(if ($pose) { 'SteamVR poses a hand on a Touch' } else { 'an estimate of a hand on a Touch' })" } else { 'as shipped, off' }), refresh rate $(if ($RefreshRate -gt 0) { "held at $RefreshRate Hz" } else { 'guessed' }))")

$notes | Set-Content (Join-Path $Root "built.txt")
$notes | ForEach-Object { Write-Host $_ }
