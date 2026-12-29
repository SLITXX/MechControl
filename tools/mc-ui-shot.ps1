param(
    [string]$NavId = "NavLighting",
    [string]$Png = "$PSScriptRoot\mc-lighting.png",
    [string]$Txt = "$PSScriptRoot\mc-uia.txt"
)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing

$p = Get-Process MechControl -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { Write-Output "MechControl not running"; exit 1 }

$root = [System.Windows.Automation.AutomationElement]::RootElement
$tops = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
$win = $null
foreach ($w in $tops) {
    if ($w.Current.ProcessId -ne $p.Id) { continue }
    if ($win -eq $null -or
        $w.Current.BoundingRectangle.Width -gt $win.Current.BoundingRectangle.Width) {
        $win = $w
    }
}
if (-not $win) { Write-Output "window not found"; exit 1 }

$wp = $win.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
$wp.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Normal)
Start-Sleep -Milliseconds 700

if ($NavId) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $NavId)
    $nav = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
    Write-Output ("nav found: " + [bool]$nav)
    if ($nav) {
        try {
            $inv = $nav.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
            $inv.Invoke()
        } catch {
            try {
                $sel = $nav.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
                $sel.Select()
            } catch {
                Write-Output ("invoke failed: " + $_.Exception.Message)
            }
        }
    }
}

Start-Sleep -Milliseconds 1400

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
        "$ct`t$n`tid=$($e.Current.AutomationId)"
    }
}
$lines | Out-File -FilePath $Txt -Encoding UTF8
Write-Output ("elements=" + $all.Count)
