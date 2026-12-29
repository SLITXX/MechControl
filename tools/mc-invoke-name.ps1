param([int]$CodePoint1, [int]$CodePoint2 = -1)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$name = [string][char]$CodePoint1
if ($CodePoint2 -ge 0) { $name += [string][char]$CodePoint2 }

$p = Get-Process MechControl -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { Write-Output "not running"; exit 1 }

$root = [System.Windows.Automation.AutomationElement]::RootElement
$tops = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
$win = $null
foreach ($w in $tops) { if ($w.Current.ProcessId -eq $p.Id) { $win = $w; break } }
if (-not $win) { Write-Output "window not found"; exit 1 }

$cond = New-Object System.Windows.Automation.AndCondition(
    (New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Button)),
    (New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, $name)))

$button = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
Write-Output ("found " + $name + ": " + [bool]$button)
if ($button) {
    try {
        ($button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
        Write-Output "invoked"
    } catch {
        Write-Output ("invoke failed: " + $_.Exception.Message)
    }
}
