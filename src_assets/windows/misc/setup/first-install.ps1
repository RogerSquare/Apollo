# Run by the installer, elevated, before the service is first started.
# Gives a first install the settings and the two starter apps the product is meant to have.
# An install that already has settings or an app list is left exactly as it is.
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
param(
    [Parameter(Mandatory = $true)][string]$InstallDir,
    [string]$FileStem = 'pythia-host',
    [string]$LegacyFileStem = 'sunshine'
)
$ErrorActionPreference = 'Stop'

$config = Join-Path $InstallDir 'config'
New-Item -ItemType Directory -Force $config | Out-Null
$utf8 = New-Object Text.UTF8Encoding $false

# Settings. Every device that streams gets a screen of its own, in the shape it asks for:
# that is what lets a headset choose 21:9 or 32:9 without touching the monitor on the desk.
$conf = Join-Path $config "$FileStem.conf"
$legacyConf = Join-Path $config "$LegacyFileStem.conf"
if (-not (Test-Path $conf) -and -not (Test-Path $legacyConf)) {
    $lines = @(
        'headless_mode = enabled'
    )
    [IO.File]::WriteAllText($conf, ($lines -join "`n") + "`n", $utf8)
    Write-Host "Wrote first settings to $conf"
} else {
    Write-Host 'Settings exist already: left as they are'
}

# The starter apps. Games are added by the tray app from the Steam library.
$apps = Join-Path $config 'apps.json'
if (-not (Test-Path $apps)) {
    $closeGame = 'powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + (Join-Path $InstallDir 'scripts\close-steam-game.ps1') + '"'
    $list = [ordered]@{
        env  = @{}
        apps = @(
            [ordered]@{
                name                    = 'Desktop'
                'image-path'            = 'desktop.png'
                'allow-client-commands' = $false
                'virtual-display'       = $true
                # Leaving the desktop ends it, so its screen does not linger.
                'terminate-on-pause'    = $true
            },
            [ordered]@{
                name              = 'Steam Big Picture'
                # Undo commands run last to first: the game Big Picture started is closed, then Big Picture.
                'prep-cmd'        = @(
                    [ordered]@{ do = ''; undo = 'steam://close/bigpicture'; elevated = $false },
                    [ordered]@{ do = ''; undo = $closeGame; elevated = $false }
                )
                detached          = @('steam://open/bigpicture')
                'image-path'      = 'steam.png'
                'virtual-display' = $true
            }
        )
    }
    [IO.File]::WriteAllText($apps, ($list | ConvertTo-Json -Depth 6), $utf8)
    Write-Host "Wrote the starter apps to $apps"
} else {
    Write-Host 'An app list exists already: left as it is'
}
