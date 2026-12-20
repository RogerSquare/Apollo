# Adds the install folder and its tools folder to the system PATH, or takes them out again.
# Called by update-path.bat, which the installer and the uninstaller run.
#
# The PATH is read and written through the registry API, as the unexpanded text it is stored
# as. The batch file this replaces wrote it back with "reg add ... /d "<path>" /f": a PATH whose
# last entry ends in a backslash (Windows' own default does) turned the closing quote into part
# of the value, the /f was lost with it, and reg.exe then waited for a yes or no that nobody
# could give. An uninstall hung on that for as long as it was left.
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
param([Parameter(Mandatory = $true)][ValidateSet('add', 'remove')][string]$Action)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$ours = $root, (Join-Path $root 'tools')
function Same([string]$a, [string]$b) { return $a.TrimEnd('\') -ieq $b.TrimEnd('\') }

$key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager\Environment', $true)
try {
    $current = [string]$key.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
    $parts = New-Object System.Collections.Generic.List[string]
    foreach ($part in ($current -split ';')) { if ($part -ne '') { $parts.Add($part) } }
    $changed = $false
    foreach ($dir in $ours) {
        $has = $false
        foreach ($part in $parts) { if (Same $part $dir) { $has = $true } }
        if ($Action -eq 'add' -and -not $has) {
            $parts.Add($dir)
            $changed = $true
            Write-Host "Added to PATH: $dir"
        }
        if ($Action -eq 'remove' -and $has) {
            for ($i = $parts.Count - 1; $i -ge 0; $i--) { if (Same $parts[$i] $dir) { $parts.RemoveAt($i) } }
            $changed = $true
            Write-Host "Removed from PATH: $dir"
        }
    }
    if ($changed) {
        $key.SetValue('Path', ($parts -join ';'), [Microsoft.Win32.RegistryValueKind]::ExpandString)
    } else {
        Write-Host 'No changes needed to PATH'
    }
} finally {
    $key.Close()
}
