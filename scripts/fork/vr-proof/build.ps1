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
    # The rate the driver tells SteamVR and holds (driver-pythia.patch). 0: guess, as shipped.
    [int]$RefreshRate = 90,
    # Rebuild the driver and nothing else: for when the endpoint is running and its files are in use.
    [switch]$DriverOnly,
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

# ---- Apple's Windows endpoint ---------------------------------------------------------------
$endpoint = Join-Path $Root "endpoint"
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
}

if ($DriverOnly -and -not $AcceptNvidiaLicense) { throw "-DriverOnly needs -AcceptNvidiaLicense: the driver is built on NVIDIA's SDK" }
if (-not $AcceptNvidiaLicense) {
    $notes.Add("NVIDIA's parts were not fetched: the driver and the runtime need -AcceptNvidiaLicense, which is the PC owner's to give")
    $notes | ForEach-Object { Write-Host $_ }
    return
}

# ---- the SteamVR driver's source, with NVIDIA's SDK as a submodule ---------------------------
$driverSrc = Get-Source "OpenVR-CloudXR" $pins.Driver.Url $pins.Driver.Commit -Submodules
# Our one change to the driver's code, kept as a patch beside this script and put on a clean file.
$patch = Join-Path $PSScriptRoot "driver-pythia.patch"
Invoke-Checked "resetting the patched files" { git -C $driverSrc checkout --quiet -- driver_cloudxr/HmdDriver.cpp driver_cloudxr/HandDriver.cpp }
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
# Where the wrist of a hand holding a Touch controller is, seen from the controller's tracked point: the
# first pose in SteamVR's own file of hand poses for that controller. Read from the SteamVR on this PC, so
# Valve's figures are not kept in this repo. Seven numbers as text, or nothing when the file is not there.
function Get-TouchWristPose {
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
    $nodes = @($doc.nodes)
    $wrist = -1
    for ($i = 0; $i -lt $nodes.Count; $i++) { if ($nodes[$i].name -eq "REF:wrist_r") { $wrist = $i } }
    $animation = @($doc.animations)[0]
    if ($wrist -lt 0 -or -not $animation) { return $null }
    $read = {
        param([string]$what, [int]$count)
        $channel = @($animation.channels) | Where-Object { $_.target.node -eq $wrist -and $_.target.path -eq $what } | Select-Object -First 1
        if (-not $channel) { return }
        $accessor = @($doc.accessors)[@($animation.samplers)[$channel.sampler].output]
        $view = @($doc.bufferViews)[$accessor.bufferView]
        $at = $binary + [int]$view.byteOffset + [int]$accessor.byteOffset
        0..($count - 1) | ForEach-Object { [BitConverter]::ToSingle($bytes, $at + 4 * $_) }
    }
    $p = @(& $read "translation" 3)
    $q = @(& $read "rotation" 4)
    if ($p.Count -ne 3 -or $q.Count -ne 4) { return $null }
    # The file looks down +z and a driver's bones look down -z: half a turn about y, for place and turn.
    $values = [ordered]@{ px = -$p[0]; py = $p[1]; pz = -$p[2]; qx = $q[2]; qy = $q[3]; qz = -$q[0]; qw = -$q[1] }
    $out = [ordered]@{}
    foreach ($name in $values.Keys) {
        $out[$name] = ([double]$values[$name]).ToString("0.000000", [Globalization.CultureInfo]::InvariantCulture)
    }
    return $out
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
    # pose of a hand on a Touch has it; the numbers are read here from the SteamVR on this PC. Without that
    # file, hand_pose_like 1: the same from an estimate.
    $pose = Get-TouchWristPose
    $added = "$last,`r`n    `"prefer_hands`": true,`r`n    `"hand_pose_like`": $(if ($pose) { 2 } else { 1 })"
    if ($pose) { foreach ($name in $pose.Keys) { $added += ",`r`n    `"touch_wrist_$name`": $($pose[$name])" } }
    [IO.File]::WriteAllText($defaults, $text.Replace($last, $added))
}
$notes.Add("driver built: $driver (runtime $($nvidia.Runtime.Version) beside it, hand tracking $(if ($HandTracking) { "on, hands stay in control, held as $(if ($pose) { 'SteamVR poses a hand on a Touch' } else { 'an estimate of a hand on a Touch' })" } else { 'as shipped, off' }), refresh rate $(if ($RefreshRate -gt 0) { "held at $RefreshRate Hz" } else { 'guessed' }))")

$notes | Set-Content (Join-Path $Root "built.txt")
$notes | ForEach-Object { Write-Host $_ }
