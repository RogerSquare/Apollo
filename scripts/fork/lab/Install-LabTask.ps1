# One-time setup so that lab test runs need no admin prompt. Self-elevates (one UAC prompt).
#
#   1. Copies Run-LabTest.ps1 to C:\Program Files\Pythia Lab, which only administrators can
#      change. A non-elevated program can read it and cannot alter or replace it.
#   2. Registers the scheduled task "Pythia Lab Test" for the signed-in user, to run that copy
#      with admin rights when started.
#
# After this, any program running as this user can start the task without a prompt. What the
# task can be made to do is only what Run-LabTest.ps1 does: see that file's header.
# To change the runner later, run this again (one prompt). To remove all of it without a
# prompt, put the word RemoveTask in D:\Pythia-Lab\inbox\job.txt and start the task.
# Log: D:\Pythia-Lab\lab-task.log
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
param(
    [string]$Root = 'D:\Pythia-Lab',
    [string]$TaskName = 'Pythia Lab Test',
    [string]$AdminDir = 'C:\Program Files\Pythia Lab'
)
$ErrorActionPreference = 'Stop'

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"")
    $p = Start-Process powershell.exe -Verb RunAs -ArgumentList $argList -Wait -PassThru
    exit $p.ExitCode
}

New-Item -ItemType Directory -Force $Root | Out-Null
$logFile = Join-Path $Root 'lab-task.log'
function Log($m) { $line = "[{0}] {1}" -f (Get-Date -Format s), $m; Write-Host $line; Add-Content $logFile $line }
Log 'Setup started with admin rights'

try {
    $source = Join-Path $PSScriptRoot 'Run-LabTest.ps1'
    if (-not (Test-Path $source)) { throw "No Run-LabTest.ps1 beside this script." }
    New-Item -ItemType Directory -Force $AdminDir | Out-Null
    $runner = Join-Path $AdminDir 'Run-LabTest.ps1'
    Copy-Item $source $runner -Force
    # Said outright, whatever the folder would inherit: administrators and the system may change
    # it, everyone else may only read and run it.
    & icacls.exe $AdminDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' | Out-Null
    & icacls.exe $AdminDir /setowner '*S-1-5-32-544' /T | Out-Null
    Log "Runner copied to $runner"

    $user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    $action = New-ScheduledTaskAction -Execute (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') `
        -Argument ('-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "{0}"' -f $runner)
    $who = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Hours 3)
    Register-ScheduledTask -TaskName $TaskName -Action $action -Principal $who -Settings $settings -Force `
        -Description 'Runs the Pythia Host installer test in the Pythia-Lab virtual machine. Started on demand; see Run-LabTest.ps1.' | Out-Null
    $task = Get-ScheduledTask -TaskName $TaskName
    Log ("Task '{0}' registered for the signed-in user, run level {1}" -f $task.TaskName, $task.Principal.RunLevel)
    Log 'Setup done'
} catch {
    Log "SETUP FAILED: $($_.Exception.Message)"
    exit 1
}
