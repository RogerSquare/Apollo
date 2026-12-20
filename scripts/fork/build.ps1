# Build the host with MSYS2 UCRT64 (C:\msys64). Output: <BuildDir>\PythiaHost.exe, tools and assets.
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
# The version comes from cmake/prep/branding.cmake unless -Version gives another. It is read at
# configure time; pass -Reconfigure after changing it.
param([switch]$Reconfigure, [string]$Msys = 'C:\msys64', [string]$Version = '', [string]$BuildDir = 'build')
# Not 'Stop': WinPS 5.1 turns native stderr (cmake MESSAGE) into terminating errors.
# Failures are caught via $LASTEXITCODE instead.
$ErrorActionPreference = 'Continue'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if ($Version) { $env:BRANCH = 'main'; $env:BUILD_VERSION = $Version } else { Remove-Item Env:BUILD_VERSION -ErrorAction SilentlyContinue }
$env:MSYSTEM = 'UCRT64'
$env:CHERE_INVOKING = '1'
Push-Location $repo
try {
    $bash = Join-Path $Msys 'usr\bin\bash.exe'
    if ($Reconfigure -or -not (Test-Path (Join-Path $BuildDir 'build.ninja'))) {
        & $bash -lc "cmake -B '$BuildDir' -G Ninja -S . -DCMAKE_BUILD_TYPE=Release -DBUILD_DOCS=OFF -DBUILD_TESTS=OFF -DCMAKE_POLICY_VERSION_MINIMUM=3.5"
        if ($LASTEXITCODE) { throw "configure failed ($LASTEXITCODE)" }
    }
    & $bash -lc "ninja -C '$BuildDir'"
    if ($LASTEXITCODE) { throw "build failed ($LASTEXITCODE)" }
} finally { Pop-Location }
