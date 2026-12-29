param([int]$TargetPid = 32876)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class Win32Click {
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
}
"@

[Win32Click]::SetProcessDPIAware() | Out-Null

function Get-Window {
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $tops = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($w in $tops) {
        if ($w.Current.ProcessId -eq $TargetPid) { return $w }
    }
    return $null
}

function Click-At([int]$x, [int]$y, [string]$label) {
    [Win32Click]::SetCursorPos($x, $y) | Out-Null
    Start-Sleep -Milliseconds 120
    [Win32Click]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 60
    [Win32Click]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
    Write-Output ((Get-Date).ToString("HH:mm:ss.fff") + " CLICK " + $label + " at " + $x + "," + $y)
}

$win = Get-Window
if (-not $win) { Write-Output "window not found"; exit 1 }
$hwnd = [IntPtr]$win.Current.NativeWindowHandle
[Win32Click]::ShowWindow($hwnd, 9) | Out-Null
[Win32Click]::SetForegroundWindow($hwnd) | Out-Null
Start-Sleep -Milliseconds 800

Write-Output ((Get-Date).ToString("HH:mm:ss.fff") + " READY hwnd=" + $hwnd)

Start-Sleep -Seconds 4

Click-At 1492 1316 "BALANCE"
Start-Sleep -Seconds 9

Click-At 1802 1294 "OVERCLOCK_TURBO"
Start-Sleep -Seconds 11

Click-At 1677 1294 "SILENT_TURBO"
Start-Sleep -Seconds 11

Click-At 1802 1294 "OVERCLOCK_TURBO_2"
Start-Sleep -Seconds 9

Click-At 1677 1294 "SILENT_TURBO_RESTORE"
Write-Output ((Get-Date).ToString("HH:mm:ss.fff") + " DONE")
