param(
    [int]$TargetPid = 0,
    [int]$NavIndex = -1,
    [string]$Png = "$PSScriptRoot\ccu-ui.png",
    [string]$Txt = "$PSScriptRoot\ccu-ui.txt"
)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing

if ($TargetPid -eq 0) {
    $p = Get-Process CCUWinUI -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $p) { Write-Output "CCUWinUI not running"; exit 1 }
    $TargetPid = $p.Id
}

$root = [System.Windows.Automation.AutomationElement]::RootElement
$tops = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
$win = $null
foreach ($w in $tops) { if ($w.Current.ProcessId -eq $TargetPid) { $win = $w; break } }
if (-not $win) { Write-Output "window not found"; exit 1 }

$wp = $win.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
$wp.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Normal)
Start-Sleep -Milliseconds 800

if ($NavIndex -ge 0) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::ListItem)
    $items = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
    Write-Output ("listitems=" + $items.Count)
    if ($NavIndex -lt $items.Count) {
        $item = $items[$NavIndex]
        try {
            ($item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()
            Write-Output ("selected=" + $item.Current.Name)
        } catch {
            Write-Output ("select failed: " + $_.Exception.Message)
        }
    }
    Start-Sleep -Milliseconds 1400
}

$r = $win.Current.BoundingRectangle
$bmp = New-Object System.Drawing.Bitmap([int]$r.Width, [int]$r.Height)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen([int]$r.X, [int]$r.Y, 0, 0, $bmp.Size)
$bmp.Save($Png, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose()
$bmp.Dispose()

$all = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
$lines = foreach ($e in $all) {
    $n = $e.Current.Name
    if ($n) {
        $ct = $e.Current.ControlType.ProgrammaticName.Replace("ControlType.", "")
        "$ct`t$n`tid=$($e.Current.AutomationId)`toff=$($e.Current.IsOffscreen)`trect=$($e.Current.BoundingRectangle)"
    }
}
$lines | Out-File -FilePath $Txt -Encoding UTF8
Write-Output ("elements=" + $all.Count + " pid=" + $TargetPid)
