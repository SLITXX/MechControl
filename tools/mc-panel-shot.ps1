param(
    [string]$Png = "$PSScriptRoot\panel.png",
    [string]$Txt = "$PSScriptRoot\panel.txt"
)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing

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
        "$ct`t$n`tid=$($e.Current.AutomationId)`trect=$($e.Current.BoundingRectangle)"
    }
}
$lines | Out-File -FilePath $Txt -Encoding UTF8
Write-Output ("panel rect=" + $r + " elements=" + $all.Count)
