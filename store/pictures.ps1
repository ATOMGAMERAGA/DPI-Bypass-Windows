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
  [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int what, int[] box, int size);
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
foreach ($page in @{ Name = 'Durum'; File = 'durum' }, @{ Name = 'Siteler'; File = 'siteler' }, @{ Name = 'Neler korunsun'; File = 'neler-korunsun' }, @{ Name = 'Ayarlar'; File = 'vodafone-modu'; Press = 'Vodafone Sınırsız Modu' }) {
    $number++
    $item = $items | Where-Object { $_.Current.Name -eq $page.Name } | Select-Object -First 1
    if (-not $item) { Write-Host "no page $($page.Name)"; continue }
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [W]::SetCursorPos(1900, 1070) | Out-Null
    Start-Sleep 3
    if ($page.Press) {
        $named = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty, $page.Press)
        $button = @($window.FindAll('Descendants', $named)) | Where-Object { $_.Current.ControlType -eq [Windows.Automation.ControlType]::Button } | Select-Object -First 1
        $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep 2
    }
    # What is seen of the window, without the invisible border and the rounded corners.
    $edges = New-Object int[] 4
    [W]::DwmGetWindowAttribute($handle, 9, $edges, 16) | Out-Null
    $bitmap = New-Object Drawing.Bitmap ($edges[2] - $edges[0] - 4), ($edges[3] - $edges[1] - 4)
    $canvas = [Drawing.Graphics]::FromImage($bitmap)
    $canvas.CopyFromScreen($edges[0] + 2, $edges[1] + 2, 0, 0, $bitmap.Size)
    $canvas.Dispose()
    $bitmap.Save((Join-Path (Resolve-Path $Out).Path "$number-$($page.File).png"), [Drawing.Imaging.ImageFormat]::Png)
    Write-Host "$number-$($page.File) $($bitmap.Width)x$($bitmap.Height)"
    $bitmap.Dispose()
}
