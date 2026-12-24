# Opens the app on this machine's real desktop, uses it like a person would, and keeps
# what the screen showed. The layout self-test draws into bitmaps of its own; only this
# sees what Windows makes of the window: its material, its font smoothing, its scaling.
param(
    [Parameter(Mandatory)] [string] $App,
    [Parameter(Mandatory)] [string] $Out,
    [string[]] $Only
)

$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $Out | Out-Null
Add-Type -AssemblyName System.Drawing, UIAutomationClient, UIAutomationTypes, WindowsBase
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class Desk
{
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window, int how);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint what, int x, int y, int data, IntPtr extra);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rect value, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool SystemParametersInfoW(uint action, uint number, string text, uint how);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr first, string second, uint how, uint wait, out IntPtr result);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] public struct Mode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        public ushort Spec, Driver, Size, Extra; public uint Fields;
        public int X, Y; public uint Orientation, FixedOutput; public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Form;
        public ushort LogPixels; public uint Bits, Width, Height, Flags, Frequency;
        public uint A, B, C, D, E, F, G, H;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettingsW(string device, int number, ref Mode mode);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsW(ref Mode mode, uint flags);
    public static int Resize(uint width, uint height)
    {
        var mode = new Mode { Size = (ushort)Marshal.SizeOf<Mode>() };
        EnumDisplaySettingsW(null, -1, ref mode);
        mode.Width = width; mode.Height = height; mode.Fields = 0x80000 | 0x100000;
        return ChangeDisplaySettingsW(ref mode, 0);
    }

    [StructLayout(LayoutKind.Sequential)] struct Path { public long Source; public uint SourceId, SourceMode, SourceStatus; public long Target; public uint TargetId, T1, T2, T3, T4, T5, T6, T7, T8, T9, Flags; }
    [StructLayout(LayoutKind.Sequential, Size = 64)] struct Info { public long A; }
    [StructLayout(LayoutKind.Sequential)] struct Scale { public int Type; public uint Size; public long Adapter; public uint Id; public int Value, Current, Maximum; }
    [StructLayout(LayoutKind.Sequential)] struct NewScale { public int Type; public uint Size; public long Adapter; public uint Id; public int Value; }
    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] Path[] path, ref uint modes, [Out] Info[] mode, IntPtr topology);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref Scale packet);
    [DllImport("user32.dll")] static extern int DisplayConfigSetDeviceInfo(ref NewScale packet);
    /// Percent, the way the slider in Windows' settings does it.
    public static string SetScale(int percent)
    {
        int[] steps = { 100, 125, 150, 175, 200, 225, 250, 300, 350 };
        GetDisplayConfigBufferSizes(2, out var paths, out var modes);
        var path = new Path[paths]; var mode = new Info[modes];
        var queried = QueryDisplayConfig(2, ref paths, path, ref modes, mode, IntPtr.Zero);
        if (paths == 0) return "no display path (" + queried + ")";
        var now = new Scale { Type = -3, Size = (uint)Marshal.SizeOf<Scale>(), Adapter = path[0].Source, Id = path[0].SourceId };
        var got = DisplayConfigGetDeviceInfo(ref now);
        // Value is the lowest step relative to the recommended one, so -Value is its index.
        var to = new NewScale { Type = -4, Size = (uint)Marshal.SizeOf<NewScale>(), Adapter = now.Adapter, Id = now.Id, Value = Array.IndexOf(steps, percent) + now.Value };
        return "get " + got + " (" + now.Value + "," + now.Current + "," + now.Maximum + ") set " + DisplayConfigSetDeviceInfo(ref to);
    }
}
'@
[void][Desk]::SetProcessDpiAwarenessContext([IntPtr](-4))

$desktop = [Windows.Automation.AutomationElement]::RootElement
$script:count = 0

function Set-Look([string] $Theme) {
    $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize'
    if (-not (Test-Path $key)) { New-Item $key -Force | Out-Null }
    $light = [int]($Theme -eq 'light')
    Set-ItemProperty $key AppsUseLightTheme $light -Type DWord
    Set-ItemProperty $key SystemUsesLightTheme $light -Type DWord
    Set-ItemProperty $key EnableTransparency 1 -Type DWord
    $answer = [IntPtr]::Zero
    [void][Desk]::SendMessageTimeoutW([IntPtr]0xffff, 0x1A, [IntPtr]::Zero, 'ImmersiveColorSet', 2, 2000, [ref]$answer)
    Start-Sleep 1
}

function Get-Shot([string] $Name, [switch] $Quick) {
    $rect = New-Object Desk+Rect
    [void][Desk]::DwmGetWindowAttribute($script:window, 9, [ref]$rect, 16)
    $bitmap = New-Object Drawing.Bitmap ($rect.Right - $rect.Left), ($rect.Bottom - $rect.Top)
    $canvas = [Drawing.Graphics]::FromImage($bitmap)
    $canvas.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $bitmap.Size)
    $canvas.Dispose()
    $script:count++
    $file = Join-Path $Out ('{0:000}-{1}' -f $script:count, $Name)
    if ($Quick) { $bitmap.Save("$file.jpg", [Drawing.Imaging.ImageFormat]::Jpeg) } else { $bitmap.Save("$file.png") }
    $bitmap.Dispose()
}

function Find([string] $Name, [string] $Type) {
    $root = [Windows.Automation.AutomationElement]::FromHandle($script:window)
    $named = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), $Name
    foreach ($found in $root.FindAll('Descendants', $named)) {
        if (-not $Type -or $found.Current.ControlType.ProgrammaticName -eq "ControlType.$Type") { return $found }
    }
}

function Move-To($Element) {
    $area = $Element.Current.BoundingRectangle
    [void][Desk]::SetCursorPos([int]($area.X + $area.Width / 2), [int]($area.Y + $area.Height / 2))
}

function Click($Element) {
    if (-not $Element) { Write-Host 'nothing to click'; return }
    Move-To $Element
    Start-Sleep -Milliseconds 60
    [Desk]::mouse_event(2, 0, 0, 0, [IntPtr]::Zero)
    [Desk]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero)
}

function Wheel([int] $Notches) {
    for ($i = 0; $i -lt [Math]::Abs($Notches); $i++) {
        [Desk]::mouse_event(0x800, 0, 0, 120 * [Math]::Sign($Notches), [IntPtr]::Zero)
        Start-Sleep -Milliseconds 40
    }
    Start-Sleep -Milliseconds 300
}

function Start-App([int] $Width = 1080, [int] $Height = 780) {
    # A build machine is an administrator, and the app shows no window to one.
    runas.exe /trustlevel:0x20000 "`"$App`"" | Out-Host
    $script:window = [IntPtr]::Zero
    for ($i = 0; $i -lt 100 -and $script:window -eq [IntPtr]::Zero; $i++) {
        Start-Sleep -Milliseconds 200
        foreach ($one in Get-Process DpiBypass -ErrorAction SilentlyContinue) {
            if ($one.MainWindowHandle -ne [IntPtr]::Zero) { $script:window = $one.MainWindowHandle }
        }
    }
    if ($script:window -eq [IntPtr]::Zero) { throw 'The window never came.' }
    [void][Desk]::SetForegroundWindow($script:window)
}

function Set-Size([int] $Width, [int] $Height) {
    $scale = [Desk]::GetDpiForWindow($script:window) / 96
    [void][Desk]::SetWindowPos($script:window, [IntPtr]::Zero, 60, 20, [int]($Width * $scale), [int]($Height * $scale), 0x40)
    Start-Sleep -Milliseconds 700
}

function Stop-App {
    Get-Process DpiBypass, DpiBypass.Recovery -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep 1
}

function Set-Settings([hashtable] $Values) {
    $file = Join-Path $env:ProgramData 'DPI Bypass\settings.json'
    New-Item -ItemType Directory -Force (Split-Path $file) | Out-Null
    $Values | ConvertTo-Json | Set-Content $file -Encoding utf8
    icacls (Split-Path $file) /grant '*S-1-5-32-545:(OI)(CI)F' /T /Q | Out-Null
}

function Wants([string] $Part) { -not $Only -or $Only -contains $Part }

$pages = 'Durum', 'Neler korunsun', 'Siteler', 'Yöntem', 'Ayarlar', 'Günlük'
$quiet = @{ StartEngineOnLaunch = $false; StartWithWindows = $false; CheckForUpdates = $false; MicaIntroduced = $true; Appearance = 'Mica' }
$done = $quiet + @{ WelcomeCompleted = $true; ShowWelcomeOnStartup = $false; HasShownWindow = $true }

Write-Host "resize: $([Desk]::Resize(1920, 1080)); windows: $([Environment]::OSVersion.Version)"
$paper = Join-Path $env:TEMP 'paper.bmp'
$bitmap = New-Object Drawing.Bitmap 1920, 1080
$canvas = [Drawing.Graphics]::FromImage($bitmap)
$area = New-Object Drawing.Rectangle 0, 0, 1920, 1080
$canvas.FillRectangle((New-Object Drawing.Drawing2D.LinearGradientBrush $area, ([Drawing.Color]::OrangeRed), ([Drawing.Color]::DodgerBlue), 20), $area)
$bitmap.Save($paper, [Drawing.Imaging.ImageFormat]::Bmp)
[void][Desk]::SystemParametersInfoW(20, 0, $paper, 3)

try {
    if (Wants 'welcome') {
        Set-Look 'light'
        Set-Settings $quiet
        Start-App
        1..6 | ForEach-Object { Get-Shot "welcome-start-$_" -Quick; Start-Sleep -Milliseconds 150 }
        Start-Sleep 2
        Set-Size 1080 780
        for ($step = 1; $step -le 5; $step++) {
            Get-Shot "welcome-$step"
            $next = Find 'İleri' 'Button'
            if (-not $next) { $next = Find 'Başla' 'Button' }
            if (-not $next) { break }
            Click $next
            1..4 | ForEach-Object { Get-Shot "welcome-$step-to-$_" -Quick; Start-Sleep -Milliseconds 40 }
            Start-Sleep 1
        }
        Get-Shot 'welcome-after'
        Stop-App
    }

    foreach ($theme in 'dark', 'light') {
        if (-not (Wants $theme)) { continue }
        Set-Look $theme
        Set-Settings $done
        Start-App
        Start-Sleep 3
        Set-Size 1080 780
        foreach ($page in $pages) {
            Click (Find $page 'TabItem')
            if ($theme -eq 'dark') { 1..5 | ForEach-Object { Get-Shot "$theme-$page-to-$_" -Quick; Start-Sleep -Milliseconds 30 } }
            Start-Sleep 1
            [void][Desk]::SetCursorPos(700, 420)
            Start-Sleep -Milliseconds 300
            Get-Shot "$theme-$page"
            if ($page -notin 'Durum', 'Günlük') {
                Wheel -5; Get-Shot "$theme-$page-scrolled"
                Wheel -30; Get-Shot "$theme-$page-end"
            }
        }
        Stop-App
    }

    if (Wants 'sizes') {
        Set-Look 'dark'
        Set-Settings $done
        Start-App
        Start-Sleep 3
        foreach ($size in @(760, 560), @(900, 640), @(1500, 950)) {
            Set-Size @size
            foreach ($page in 'Durum', 'Yöntem', 'Ayarlar') { Click (Find $page 'TabItem'); Start-Sleep 1; Get-Shot "size-$($size[0])-$page" }
        }
        [void][Desk]::ShowWindow($script:window, 3); Start-Sleep 1; Get-Shot 'size-maximised'
        [void][Desk]::ShowWindow($script:window, 9); Start-Sleep 1; Get-Shot 'size-restored'
        [void][Desk]::ShowWindow($script:window, 6); Start-Sleep 1
        [void][Desk]::ShowWindow($script:window, 9); Start-Sleep 1; Get-Shot 'size-back-from-minimised'
        Set-Look 'light'; Start-Sleep 1; Get-Shot 'switched-to-light'
        Set-Look 'dark'; Start-Sleep 1; Get-Shot 'switched-to-dark'
        Stop-App
    }

    if (Wants 'scale') {
        foreach ($scale in 125, 150) {
            Write-Host "scale $scale`: $([Desk]::SetScale($scale))"
            Start-Sleep 2
            Set-Settings $done
            Start-App
            Start-Sleep 3
            Write-Host "dpi of the window: $([Desk]::GetDpiForWindow($script:window))"
            Set-Size 1080 690
            foreach ($page in 'Durum', 'Neler korunsun', 'Yöntem', 'Ayarlar') { Click (Find $page 'TabItem'); Start-Sleep 1; Get-Shot "scale-$scale-$page" }
            Stop-App
        }
        Write-Host "scale 100: $([Desk]::SetScale(100))"
    }

    if (Wants 'connect') {
        Set-Look 'dark'
        Set-Settings $done
        Start-App
        Start-Sleep 3
        Set-Size 1080 780
        Click (Find 'Korumayı aç' 'Button')
        1..24 | ForEach-Object { Get-Shot "connect-$_" -Quick; Start-Sleep -Milliseconds 350 }
        Start-Sleep 5
        Get-Shot 'connected'
        foreach ($page in 'Neler korunsun', 'Yöntem', 'Ayarlar', 'Durum') { Click (Find $page 'TabItem'); Start-Sleep 1; Get-Shot "connected-$page" }
        Click (Find 'Korumayı kapat' 'Button')
        Start-Sleep 5
        Get-Shot 'after-stop'
        Stop-App
    }
}
finally {
    Stop-App
    Get-ChildItem (Join-Path $env:ProgramData 'DPI Bypass\logs') -File -ErrorAction SilentlyContinue | Copy-Item -Destination $Out
}
