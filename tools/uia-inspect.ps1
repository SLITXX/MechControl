param([int]$TargetPid = 32876)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$root = [System.Windows.Automation.AutomationElement]::RootElement
$tops = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
$win = $null
foreach ($w in $tops) {
    if ($w.Current.ProcessId -eq $TargetPid) { $win = $w; break }
}
if (-not $win) { Write-Output "window not found"; exit 1 }

$radioCond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
    [System.Windows.Automation.ControlType]::RadioButton)
$radios = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $radioCond)
Write-Output ("radios=" + $radios.Count)
foreach ($r in $radios) {
    $p = $r.Current
    $sel = "n/a"
    try {
        $pat = $r.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
        $sel = $pat.Current.IsSelected
    } catch { }
    Write-Output ("RADIO name=[" + $p.Name + "] help=[" + $p.HelpText + "] id=[" + $p.AutomationId + "] class=[" + $p.ClassName + "] lct=[" + $p.LocalizedControlType + "] sel=" + $sel + " rect=" + $p.BoundingRectangle)
    $desc = $r.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($e in $desc) {
        $ep = $e.Current
        Write-Output ("  CHILD " + $ep.ControlType.ProgrammaticName.Replace("ControlType.", "") + " name=[" + $ep.Name + "] help=[" + $ep.HelpText + "] id=[" + $ep.AutomationId + "] class=[" + $ep.ClassName + "]")
    }
}
