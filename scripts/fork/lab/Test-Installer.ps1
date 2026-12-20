# Runs an installer through the lab VM and brings back what it did. Self-elevates (one UAC prompt).
#
#   1. Puts the VM back to its "clean" checkpoint and starts it.
#   2. Copies the installer and guest-test.ps1 into it.
#   3. Has the guest's agent run the test elevated in the signed-in user's own session:
#      install silently, look, uninstall silently, look again.
#   4. Copies the report and the logs out to <Root>\results\<time>, then shuts the VM down.
#
# Make the VM once with New-LabVM.ps1. Log: <Root>\test-installer.log
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
param(
    [string]$Setup = (Join-Path $PSScriptRoot '..\..\..\build-pythia\cpack_artifacts\PythiaHostSetup.exe'),
    [string]$Root = 'D:\Pythia-Lab',
    [string]$VmName = 'Pythia-Lab',
    [int]$TimeoutMinutes = 20,
    [switch]$SkipUninstall,
    [switch]$KeepRunning
)
$ErrorActionPreference = 'Stop'

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Setup', "`"$((Resolve-Path $Setup).Path)`"", '-Root', "`"$Root`"", '-VmName', $VmName, '-TimeoutMinutes', $TimeoutMinutes)
    if ($SkipUninstall) { $argList += '-SkipUninstall' }
    if ($KeepRunning) { $argList += '-KeepRunning' }
    $p = Start-Process powershell.exe -Verb RunAs -ArgumentList $argList -Wait -PassThru
    exit $p.ExitCode
}

$logFile = Join-Path $Root 'test-installer.log'
function Log($m) { $line = "[{0}] {1}" -f (Get-Date -Format s), $m; Write-Host $line; Add-Content $logFile $line }
# First thing, so that a run that got its admin rights can be told from a prompt nobody answered.
Log 'Started with admin rights'

try {
    $Setup = (Resolve-Path $Setup).Path
    $guestTest = Join-Path $PSScriptRoot 'guest-test.ps1'
    $credFile = Join-Path $Root 'lab-credentials.txt'
    # The password is read and used, never shown.
    $pw = ((Get-Content $credFile | Where-Object { $_ -like 'Password*' }) -split ':\s*', 2)[1]
    $user = ((Get-Content $credFile | Where-Object { $_ -like 'Account*' }) -split ':\s*', 2)[1]
    $cred = New-Object pscredential ($user, (ConvertTo-SecureString $pw -AsPlainText -Force))

    Log "Testing $Setup"
    if ((Get-VM -Name $VmName).State -ne 'Off') { Log 'The VM was running: turning it off'; Stop-VM -Name $VmName -TurnOff -Force }
    Restore-VMCheckpoint -VMName $VmName -Name 'clean' -Confirm:$false
    Start-VM -Name $VmName
    Log 'VM back at "clean" and starting'

    $up = $false
    $deadline = (Get-Date).AddMinutes(8)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 8
        try { $up = Invoke-Command -VMName $VmName -Credential $cred -ErrorAction Stop -ScriptBlock { [bool](Get-Process explorer -ErrorAction SilentlyContinue) } } catch { $up = $false }
        if ($up) { break }
    }
    if (-not $up) { throw 'The guest did not sign in within 8 minutes.' }
    Start-Sleep -Seconds 15
    Log 'Guest is signed in'

    $session = New-PSSession -VMName $VmName -Credential $cred
    try {
        Invoke-Command -Session $session -ScriptBlock {
            Remove-Item 'C:\Lab\in\*', 'C:\Lab\out\done.txt', 'C:\Lab\out\report.json' -Force -ErrorAction SilentlyContinue
        }
        Copy-Item $Setup 'C:\Lab\in\' -ToSession $session
        Copy-Item $guestTest 'C:\Lab\in\' -ToSession $session
        $setupName = Split-Path $Setup -Leaf
        $skip = [bool]$SkipUninstall
        Invoke-Command -Session $session -ScriptBlock {
            param($setupName, $skip)
            $line = "& 'C:\Lab\in\guest-test.ps1' -Setup 'C:\Lab\in\$setupName'"
            if ($skip) { $line += ' -SkipUninstall' }
            Set-Content -Path 'C:\Lab\in\job.ps1' -Value $line -Encoding ASCII
            schtasks.exe /run /tn LabJob | Out-Null
        } -ArgumentList $setupName, $skip
    } finally { Remove-PSSession $session }
    Log 'Installer copied in and the test started'

    $done = $false
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 10
        try { $done = Invoke-Command -VMName $VmName -Credential $cred -ErrorAction Stop -ScriptBlock { Test-Path 'C:\Lab\out\done.txt' } } catch { $done = $false }
        if ($done) { break }
    }
    if (-not $done) { Log "The test did not finish within $TimeoutMinutes minutes: taking what there is" }

    $results = Join-Path $Root ('results\' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Force $results | Out-Null
    $session = New-PSSession -VMName $VmName -Credential $cred
    try { Copy-Item 'C:\Lab\out\*' $results -FromSession $session -Recurse -Force } finally { Remove-PSSession $session }
    Log "Results in $results"

    if (-not $KeepRunning) { Stop-VM -Name $VmName -Force; Log 'VM shut down' }
    if (-not $done) { exit 2 }
} catch {
    Log "FAILED: $($_.Exception.Message)"
    exit 1
}
