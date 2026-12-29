param(
    [double]$RelX = 0.878,
    [double]$RelY = 0.524
)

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

$p = Get-Process MechControl -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { Write-Output "not running"; exit 1 }

$root = [System.Windows.Automation.AutomationElement]::RootElement
$tops = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
$win = $null
foreach ($w in $tops) { if ($w.Current.ProcessId -eq $p.Id) { $win = $w; break } }
if (-not $win) { Write-Output "window not found"; exit 1 }

$hwnd = [IntPtr]$win.Current.NativeWindowHandle
[Win32Click]::ShowWindow($hwnd, 9) | Out-Null
[Win32Click]::SetForegroundWindow($hwnd) | Out-Null
Start-Sleep -Milliseconds 500

$r = $win.Current.BoundingRectangle
$x = [int]($r.X + $r.Width * $RelX)
$y = [int]($r.Y + $r.Height * $RelY)
Write-Output ("click at " + $x + "," + $y + " window=" + $r)
[Win32Click]::SetCursorPos($x, $y) | Out-Null
Start-Sleep -Milliseconds 150
[Win32Click]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds 70
[Win32Click]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)

Start-Sleep -Seconds 2
$cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::AutomationIdProperty, "OfficialStatusText")
$status = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
if ($status) { Write-Output ("status=" + $status.Current.Name) } else { Write-Output "status element not found" }

$procs = Get-Process CCUWinUI, SystrayComponent -ErrorAction SilentlyContinue
Write-Output ("official processes: " + (($procs | ForEach-Object { $_.ProcessName + ":" + $_.Id }) -join ", "))
