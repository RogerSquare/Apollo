# Builds the test bed for the installer: a clean Windows 11 virtual machine in Hyper-V, with a
# checkpoint named "clean" to go back to before every test. Self-elevates (one UAC prompt).
# Takes about 15 minutes, most of it Windows' own first start.
#
# What it makes, all under -Root (D:\Pythia-Lab by default, nothing large goes on C:):
#   - Pythia-Lab.vhdx, 64 GB growing as used, with Windows applied straight from the ISO and an
#     answer file, so nobody clicks through Setup.
#   - the VM "Pythia-Lab": 4 processors, 6 GB, Secure Boot and a virtual TPM, on Hyper-V's own
#     "Default Switch" (the guest gets out through the host; nothing reaches in).
#   - a local administrator "tester" that signs in by itself, with User Account Control left on
#     as it is on an ordinary PC. Its password is random and is written to lab-credentials.txt
#     in -Root; it is never shown.
#   - C:\Lab in the guest with a small agent: a scheduled task "LabJob" that runs
#     C:\Lab\in\job.ps1 elevated in the signed-in user's own session, which is how a test stands
#     in for a person accepting the installer's admin prompt.
#
# Remove it all with:  Remove-VM Pythia-Lab -Force ; then delete -Root.
# Log: <Root>\new-labvm.log
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
param(
    [string]$Iso = 'D:\Pythia-Lab\win11-ent-eval-26h2-x64.iso',
    [string]$Root = 'D:\Pythia-Lab',
    [string]$VmName = 'Pythia-Lab',
    [int]$DiskGB = 64,
    [int]$Processors = 4,
    [int]$MemoryGB = 6,
    [string]$Switch = 'Default Switch'
)
$ErrorActionPreference = 'Stop'

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Iso', "`"$Iso`"", '-Root', "`"$Root`"", '-VmName', $VmName)
    $p = Start-Process powershell.exe -Verb RunAs -ArgumentList $argList -Wait -PassThru
    exit $p.ExitCode
}

New-Item -ItemType Directory -Force $Root | Out-Null
$logFile = Join-Path $Root 'new-labvm.log'
function Log($m) { $line = "[{0}] {1}" -f (Get-Date -Format s), $m; Write-Host $line; Add-Content $logFile $line }
# First thing, so that a run that got its admin rights can be told from a prompt nobody answered.
Log 'Started with admin rights'

$Vhd = Join-Path $Root "$VmName.vhdx"
$CredFile = Join-Path $Root 'lab-credentials.txt'
$User = 'tester'
$EfiGuid = '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'
$MsrGuid = '{e3c9e316-0b5c-4db8-817d-f92df00215ae}'
$DataGuid = '{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}'

function Invoke-Diskpart([string[]]$Lines) {
    $tmp = Join-Path $env:TEMP ('dp-{0}.txt' -f (Get-Random))
    Set-Content -Path $tmp -Value $Lines -Encoding ASCII
    $out = cmd.exe /c ('diskpart.exe /s "{0}" 2>&1' -f $tmp)
    Remove-Item $tmp -ErrorAction SilentlyContinue
    return ($out -join "`n")
}
function Get-ReachableLetter([int]$DiskNumber, [int]$PartitionNumber) {
    # A letter that this process can really open. On this PC a letter can be assigned and listed
    # and still be unreachable, so every candidate is tried with a real access.
    $p = Get-Partition -DiskNumber $DiskNumber -PartitionNumber $PartitionNumber
    if ($p.DriveLetter -and [IO.Directory]::Exists(("{0}:\" -f $p.DriveLetter))) { return [string]$p.DriveLetter }
    $inUse = @((Get-Volume | Where-Object DriveLetter).DriveLetter | ForEach-Object { [string]$_ })
    foreach ($letter in ([char[]](75..90) | ForEach-Object { [string]$_ })) {
        if ($inUse -contains $letter) { continue }
        if ([IO.Directory]::Exists("${letter}:\")) { continue }
        Invoke-Diskpart @("select disk $DiskNumber", "select partition $PartitionNumber", 'remove all noerr', "assign letter=$letter", 'exit') | Out-Null
        Start-Sleep -Seconds 3
        if ([IO.Directory]::Exists("${letter}:\")) { return $letter }
    }
    throw "No reachable drive letter for disk $DiskNumber partition $PartitionNumber"
}
function Format-Part($Partition, [string]$FileSystem, [string]$Label) {
    # Formatted first, by number: a partition with no file system yet has no folder to open, so
    # no letter given to it can be told from a dead one. The letter comes after.
    $out = Invoke-Diskpart @("select disk $($Partition.DiskNumber)", "select partition $($Partition.PartitionNumber)", "format quick fs=$FileSystem label=$Label", 'exit')
    if ($out -notmatch 'successfully formatted') { throw ("Formatting partition {0} as {1} failed: {2}" -f $Partition.PartitionNumber, $FileSystem, ($out -replace '\s+', ' ')) }
    Start-Sleep -Seconds 2
    return (Get-ReachableLetter $Partition.DiskNumber $Partition.PartitionNumber)
}

try {
    if (-not (Test-Path $Iso)) { throw "No ISO at $Iso" }
    if (Get-VM -Name $VmName -ErrorAction SilentlyContinue) { throw "A VM named $VmName exists already. Remove it first: Remove-VM $VmName -Force" }
    if (Test-Path $Vhd) {
        # Left by a run of this script that stopped part-way: no VM uses it.
        try { Dismount-VHD -Path $Vhd -ErrorAction Stop } catch { }
        Remove-Item $Vhd -Force
        Log "Removed the disk file an earlier run left behind"
    }
    try { Dismount-DiskImage -ImagePath $Iso -ErrorAction Stop | Out-Null } catch { }
    if (-not (Get-VMSwitch -Name $Switch -ErrorAction SilentlyContinue)) { throw "No Hyper-V switch named '$Switch'" }

    # The password: random, kept in a file beside the VM, never shown.
    $chars = [char[]]'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz23456789'
    $pw = (-join (1..16 | ForEach-Object { $chars[(Get-Random -Maximum $chars.Length)] })) + '!7'
    @("VM            : $VmName (Hyper-V)", "Account       : $User", "Password      : $pw", "Created       : $(Get-Date -Format s)") | Set-Content -Path $CredFile -Encoding ASCII
    Log "Credentials written to $CredFile"

    Log "Creating $Vhd ($DiskGB GB, growing as used)"
    New-VHD -Path $Vhd -SizeBytes ($DiskGB * 1GB) -Dynamic | Out-Null

    Log 'Mounting the ISO and the new disk'
    $img = Mount-DiskImage -ImagePath $Iso -PassThru
    Start-Sleep -Seconds 3
    $isoLetter = ($img | Get-Volume).DriveLetter
    if (-not $isoLetter) { $isoLetter = (Get-DiskImage -ImagePath $Iso | Get-Volume).DriveLetter }
    if (-not $isoLetter) { throw 'The ISO mounted without a drive letter.' }
    $wim = "${isoLetter}:\sources\install.wim"
    if (-not [IO.File]::Exists($wim)) { throw "No install.wim on the ISO ($wim)" }
    $disk = Mount-VHD -Path $Vhd -PassThru | Get-Disk
    Start-Sleep -Seconds 2

    Initialize-Disk -Number $disk.Number -PartitionStyle GPT -Confirm:$false
    Start-Sleep -Seconds 2
    $efi = New-Partition -DiskNumber $disk.Number -Size 260MB -GptType $EfiGuid
    $efiLetter = Format-Part $efi 'FAT32' 'System'
    # Initialize-Disk makes the reserved partition itself; add one only if it did not.
    if (-not (Get-Partition -DiskNumber $disk.Number | Where-Object { $_.GptType -eq $MsrGuid })) {
        New-Partition -DiskNumber $disk.Number -Size 16MB -GptType $MsrGuid | Out-Null
    }
    $os = New-Partition -DiskNumber $disk.Number -UseMaximumSize -GptType $DataGuid
    if ((Get-Partition -DiskNumber $disk.Number -PartitionNumber $os.PartitionNumber).IsHidden) {
        Set-Partition -DiskNumber $disk.Number -PartitionNumber $os.PartitionNumber -IsHidden $false
        Start-Sleep -Seconds 4
    }
    $osLetter = Format-Part $os 'NTFS' 'Windows'
    Log "System partition ${efiLetter}:, Windows partition ${osLetter}:"

    $images = Get-WindowsImage -ImagePath $wim
    $images | ForEach-Object { Log ("  image {0}: {1}" -f $_.ImageIndex, $_.ImageName) }
    $idx = ($images | Where-Object { $_.ImageName -like '*Enterprise*' } | Select-Object -First 1).ImageIndex
    if (-not $idx) { $idx = ($images | Select-Object -First 1).ImageIndex }
    Log "Applying image $idx (a few minutes)"
    Expand-WindowsImage -ImagePath $wim -Index $idx -ApplyPath "${osLetter}:\" | Out-Null

    $bcdLog = Join-Path $env:TEMP 'bcdboot-pythialab.log'
    cmd.exe /c ('bcdboot.exe {0}:\Windows /s {1}: /f UEFI /v > "{2}" 2>&1' -f $osLetter, $efiLetter, $bcdLog) | Out-Null
    if ($LASTEXITCODE -ne 0 -or -not [IO.File]::Exists(("{0}:\EFI\Microsoft\Boot\BCD" -f $efiLetter))) { throw "bcdboot failed; see $bcdLog" }
    Log 'Boot files written'

    # The agent and its folders, put in place before the first start.
    $lab = "${osLetter}:\Lab"
    foreach ($d in $lab, "$lab\in", "$lab\out") { [IO.Directory]::CreateDirectory($d) | Out-Null }
    $agent = @'
# Runs C:\Lab\in\job.ps1 if there is one. Started by the scheduled task "LabJob", elevated, in
# the signed-in user's own session.
$ErrorActionPreference = 'Continue'
$job = 'C:\Lab\in\job.ps1'
if (Test-Path $job) {
    Start-Transcript -Path 'C:\Lab\out\agent.log' -Force | Out-Null
    try { & $job } catch { "JOB FAILED: $_" }
    Stop-Transcript | Out-Null
    Set-Content -Path 'C:\Lab\out\done.txt' -Value (Get-Date -Format s) -Encoding ASCII
}
'@
    [IO.File]::WriteAllText("$lab\agent.ps1", $agent, (New-Object Text.UTF8Encoding $false))

    $xmlPw = [System.Security.SecurityElement]::Escape($pw)
    $task = 'schtasks.exe /create /tn LabJob /tr "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File C:\Lab\agent.ps1" /sc onlogon /rl highest /f'
    $unattend = @"
<?xml version="1.0" encoding="utf-8"?>
<unattend xmlns="urn:schemas-microsoft-com:unattend" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
  <settings pass="specialize">
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <ComputerName>PYTHIA-LAB</ComputerName>
      <TimeZone>Central Standard Time</TimeZone>
    </component>
  </settings>
  <settings pass="oobeSystem">
    <component name="Microsoft-Windows-International-Core" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <InputLocale>en-US</InputLocale>
      <SystemLocale>en-US</SystemLocale>
      <UILanguage>en-US</UILanguage>
      <UserLocale>en-US</UserLocale>
    </component>
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <OOBE>
        <HideEULAPage>true</HideEULAPage>
        <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>
        <HideOnlineAccountScreens>true</HideOnlineAccountScreens>
        <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>
        <ProtectYourPC>3</ProtectYourPC>
      </OOBE>
      <UserAccounts>
        <LocalAccounts>
          <LocalAccount wcm:action="add">
            <Password>
              <Value>$xmlPw</Value>
              <PlainText>true</PlainText>
            </Password>
            <Group>Administrators</Group>
            <DisplayName>Tester</DisplayName>
            <Name>$User</Name>
          </LocalAccount>
        </LocalAccounts>
      </UserAccounts>
      <AutoLogon>
        <Enabled>true</Enabled>
        <LogonCount>9999</LogonCount>
        <Username>$User</Username>
        <Password>
          <Value>$xmlPw</Value>
          <PlainText>true</PlainText>
        </Password>
      </AutoLogon>
      <FirstLogonCommands>
        <SynchronousCommand wcm:action="add">
          <Order>1</Order>
          <CommandLine>$([System.Security.SecurityElement]::Escape($task))</CommandLine>
          <Description>The lab agent's task</Description>
        </SynchronousCommand>
        <SynchronousCommand wcm:action="add">
          <Order>2</Order>
          <CommandLine>cmd.exe /c echo ready &gt; C:\Lab\out\first-logon.txt</CommandLine>
          <Description>Mark the first sign-in as finished</Description>
        </SynchronousCommand>
      </FirstLogonCommands>
    </component>
  </settings>
</unattend>
"@
    $panther = "${osLetter}:\Windows\Panther"
    [IO.Directory]::CreateDirectory($panther) | Out-Null
    [IO.File]::WriteAllText((Join-Path $panther 'unattend.xml'), $unattend, (New-Object Text.UTF8Encoding $false))
    Log 'Answer file and agent placed'

    $efiPartNumber = (Get-Partition -DiskNumber $disk.Number | Where-Object DriveLetter -eq $efiLetter).PartitionNumber
    Invoke-Diskpart @("select disk $($disk.Number)", "select partition $efiPartNumber", 'remove all noerr', 'exit') | Out-Null
    Dismount-VHD -Path $Vhd
    Dismount-DiskImage -ImagePath $Iso | Out-Null

    Log "Creating the VM $VmName"
    New-VM -Name $VmName -Generation 2 -MemoryStartupBytes ($MemoryGB * 1GB) -VHDPath $Vhd -SwitchName $Switch -Path $Root | Out-Null
    Set-VM -Name $VmName -ProcessorCount $Processors -StaticMemory -AutomaticStartAction Nothing -AutomaticStopAction ShutDown -CheckpointType Standard -AutomaticCheckpointsEnabled $false
    Set-VMFirmware -VMName $VmName -EnableSecureBoot On -SecureBootTemplate MicrosoftWindows -FirstBootDevice (Get-VMHardDiskDrive -VMName $VmName)
    Set-VMKeyProtector -VMName $VmName -NewLocalKeyProtector
    Enable-VMTPM -VMName $VmName

    Log 'Starting it: Windows finishes its own setup and signs in (5 to 10 minutes)'
    Start-VM -Name $VmName
    $cred = New-Object pscredential ($User, (ConvertTo-SecureString $pw -AsPlainText -Force))
    $ready = $false
    $deadline = (Get-Date).AddMinutes(25)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 20
        try {
            $ready = Invoke-Command -VMName $VmName -Credential $cred -ErrorAction Stop -ScriptBlock { Test-Path 'C:\Lab\out\first-logon.txt' }
        } catch { $ready = $false }
        if ($ready) { break }
    }
    if (-not $ready) { throw 'Windows did not reach its first sign-in within 25 minutes.' }
    $about = Invoke-Command -VMName $VmName -Credential $cred -ScriptBlock {
        $os = Get-CimInstance Win32_OperatingSystem
        '{0} build {1}; task LabJob present: {2}' -f $os.Caption, $os.BuildNumber, [bool](schtasks.exe /query /tn LabJob 2>$null)
    }
    Log "Guest is up: $about"

    Log 'Shutting it down and taking the checkpoint "clean"'
    Stop-VM -Name $VmName
    Checkpoint-VM -Name $VmName -SnapshotName 'clean'
    $size = [math]::Round((Get-Item $Vhd).Length / 1GB, 1)
    Log "Done. $VmName is off, checkpoint 'clean' taken, disk file is $size GB."
} catch {
    Log "FAILED: $($_.Exception.Message)"
    try { Dismount-VHD -Path $Vhd -ErrorAction Stop } catch { }
    try { Dismount-DiskImage -ImagePath $Iso -ErrorAction Stop | Out-Null } catch { }
    exit 1
}
