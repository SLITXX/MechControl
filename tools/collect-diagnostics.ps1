param(
    [string]$OutDir = "$env:LOCALAPPDATA\MechControl\diagnostics"
)

$ErrorActionPreference = 'Continue'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
New-Item -ItemType Directory -Force $OutDir | Out-Null
$out = Join-Path $OutDir "diagnostics-$stamp.txt"

function Section([string]$title, [string]$body) {
    Add-Content -Path $out -Value "`r`n===== $title ====="
    if ([string]::IsNullOrWhiteSpace($body)) {
        Add-Content -Path $out -Value '(empty)'
    } else {
        Add-Content -Path $out -Value $body.TrimEnd()
    }
}

function Tail-Log([string]$path, [int]$lines = 80) {
    if (-not (Test-Path $path)) { return "(missing) $path" }
    $text = Get-Content -Path $path -Tail $lines -ErrorAction SilentlyContinue
    return ($text -join "`r`n")
}

Section 'TIME' ((Get-Date).ToString('O'))
Section 'OS' ((Get-CimInstance Win32_OperatingSystem | Select-Object Caption,Version,BuildNumber,LastBootUpTime | Format-List | Out-String))

$proc = Get-Process MechControl -ErrorAction SilentlyContinue
if ($proc) {
    Section 'PROCESS' ($proc | Select-Object Id,StartTime,Responding,WorkingSet64,PrivateMemorySize64,TotalProcessorTime | Format-List | Out-String)
    $mods = $proc.Modules | Where-Object { $_.FileName -notmatch '^C:\\WINDOWS' } |
        Select-Object ModuleName,FileName,FileVersion |
        Sort-Object FileName
    Section 'NON-SYSTEM MODULES (injected hooks / drivers)' ($mods | Format-Table -AutoSize | Out-String -Width 260)
} else {
    Section 'PROCESS' 'MechControl is not running'
}

$exe = 'C:\Program Files\MechControl\MechControl.exe'
if (Test-Path $exe) {
    Section 'APP' ((Get-Item $exe).VersionInfo | Select-Object FileVersion,ProductVersion,FileDescription | Format-List | Out-String)
}

Section 'RECENT APPLICATION CRASH EVENTS' (
    Get-WinEvent -FilterHashtable @{LogName='Application'; Id=1000; StartTime=(Get-Date).AddDays(-3)} -ErrorAction SilentlyContinue |
    Where-Object { $_.Message -match 'MechControl' } |
    Select-Object -First 12 TimeCreated,
        @{n='Code';e={($_.Message -split "`n" | Where-Object { $_ -match '异常代码|Exception code' }) -join ''}},
        @{n='Module';e={($_.Message -split "`n" | Where-Object { $_ -match '错误模块|Faulting module' }) -join ''}} |
    Format-Table -AutoSize | Out-String -Width 260
)

$wer = Get-ChildItem 'C:\ProgramData\Microsoft\Windows\WER\ReportArchive' -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -like '*MechControl*' } |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 8
$werLines = foreach ($d in $wer) {
    $werFile = Join-Path $d.FullName 'Report.wer'
    if (Test-Path $werFile) {
        $c = Get-Content $werFile -Encoding Unicode -Raw
        $code = if ($c -match 'Sig\[6\]\.Value=([0-9a-fA-F]+)') { $matches[1] } else { '?' }
        $sig = if ($c -match 'Sig\[3\]\.Value=([^\r\n]+)') { $matches[1] } else { '?' }
        $hooks = @()
        if ($c -match 'windhawk') { $hooks += 'windhawk' }
        if ($c -match 'win32-ui-modernizer') { $hooks += 'win32-ui-modernizer' }
        if ($c -match 'nvspcap|NvMemMap|nvapi|nvwgf2umx') { $hooks += 'nvidia' }
        '{0}  code=0x{1}  sig={2}  hooks={3}' -f $d.LastWriteTime.ToString('MM-dd HH:mm'), $code, $sig, ($hooks -join ',')
    }
}
Section 'RECENT WER REPORTS' ($werLines -join "`r`n")

$dumpDir = Join-Path $env:LOCALAPPDATA 'MechControl\dumps'
if (Test-Path $dumpDir) {
    Section 'CRASH DUMPS' ((Get-ChildItem $dumpDir -File | Sort-Object LastWriteTime -Descending |
        Select-Object Name,Length,LastWriteTime | Format-Table -AutoSize | Out-String))
} else {
    Section 'CRASH DUMPS' "No dump folder. Run tools\enable-localdumps.ps1 first."
}

$logDir = Join-Path $env:LOCALAPPDATA 'MechControl'
Section 'LIFECYCLE.LOG' (Tail-Log 'C:\Program Files\MechControl\lifecycle.log' 100)
Section 'CRASH.LOG' (Tail-Log 'C:\Program Files\MechControl\crash.log' 100)
Section 'PANEL.LOG' (Tail-Log 'C:\Program Files\MechControl\panel.log' 80)
Section 'SENSORS.LOG' (Tail-Log (Join-Path $logDir 'sensors.log') 120)
Section 'REAPPLY.LOG' (Tail-Log (Join-Path $logDir 'reapply.log') 80)
Section 'FAN_SAFETY.LOG' (Tail-Log (Join-Path $logDir 'fan_safety.log') 60)
Section 'LIGHTING.LOG' (Tail-Log 'C:\Program Files\MechControl\lighting.log' 40)

$settings = Join-Path $logDir 'settings.json'
if (Test-Path $settings) { Section 'SETTINGS.JSON' (Get-Content $settings -Raw) }

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class DiagEc {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr templ);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(IntPtr h, uint code, ref uint inBuf, uint inSize, out uint outBuf, uint outSize, out uint ret, IntPtr ov);
    [DllImport("kernel32.dll")]
    public static extern bool CloseHandle(IntPtr h);
}
"@

$access = [Convert]::ToUInt32('C0000000', 16)
$ioctl = [Convert]::ToUInt32('9C40A488', 16)
$h = [DiagEc]::CreateFileW('\\.\ACPIDriver', $access, [uint32]3, [IntPtr]::Zero, [uint32]3, [uint32]0, [IntPtr]::Zero)
$ecLines = @()
if ($h -ne [IntPtr]::Zero -and $h -ne [IntPtr](-1)) {
    foreach ($reg in @(0x767, 0x751, 0x770, 0x7A6, 0x7AB, 0x7C3, 0x7C5)) {
        $in = [uint32]$reg
        $val = [uint32]0
        $ret = [uint32]0
        $ok = [DiagEc]::DeviceIoControl($h, $ioctl, [ref]$in, [uint32]4, [ref]$val, [uint32]4, [ref]$ret, [IntPtr]::Zero)
        $ecLines += ('0x{0:X3} = {1}' -f $reg, $(if ($ok) { '0x{0:X2}' -f ($val -band 0xFF) } else { 'read failed' }))
    }
    [DiagEc]::CloseHandle($h) | Out-Null
} else {
    $ecLines += 'EC open failed: ' + [Runtime.InteropServices.Marshal]::GetLastWin32Error()
}
Section 'EC REGISTERS' ($ecLines -join "`r`n")

Write-Host "Diagnostics saved: $out"
