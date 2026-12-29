param([string]$Name)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$p = Get-Process MechControl -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { Write-Output "not running"; exit 1 }

$root = [System.Windows.Automation.AutomationElement]::RootElement
$tops = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
$buttonCond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
    [System.Windows.Automation.ControlType]::Button)
$nameCond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::NameProperty, $Name)
$cond = New-Object System.Windows.Automation.AndCondition($buttonCond, $nameCond)

$found = $null
foreach ($w in $tops) {
    if ($w.Current.ProcessId -ne $p.Id) { continue }
    $b = $w.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
    if ($b) { $found = $b; break }
}

Write-Output ("found: " + [bool]$found)
if ($found) {
    try {
        ($found.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
        Write-Output "invoked"
    } catch {
        Write-Output ("invoke failed: " + $_.Exception.Message)
    }
}
