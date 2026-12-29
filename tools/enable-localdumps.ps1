param(
    [switch]$Disable
)

$ErrorActionPreference = 'Stop'
$key = 'HKLM:\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\MechControl.exe'
$dumpFolder = Join-Path $env:LOCALAPPDATA 'MechControl\dumps'

if ($Disable) {
    if (Test-Path $key) {
        Remove-Item $key -Recurse -Force
        Write-Host "Removed LocalDumps key: $key"
    } else {
        Write-Host "LocalDumps key not present: $key"
    }
    exit 0
}

New-Item -ItemType Directory -Force $dumpFolder | Out-Null
New-Item -Path $key -Force | Out-Null
New-ItemProperty -Path $key -Name DumpFolder -PropertyType ExpandString -Value $dumpFolder -Force | Out-Null
New-ItemProperty -Path $key -Name DumpType -PropertyType DWord -Value 2 -Force | Out-Null
New-ItemProperty -Path $key -Name DumpCount -PropertyType DWord -Value 10 -Force | Out-Null

Write-Host "Enabled WER LocalDumps for MechControl.exe"
Write-Host "  Folder: $dumpFolder"
Write-Host "  DumpType: 2 (full)"
Write-Host "Next crash will write a .dmp here. Reproduce the crash, then run collect-diagnostics.ps1."
