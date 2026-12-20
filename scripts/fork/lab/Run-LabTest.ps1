# The lab's runner. Installed once by Install-LabTask.ps1 into C:\Program Files\Pythia Lab, which
# only administrators can change (and whose parent folders they alone can change, so it cannot
# be swapped for another), and started through the scheduled task "Pythia Lab Test", which gives it admin rights
# without a prompt. Because of that it is deliberately narrow. All it can be made to do:
#
#   - put the VM "Pythia-Lab" back to its "clean" checkpoint and start it,
#   - copy the files in <Root>\inbox\guest into the VM's C:\Lab\in (plain files only),
#   - have the VM's own agent run C:\Lab\in\job.ps1 inside the VM,
#   - copy the VM's C:\Lab\out to <Root>\results\<time>, and shut the VM down,
#   - turn the VM off, remove the VM, or remove this task and itself.
#
# Nothing from the inbox is ever run on this PC: it only travels into the VM. What to do is
# read from <Root>\inbox\job.txt as fixed words, one a line (any other line is ignored):
#   NoRestore          do not go back to "clean" first (for a test that builds on the last one)
#   KeepRunning        leave the VM running afterwards
#   TimeoutMinutes=30  how long to wait for the job (1 to 120, default 20)
#   StopVM             only turn the VM off
#   RemoveVM           remove the VM, its checkpoints and its disk files
#   RemoveTask         remove the scheduled task and this folder
#
# State for whoever started it: <Root>\results\last-run.txt. Log: <Root>\lab-task.log
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
$ErrorActionPreference = 'Stop'

$Root = 'D:\Pythia-Lab'
$VmName = 'Pythia-Lab'
$TaskName = 'Pythia Lab Test'
$AdminDir = 'C:\Program Files\Pythia Lab'
$Inbox = Join-Path $Root 'inbox'
$GuestInbox = Join-Path $Inbox 'guest'
$ResultsRoot = Join-Path $Root 'results'
$LogFile = Join-Path $Root 'lab-task.log'
$StateFile = Join-Path $ResultsRoot 'last-run.txt'

New-Item -ItemType Directory -Force $ResultsRoot | Out-Null
function Log($m) { $line = "[{0}] {1}" -f (Get-Date -Format s), $m; Add-Content $LogFile $line }
function Set-State([string]$state, [string]$detail) {
    [IO.File]::WriteAllText($StateFile, ("{0}`r`n{1}`r`n{2}`r`n" -f $state, (Get-Date -Format s), $detail), (New-Object Text.UTF8Encoding $false))
}
function Test-PlainFile($item) {
    # A link or junction could point this run at a file it should not carry anywhere.
    return (-not $item.PSIsContainer) -and (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0)
}

$mutex = New-Object Threading.Mutex($false, 'Global\PythiaLabTest')
if (-not $mutex.WaitOne(0)) { Log 'Another run is in progress: this one does nothing'; exit 3 }

try {
    Log 'Run started'
    Set-State 'running' ''

    # What was asked for: fixed words only.
    $words = @()
    $jobFile = Join-Path $Inbox 'job.txt'
    if ((Test-Path $jobFile) -and (Test-PlainFile (Get-Item $jobFile -Force))) { $words = @(Get-Content $jobFile | ForEach-Object { $_.Trim() }) }
    $noRestore = $words -contains 'NoRestore'
    $keepRunning = $words -contains 'KeepRunning'
    $timeout = 20
    foreach ($w in $words) { if ($w -match '^TimeoutMinutes=(\d{1,3})$') { $timeout = [Math]::Min(120, [Math]::Max(1, [int]$Matches[1])) } }
    Log ("Asked for: {0}" -f $(if ($words.Count) { ($words | Where-Object { $_ -match '^(NoRestore|KeepRunning|StopVM|RemoveVM|RemoveTask|TimeoutMinutes=\d{1,3})$' }) -join ', ' } else { 'a plain test run' }))

    if ($words -contains 'RemoveTask') {
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
        Log 'Scheduled task removed; removing the admin folder'
        Set-State 'finished' 'task removed'
        # This script is in that folder: let a separate process delete it once this one has gone.
        Start-Process cmd.exe -ArgumentList '/c', "ping -n 4 127.0.0.1 >nul & rmdir /s /q `"$AdminDir`"" -WindowStyle Hidden
        exit 0
    }

    $vm = Get-VM -Name $VmName -ErrorAction SilentlyContinue
    if ($words -contains 'RemoveVM') {
        if ($vm) {
            if ($vm.State -ne 'Off') { Stop-VM -Name $VmName -TurnOff -Force }
            # Removing the VM drops its checkpoints with it; the disk files are deleted just below.
            Remove-VM -Name $VmName -Force
            Start-Sleep -Seconds 3
        }
        Get-ChildItem $Root -File -ErrorAction SilentlyContinue | Where-Object { $_.Extension -in '.vhdx', '.avhdx' } | Remove-Item -Force -ErrorAction SilentlyContinue
        $vmFolder = Join-Path $Root $VmName
        if (Test-Path $vmFolder) { Remove-Item $vmFolder -Recurse -Force -ErrorAction SilentlyContinue }
        Log 'VM removed'
        Set-State 'finished' 'vm removed'
        exit 0
    }
    if (-not $vm) { throw "There is no VM named $VmName. Build it with New-LabVM.ps1." }
    if ($words -contains 'StopVM') {
        if ($vm.State -ne 'Off') { Stop-VM -Name $VmName -TurnOff -Force }
        Log 'VM turned off'
        Set-State 'finished' 'vm off'
        exit 0
    }

    # The guest's account. Read and used, never written anywhere.
    $credFile = Join-Path $Root 'lab-credentials.txt'
    $pw = ((Get-Content $credFile | Where-Object { $_ -like 'Password*' }) -split ':\s*', 2)[1]
    $user = ((Get-Content $credFile | Where-Object { $_ -like 'Account*' }) -split ':\s*', 2)[1]
    $cred = New-Object pscredential ($user, (ConvertTo-SecureString $pw -AsPlainText -Force))

    if (-not $noRestore) {
        if ($vm.State -ne 'Off') { Stop-VM -Name $VmName -TurnOff -Force }
        Restore-VMCheckpoint -VMName $VmName -Name 'clean' -Confirm:$false
        Log 'VM back at "clean"'
    }
    if ((Get-VM -Name $VmName).State -ne 'Running') { Start-VM -Name $VmName; Log 'VM starting' }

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

    # Files for the guest: plain files straight from the inbox's guest folder, nothing else.
    $files = @()
    if ((Test-Path $GuestInbox) -and ((Get-Item $GuestInbox -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
        $files = @(Get-ChildItem $GuestInbox -Force | Where-Object { Test-PlainFile $_ })
    }
    if (-not ($files | Where-Object { $_.Name -eq 'job.ps1' })) { throw "Nothing to run: $GuestInbox has no job.ps1." }

    $session = New-PSSession -VMName $VmName -Credential $cred
    try {
        Invoke-Command -Session $session -ScriptBlock {
            New-Item -ItemType Directory -Force 'C:\Lab\in', 'C:\Lab\out' | Out-Null
            Remove-Item 'C:\Lab\in\*' -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item 'C:\Lab\out\*' -Recurse -Force -ErrorAction SilentlyContinue
        }
        foreach ($file in $files) { Copy-Item -LiteralPath $file.FullName -Destination 'C:\Lab\in\' -ToSession $session }
        Invoke-Command -Session $session -ScriptBlock { schtasks.exe /run /tn LabJob | Out-Null }
    } finally { Remove-PSSession $session }
    Log ("Copied in {0} file(s) and started the guest's job" -f $files.Count)

    $done = $false
    $deadline = (Get-Date).AddMinutes($timeout)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 10
        try { $done = Invoke-Command -VMName $VmName -Credential $cred -ErrorAction Stop -ScriptBlock { Test-Path 'C:\Lab\out\done.txt' } } catch { $done = $false }
        if ($done) { break }
    }
    if (-not $done) { Log "The guest's job did not finish within $timeout minutes: taking what there is" }

    $results = Join-Path $ResultsRoot (Get-Date -Format 'yyyyMMdd-HHmmss')
    New-Item -ItemType Directory -Force $results | Out-Null
    $session = New-PSSession -VMName $VmName -Credential $cred
    try { Copy-Item 'C:\Lab\out\*' $results -FromSession $session -Recurse -Force } finally { Remove-PSSession $session }
    Log "Results in $results"

    if (-not $keepRunning) { Stop-VM -Name $VmName -Force; Log 'VM shut down' }
    Set-State $(if ($done) { 'finished' } else { 'timed out' }) $results
} catch {
    Log "FAILED: $($_.Exception.Message)"
    Set-State 'failed' $_.Exception.Message
    exit 1
} finally {
    $mutex.ReleaseMutex()
}
