# Build the installer, PythiaHostSetup.exe, from a finished build of the host.
#
#   1. Publishes the tray app with everything it needs to run (no .NET install on the target PC)
#      into <build>\package-extra\tray.
#   2. Takes the virtual Steam Controller's driver package, its certificate and WinUHid.dll from
#      a sibling checkout of WinUHid, when that has a build, into <build>\package-extra.
#      Without one the installer is still made; it then offers no virtual Steam Controller.
#   3. Takes the virtual screen driver's two programs, SudoVDA.dll and nefconc.exe, from
#      -ScreenDriver: the repository has the driver's .inf, catalog and certificate but ignores
#      every .dll and .exe. By default they come from an install on this PC. The DLL is checked
#      against the driver's signed catalog, so a wrong one stops the build.
#   4. Runs CPack (NSIS). Result: <build>\cpack_artifacts\PythiaHostSetup.exe
#
# Run scripts\fork\build.ps1 (or your own build into -BuildDir) first.
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
param(
    [string]$BuildDir = (Join-Path $PSScriptRoot '..\..\build'),
    [string]$WinUHid = (Join-Path $PSScriptRoot '..\..\..\winuhid\build'),
    [string]$ScreenDriver = '',
    [string]$Msys = 'C:\msys64'
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$BuildDir = (Resolve-Path $BuildDir).Path
if (-not (Test-Path (Join-Path $BuildDir 'CPackConfig.cmake'))) { throw "No configured build at $BuildDir" }
$extra = Join-Path $BuildDir 'package-extra'
if (Test-Path $extra) { Remove-Item $extra -Recurse -Force }
New-Item -ItemType Directory -Force $extra | Out-Null

Write-Host 'Publishing the tray app'
$tray = Join-Path $extra 'tray'
& dotnet publish (Join-Path $repo 'tray\ApolloTray') -c Release -r win-x64 --self-contained true -o $tray -nologo -v q
if ($LASTEXITCODE) { throw "The tray did not publish (dotnet $LASTEXITCODE)" }
Get-ChildItem $tray -Filter *.pdb -File | Remove-Item -Force

$driver = Join-Path $WinUHid 'Release\x64\WinUHid Driver'
if (Test-Path (Join-Path $driver 'WinUHidDriver.inf')) {
    Write-Host 'Taking the WinUHid driver package'
    $dest = Join-Path $extra 'winuhid'
    New-Item -ItemType Directory -Force $dest | Out-Null
    foreach ($name in 'WinUHidDriver.inf', 'WinUHidDriver.dll', 'WinUHidDriver.cat') { Copy-Item (Join-Path $driver $name) $dest -Force }
    $cer = Get-ChildItem $WinUHid -Filter *.cer -File | Select-Object -First 1
    if ($cer) {
        # The package must be signed with the certificate that goes with it, or Windows refuses it.
        $signer = (Get-AuthenticodeSignature (Join-Path $dest 'WinUHidDriver.cat')).SignerCertificate
        $given = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 $cer.FullName
        if ($null -eq $signer -or $signer.Thumbprint -ne $given.Thumbprint) { throw 'The driver package is not signed with the certificate found beside it.' }
        Copy-Item $cer.FullName (Join-Path $dest 'winuhid.cer') -Force
    }
    Copy-Item (Join-Path $WinUHid 'Release\x64\WinUHid.dll') $extra -Force
} else {
    Write-Host "No WinUHid build at ${WinUHid}: the installer will offer no virtual Steam Controller"
}

if (-not $ScreenDriver) {
    $ScreenDriver = @('C:\Program Files\Pythia Host\drivers\sudovda', 'C:\Program Files\Apollo\drivers\sudovda') |
        Where-Object { Test-Path (Join-Path $_ 'SudoVDA.dll') } | Select-Object -First 1
}
if (-not $ScreenDriver -or -not (Test-Path (Join-Path $ScreenDriver 'nefconc.exe'))) {
    throw 'SudoVDA.dll and nefconc.exe were not found. Give their folder with -ScreenDriver (they ship in the installer of Apollo, under drivers\sudovda).'
}
Write-Host "Taking the virtual screen driver's programs from $ScreenDriver"
# The catalog in the repository is what the installer ships and what Windows checks the DLL
# against, so the DLL has to be the one that catalog was made for. A folder whose own catalog
# is the same file, and whose DLL Windows accepts as signed, is that DLL.
$treeCat = Join-Path $repo 'src_assets\windows\drivers\sudovda\sudovda.cat'
$theirCat = Join-Path $ScreenDriver 'sudovda.cat'
if (-not (Test-Path $theirCat) -or (Get-FileHash $theirCat).Hash -ne (Get-FileHash $treeCat).Hash) {
    throw "The driver in $ScreenDriver is not the one the repository's catalog was made for (sudovda.cat differs)."
}
$signature = Get-AuthenticodeSignature (Join-Path $ScreenDriver 'SudoVDA.dll')
if ($signature.Status -ne 'Valid') {
    throw "Windows does not accept SudoVDA.dll in $ScreenDriver as signed ($($signature.Status)). Take it from a PC where the driver is installed."
}
$screen = Join-Path $extra 'sudovda'
New-Item -ItemType Directory -Force $screen | Out-Null
foreach ($name in 'SudoVDA.dll', 'nefconc.exe') { Copy-Item (Join-Path $ScreenDriver $name) $screen -Force }

Write-Host 'Running CPack'
$env:MSYSTEM = 'UCRT64'
$unix = '/' + $BuildDir.Substring(0, 1).ToLower() + $BuildDir.Substring(2).Replace('\', '/')
& (Join-Path $Msys 'usr\bin\bash.exe') -lc "cd '$unix' && cpack -G NSIS"
if ($LASTEXITCODE) { throw "CPack failed ($LASTEXITCODE)" }
$setup = Get-ChildItem (Join-Path $BuildDir 'cpack_artifacts') -Filter *.exe -File | Sort-Object LastWriteTime -Descending | Select-Object -First 1
Write-Host ("Installer: {0} ({1:N1} MB)" -f $setup.FullName, ($setup.Length / 1MB))
