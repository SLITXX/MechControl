param(
    [int]$Seconds = 180,
    [int]$SweepDelayMs = 100,
    [string]$Out = "$PSScriptRoot\ec-capture.log"
)

$ErrorActionPreference = 'Stop'

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class EcRaw {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr templ);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(IntPtr h, uint code, ref uint inBuf, uint inSize, out uint outBuf, uint outSize, out uint ret, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr h);
}
"@

$access = [Convert]::ToUInt32("C0000000", 16)
$ioctlRead = [Convert]::ToUInt32("9C40A488", 16)
$h = [EcRaw]::CreateFileW("\\.\ACPIDriver", $access, [uint32]3, [IntPtr]::Zero, [uint32]3, [uint32]0, [IntPtr]::Zero)
if ($h -eq [IntPtr]::Zero -or $h -eq [IntPtr](-1)) {
    throw "EC open failed, win32=$([Runtime.InteropServices.Marshal]::GetLastWin32Error())"
}

function Read-Ec([uint16]$addr) {
    $in = [uint32]$addr
    $out = [uint32]0
    $ret = [uint32]0
    $ok = [EcRaw]::DeviceIoControl($h, $ioctlRead, [ref]$in, [uint32]4, [ref]$out, [uint32]4, [ref]$ret, [IntPtr]::Zero)
    if (-not $ok) { return $null }
    return [byte]($out -band 0xFF)
}

$ranges = @(
    @(0x180, 0x1FF),
    @(0x440, 0x47F),
    @(0x700, 0x7FF),
    @(0xF00, 0xF60)
)

$addresses = New-Object System.Collections.Generic.List[uint16]
foreach ($r in $ranges) {
    for ($a = $r[0]; $a -le $r[1]; $a++) { $addresses.Add([uint16]$a) }
}

$prev = @{}
$log = New-Object System.Collections.Generic.List[string]
$start = Get-Date
$sweep = 0

Write-Host "EC capture: $($addresses.Count) regs, ${Seconds}s -> $Out"

while (((Get-Date) - $start).TotalSeconds -lt $Seconds) {
    $sweep++
    $sweepStart = Get-Date
    foreach ($a in $addresses) {
        $v = Read-Ec $a
        if ($null -eq $v) { continue }
        $k = [int]$a
        if (-not $prev.ContainsKey($k) -or $prev[$k] -ne $v) {
            $prev[$k] = $v
            $line = "{0:HH:mm:ss.fff} 0x{1:X3} {2:X2}" -f (Get-Date), $a, $v
            $log.Add($line)
            Write-Host $line
        }
    }
    $elapsedMs = ((Get-Date) - $sweepStart).TotalMilliseconds
    Start-Sleep -Milliseconds ([Math]::Max(0, $SweepDelayMs - [int]$elapsedMs))
}

$log | Set-Content -Path $Out -Encoding UTF8
[EcRaw]::CloseHandle($h) | Out-Null
Write-Host "Done. $($log.Count) change records -> $Out"
