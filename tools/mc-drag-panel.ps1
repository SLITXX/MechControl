Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class Win32Drag {
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
}
"@

[Win32Drag]::SetProcessDPIAware() | Out-Null

$p = Get-Process MechControl -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { Write-Output "not running"; exit 1 }

$root = [System.Windows.Automation.AutomationElement]::RootElement
$tops = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
$win = $null
foreach ($w in $tops) {
    if ($w.Current.ProcessId -eq $p.Id -and $w.Current.BoundingRectangle.Width -lt 1000) {
        $win = $w
        break
    }
}
if (-not $win) { Write-Output "panel not found"; exit 1 }

$r = $win.Current.BoundingRectangle
Write-Output ("before=" + $r)
$x = [int]($r.X + 237)
$y = [int]($r.Y + 46)
[Win32Drag]::SetCursorPos($x, $y) | Out-Null
Start-Sleep -Milliseconds 150
[Win32Drag]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds 120
for ($i = 1; $i -le 8; $i++) {
    [Win32Drag]::SetCursorPos($x + $i * 10, $y + $i * 5) | Out-Null
    Start-Sleep -Milliseconds 40
}
Start-Sleep -Milliseconds 100
[Win32Drag]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds 400
$r2 = $win.Current.BoundingRectangle
Write-Output ("after=" + $r2)
Write-Output ("delta=" + ($r2.X - $r.X) + "," + ($r2.Y - $r.Y))
