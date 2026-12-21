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
    [switch]$AcceptNvidiaLicense
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

# Pinned: what was read and reviewed for the research task.
$pins = @{
    StreamingSession = @{ Url = "https://github.com/apple/StreamingSession.git";    Commit = "b8a3b7502f5f3a46553f957ec0a841c6b27ab069" }
    Driver           = @{ Url = "https://github.com/mbucchia/OpenVR-CloudXR.git";   Commit = "" }  # set when first fetched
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
$sample = Get-Source "StreamingSession" $pins.StreamingSession.Url $pins.StreamingSession.Commit
$endpointSrc = Join-Path $work "endpoint-src"
if (Test-Path $endpointSrc) { Remove-Item $endpointSrc -Recurse -Force }
Copy-Item (Join-Path $sample "StreamingSession-WindowsApp") $endpointSrc -Recurse
# The sample's own project wants the .NET Framework 4.7.2 targeting pack and nuget.exe. Ours builds
# the same files with the .NET SDK. Its project file must not sit beside ours: two in one folder
# is an error for some commands.
Remove-Item (Join-Path $endpointSrc "FoveatedStreamingSample.csproj"), (Join-Path $endpointSrc "FoveatedStreamingSample.sln") -ErrorAction SilentlyContinue
Copy-Item (Join-Path $PSScriptRoot "Endpoint.csproj") (Join-Path $endpointSrc "Endpoint.csproj")
$endpoint = Join-Path $Root "endpoint"
$endpointBuild = Join-Path $work "endpoint-out"
Invoke-Checked "building Apple's endpoint" {
    dotnet build (Join-Path $endpointSrc "Endpoint.csproj") -c Release -o $endpointBuild --nologo -v quiet
}
New-Item -ItemType Directory -Force $endpoint | Out-Null
# Only the built program is replaced: NVIDIA's files from an earlier run stay where they are.
Copy-Item (Join-Path $endpointBuild "*") $endpoint -Recurse -Force
$notes.Add("endpoint built: " + (Join-Path $endpoint "FoveatedStreamingSample.exe"))

if (-not $AcceptNvidiaLicense) {
    $notes.Add("NVIDIA's parts were not fetched: the driver and the runtime need -AcceptNvidiaLicense, which is the PC owner's to give")
    $notes | ForEach-Object { Write-Host $_ }
    return
}

# ---- NVIDIA's runtime and Stream Manager, from NVIDIA ----------------------------------------
$downloads = Join-Path $Root "downloads"
New-Item -ItemType Directory -Force $downloads | Out-Null
foreach ($part in $nvidia.Runtime, $nvidia.Manager) {
    $file = Join-Path $downloads $part.File
    if (-not (Test-Path $file)) {
        Write-Host "Downloading $($part.File) from NVIDIA"
        Invoke-WebRequest -UseBasicParsing $part.Url -OutFile $file
    }
    $notes.Add("$($part.File) sha256 " + (Get-FileHash $file -Algorithm SHA256).Hash)
}
$unpacked = Join-Path $work "nvidia"
if (Test-Path $unpacked) { Remove-Item $unpacked -Recurse -Force }
Expand-Archive (Join-Path $downloads $nvidia.Runtime.File) (Join-Path $unpacked "runtime")
Expand-Archive (Join-Path $downloads $nvidia.Manager.File) (Join-Path $unpacked "manager")
# The layout Apple's sample asks for (StreamingSession-WindowsApp\README.md): the Stream Manager
# only finds a runtime inside a folder named after its version.
$server = Join-Path $endpoint "Server"
$runtimeDir = Join-Path $server ("releases\" + $nvidia.Runtime.Version)
if (Test-Path $server) { Remove-Item $server -Recurse -Force }
New-Item -ItemType Directory -Force $runtimeDir | Out-Null
Copy-Item (Join-Path $unpacked "manager\Server\*") $server -Recurse
Copy-Item (Join-Path $unpacked "runtime\*") $runtimeDir -Recurse
Copy-Item (Join-Path $unpacked "manager\SampleClient\NvStreamManagerClient.dll") $endpoint -Force

# ---- the SteamVR driver ------------------------------------------------------------------------
$driverSrc = Get-Source "OpenVR-CloudXR" $pins.Driver.Url $pins.Driver.Commit -Submodules
$msbuild = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" | Select-Object -First 1
if (-not $msbuild) { throw "MSBuild was not found (Visual Studio Build Tools 2022 with the C++ workload is needed)" }
$solution = Get-ChildItem $driverSrc -Filter *.sln | Select-Object -First 1
if (-not $solution) { throw "No solution file in $driverSrc" }
Invoke-Checked "building the SteamVR driver" {
    & $msbuild $solution.FullName -restore -m -nologo -v:minimal -p:Configuration=Release -p:Platform=x64
}
$built = Join-Path $driverSrc "bin\distribution"
if (-not (Test-Path $built)) { throw "The driver build left no $built" }
$driver = Join-Path $Root "driver"
if (Test-Path $driver) { Remove-Item $driver -Recurse -Force }
Copy-Item $built $driver -Recurse
$notes.Add("driver built: $driver")

$notes | Set-Content (Join-Path $Root "built.txt")
$notes | ForEach-Object { Write-Host $_ }
