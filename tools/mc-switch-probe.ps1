Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$p = Get-Process MechControl -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { Write-Output "not running"; exit 1 }

$root = [System.Windows.Automation.AutomationElement]::RootElement
$tops = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
$win = $null
foreach ($w in $tops) { if ($w.Current.ProcessId -eq $p.Id) { $win = $w; break } }
if (-not $win) { Write-Output "window not found"; exit 1 }

$all = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
foreach ($e in $all) {
    $c = $e.Current
    if ($c.ClassName -match "M3Switch|Switch|Toggle" -or ($c.ControlType -eq [System.Windows.Automation.ControlType]::Button -and [string]::IsNullOrEmpty($c.Name))) {
        $ct = $c.ControlType.ProgrammaticName.Replace("ControlType.", "")
        Write-Output ("$ct | class=$($c.ClassName) | name=[$($c.Name)] | id=$($c.AutomationId) | rect=$($c.BoundingRectangle)")
    }
}
