param([int]$TargetPid = 32876)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

function Get-Window {
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $tops = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($w in $tops) {
        if ($w.Current.ProcessId -eq $TargetPid) { return $w }
    }
    return $null
}

function Get-Radios($win) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::RadioButton)
    return $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Select-Radio($radio, $label) {
    if (-not $radio) { Write-Output ("MISS " + $label); return }
    try {
        $pat = $radio.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
        $pat.Select()
        Write-Output ((Get-Date).ToString("HH:mm:ss.fff") + " SELECT " + $label)
    } catch {
        Write-Output ((Get-Date).ToString("HH:mm:ss.fff") + " FAIL " + $label + " " + $_.Exception.Message)
    }
}

$win = Get-Window
if (-not $win) { Write-Output "window not found"; exit 1 }

$byId = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::AutomationIdProperty, "SlientRadio")
$slient = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $byId)
$byId2 = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::AutomationIdProperty, "OverClockRadio")
$over = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $byId2)

Write-Output ((Get-Date).ToString("HH:mm:ss.fff") + " READY slient=" + [bool]$slient + " over=" + [bool]$over)

Start-Sleep -Seconds 5

$radios = Get-Radios $win
Select-Radio $radios[1] "BALANCE"
Start-Sleep -Seconds 9

Select-Radio $over "OVERCLOCK_TURBO"
Start-Sleep -Seconds 11

Select-Radio $slient "SILENT_TURBO"
Start-Sleep -Seconds 11

Select-Radio $over "OVERCLOCK_TURBO_2"
Start-Sleep -Seconds 9

Select-Radio $slient "SILENT_TURBO_RESTORE"
Write-Output ((Get-Date).ToString("HH:mm:ss.fff") + " DONE")
