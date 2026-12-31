<# Takes the four Store pictures of the open window. Windows PowerShell: it has UI Automation. #>
param([Parameter(Mandatory)] [string] $Out)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class W {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int t, uint flags);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int how);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
}
'@
[W]::SetProcessDPIAware() | Out-Null
New-Item -ItemType Directory -Force $Out | Out-Null
$process = Get-Process DpiBypass | Where-Object MainWindowTitle -eq 'DPI Bypass' | Select-Object -First 1
$handle = $process.MainWindowHandle
[W]::ShowWindow($handle, 9) | Out-Null
[W]::SetWindowPos($handle, [IntPtr](-1), 40, 20, 1440, 900, 0x40) | Out-Null
$window = [Windows.Automation.AutomationElement]::FromHandle($handle)
$tab = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::TabItem)
$items = @($window.FindAll('Descendants', $tab))
Write-Host "pages: $(($items | ForEach-Object { $_.Current.Name }) -join ', ')"
if (-not $items) {
    $window.FindAll('Descendants', [Windows.Automation.Condition]::TrueCondition) | Select-Object -First 40 | ForEach-Object { Write-Host "$($_.Current.ControlType.ProgrammaticName) $($_.Current.Name)" }
}
$number = 0
foreach ($page in @{ Name = 'Durum'; File = 'durum' }, @{ Name = 'Siteler'; File = 'siteler' }, @{ Name = 'Yöntem'; File = 'yontem' }, @{ Name = 'Ayarlar'; File = 'ayarlar' }) {
    $number++
    $item = $items | Where-Object { $_.Current.Name -eq $page.Name } | Select-Object -First 1
    if (-not $item) { Write-Host "no page $($page.Name)"; continue }
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [W]::SetCursorPos(1900, 1070) | Out-Null
    Start-Sleep 3
    $box = $window.Current.BoundingRectangle
    $bitmap = New-Object Drawing.Bitmap ([int]$box.Width), ([int]$box.Height)
    $canvas = [Drawing.Graphics]::FromImage($bitmap)
    $canvas.CopyFromScreen([int]$box.X, [int]$box.Y, 0, 0, $bitmap.Size)
    $canvas.Dispose()
    $bitmap.Save((Join-Path (Resolve-Path $Out).Path "$number-$($page.File).png"), [Drawing.Imaging.ImageFormat]::Png)
    Write-Host "$number-$($page.File) $($bitmap.Width)x$($bitmap.Height)"
    $bitmap.Dispose()
}
