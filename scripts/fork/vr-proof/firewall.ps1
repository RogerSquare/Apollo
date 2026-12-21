<#
.SYNOPSIS
Lets the VR proof run's three programs be reached from the local network, and takes that away again.

.DESCRIPTION
  add      inbound rules for the endpoint, NVIDIA's Stream Manager and CloudXR service in -Root,
           from the local subnet only, on every network profile (this PC's Wi-Fi is set "Public")
  remove   deletes those rules
  status   lists them

Without rules Windows asks about each program the first time it listens, in a window that is
easy to miss with a headset on, and whose default leaves a "Public" network blocked.
add and remove need administrator rights and ask for them once (one Windows prompt on this PC's
own screen). Nothing else on the firewall is touched: every rule made here is named
"Pythia VR test: ..." and only rules with that name are removed.

.EXAMPLE
powershell -ExecutionPolicy Bypass -File firewall.ps1 add
#>
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet("add", "remove", "status")]
    [string]$Action,
    [string]$Root = "D:\Pythia-VR"
)

$ErrorActionPreference = "Stop"
$Root = [IO.Path]::GetFullPath($Root).TrimEnd('\')
$prefix = "Pythia VR test: "
$programs = [ordered]@{
    "endpoint"       = Join-Path $Root "endpoint\FoveatedStreamingSample.exe"
    "Stream Manager" = Join-Path $Root "endpoint\Server\NvStreamManager.exe"
    "CloudXR"        = Join-Path $Root "endpoint\Server\CloudXrService.exe"
}

function Get-OurRules { Get-NetFirewallRule -DisplayName "$prefix*" -ErrorAction SilentlyContinue }

if ($Action -eq "status") {
    $rules = @(Get-OurRules)
    if ($rules.Count -eq 0) { Write-Host "No '$prefix...' rules." }
    else { $rules | Sort-Object DisplayName | ForEach-Object { Write-Host ("{0}  enabled={1}  {2}" -f $_.DisplayName, $_.Enabled, $_.Action) } }
    return
}

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
    # One prompt. If it is turned down or times out, nothing has been changed.
    $arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" $Action -Root `"$Root`""
    try { $run = Start-Process powershell -Verb RunAs -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden }
    catch { throw "Administrator rights were not given; the firewall is unchanged" }
    if ($run.ExitCode) { throw "The elevated run failed with exit code $($run.ExitCode)" }
    & $PSCommandPath status -Root $Root
    return
}

Get-OurRules | Remove-NetFirewallRule
if ($Action -eq "add") {
    foreach ($name in $programs.Keys) {
        $program = $programs[$name]
        if (-not (Test-Path $program)) { throw "$program is missing. Run build.ps1 -AcceptNvidiaLicense first" }
        foreach ($protocol in "TCP", "UDP") {
            New-NetFirewallRule -DisplayName "$prefix$name ($protocol)" -Direction Inbound -Action Allow `
                -Program $program -Protocol $protocol -RemoteAddress LocalSubnet -Profile Any | Out-Null
        }
    }
}
