param([int]$Address = 0x7F7)

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class EcRaw {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr templ);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(IntPtr h, uint code, ref uint inBuf, uint inSize, out uint outBuf, uint outSize, out uint ret, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(IntPtr h, uint code, [In] uint[] inBuf, uint inSize, out uint outBuf, uint outSize, out uint ret, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr h);
}
"@

$access = [Convert]::ToUInt32("C0000000", 16)
$ioctlRead = [Convert]::ToUInt32("9C40A488", 16)
$ioctlWrite = [Convert]::ToUInt32("9C40A48C", 16)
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

function Write-Ec([uint16]$addr, [byte]$value) {
    [uint32[]]$in = @([uint32]$addr, [uint32]$value)
    $out = [uint32]0
    $ret = [uint32]0
    $ok = [EcRaw]::DeviceIoControl($h, $ioctlWrite, $in, [uint32]8, [ref]$out, [uint32]4, [ref]$ret, [IntPtr]::Zero)
    $err = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
    return @($ok, $err)
}

$orig = Read-Ec $Address
Write-Output ("ADDR=0x{0:X3} ORIGINAL=0x{1:X2}" -f $Address, $orig)

foreach ($v in @(0x4B, 0x91)) {
    $r = Write-Ec $Address ([byte]$v)
    Start-Sleep -Milliseconds 800
    $back = Read-Ec $Address
    Write-Output ("WRITE=0x{0:X2} OK={1} ERR={2} READBACK=0x{3:X2}" -f $v, $r[0], $r[1], $back)
    Start-Sleep -Milliseconds 1200
}

$r = Write-Ec $Address ([byte]$orig)
Start-Sleep -Milliseconds 800
$back = Read-Ec $Address
Write-Output ("RESTORE=0x{0:X2} OK={1} ERR={2} READBACK=0x{3:X2}" -f $orig, $r[0], $r[1], $back)

[EcRaw]::CloseHandle($h) | Out-Null
