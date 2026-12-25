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
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowW(string kind, string title);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr window, uint message, IntPtr first, IntPtr second);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")] public static extern bool SetFlag(uint action, uint number, IntPtr on, uint how);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window, int how);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint what, int x, int y, int data, IntPtr extra);
    [DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint what, IntPtr extra);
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

function Get-Screen {
    $rect = New-Object Desk+Rect
    [void][Desk]::DwmGetWindowAttribute($script:window, 9, [ref]$rect, 16)
    if ($rect.Right -le $rect.Left) { return }
    $bitmap = New-Object Drawing.Bitmap ($rect.Right - $rect.Left), ($rect.Bottom - $rect.Top)
    $canvas = [Drawing.Graphics]::FromImage($bitmap)
    $canvas.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $bitmap.Size)
    $canvas.Dispose()
    return $bitmap
}

function Save-Shot($Bitmap, [string] $Name, [string] $Kind) {
    if (-not $Bitmap) { return }
    $script:count++
    $file = Join-Path $Out ('{0:000}-{1}.{2}' -f $script:count, $Name, $Kind)
    if ($Kind -eq 'jpg') { $Bitmap.Save($file, [Drawing.Imaging.ImageFormat]::Jpeg) } else { $Bitmap.Save($file) }
    $Bitmap.Dispose()
}

function Get-Shot([string] $Name) { Save-Shot (Get-Screen) $Name 'png' }

# As many pictures as the time allows, written down only afterwards: saving one takes
# longer than the movement it is a picture of.
function Get-Burst([string] $Name, [int] $Milliseconds, [int] $Every = 0) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $taken = @()
    while ($clock.ElapsedMilliseconds -lt $Milliseconds) {
        $at = $clock.ElapsedMilliseconds
        $taken += , @($at, (Get-Screen))
        if ($Every) { Start-Sleep -Milliseconds ([Math]::Max(0, $Every - ($clock.ElapsedMilliseconds - $at))) }
    }
    foreach ($one in $taken) { Save-Shot $one[1] ('{0}-{1:0000}ms' -f $Name, $one[0]) 'jpg' }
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
    [void][Desk]::SetCursorPos(700, 420)
    for ($i = 0; $i -lt [Math]::Abs($Notches); $i++) {
        [Desk]::mouse_event(0x800, 0, 0, 120 * [Math]::Sign($Notches), [IntPtr]::Zero)
        Start-Sleep -Milliseconds 40
    }
    Start-Sleep -Milliseconds 300
}

function Click-At([int] $X, [int] $Y) {
    $scale = [Desk]::GetDpiForWindow($script:window) / 96
    $rect = New-Object Desk+Rect
    [void][Desk]::DwmGetWindowAttribute($script:window, 9, [ref]$rect, 16)
    [void][Desk]::SetCursorPos($rect.Left + [int]($X * $scale), $rect.Top + [int]($Y * $scale))
    Start-Sleep -Milliseconds 80
    [Desk]::mouse_event(2, 0, 0, 0, [IntPtr]::Zero)
    [Desk]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero)
}

function Wait-Window([string] $Burst) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $script:window = [IntPtr]::Zero
    while ($clock.Elapsed.TotalSeconds -lt 40) {
        $found = [Desk]::FindWindowW([NullString]::Value, 'DPI Bypass')
        if ($found -ne [IntPtr]::Zero -and [Desk]::IsWindowVisible($found)) {
            $script:window = $found
            if ($Burst) { Get-Burst $Burst 1600 }
            [void][Desk]::SetForegroundWindow($found)
            return
        }
        Start-Sleep -Milliseconds 5
    }
    throw 'The window never came.'
}

function Start-App([string] $Burst) {
    # A build machine is an administrator, and the app shows no window to one.
    runas.exe /trustlevel:0x20000 "`"$App`"" | Out-Null
    Wait-Window $Burst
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

# A server has them off; a home computer does not.
[void][Desk]::SetFlag(0x1043, 0, [IntPtr]1, 3)

# A new Windows 11 covers the whole screen with its own first questions.
reg.exe add 'HKLM\SOFTWARE\Policies\Microsoft\Windows\OOBE' /v DisablePrivacyExperience /t REG_DWORD /d 1 /f | Out-Null
Get-Process WWAHost, CloudExperienceHost*, UserOOBEBroker, WebExperienceHostApp -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep 3
# What Windows 11 opens on its own in the meantime: the start menu, and an offer to install Linux.
$watch = Start-Process pwsh '-NoProfile', '-Command', 'while ($true) { Get-Process wsl -ErrorAction Ignore | Stop-Process -Force; Start-Sleep -Milliseconds 700 }' -WindowStyle Hidden -PassThru
[Desk]::keybd_event(0x1B, 0, 0, [IntPtr]::Zero); [Desk]::keybd_event(0x1B, 0, 2, [IntPtr]::Zero)
Start-Sleep 1
Write-Host "on screen: $((Get-Process | Where-Object MainWindowHandle -ne 0 | ForEach-Object { "$($_.Name) [$($_.MainWindowTitle)]" }) -join ', ')"

try {
    if (Wants 'welcome') {
        foreach ($theme in 'light', 'dark') {
            Set-Look $theme
            Set-Settings $quiet
            Start-App "welcome-$theme-start"
            Start-Sleep 2
            Set-Size 1080 780
            Get-Shot "welcome-$theme"
            Click-At 1000 740
            Get-Burst "welcome-$theme-next" 400
            1..3 | ForEach-Object { Start-Sleep 1; Click-At 1000 740 }
            Get-Burst "welcome-$theme-leave" 500
            Start-Sleep 1
            Get-Shot "welcome-$theme-after"
            Stop-App
        }
    }

    foreach ($theme in 'dark', 'light') {
        if (-not (Wants $theme)) { continue }
        Set-Look $theme
        Set-Settings $done
        Start-App "$theme-start"
        Start-Sleep 3
        Set-Size 1080 780
        foreach ($page in $pages) {
            Click (Find $page 'TabItem')
            if ($theme -eq 'dark') { Get-Burst "$theme-$page-to" 500 }
            Start-Sleep 1
            [void][Desk]::SetCursorPos(700, 420)
            Start-Sleep -Milliseconds 300
            Get-Shot "$theme-$page"
            if ($page -in 'Durum', 'Siteler', 'Günlük') { continue }
            $turns = if ($page -eq 'Ayarlar') { 14 } else { 2 }
            for ($i = 1; $i -le $turns; $i++) { Wheel -9; Get-Shot "$theme-$page-down-$i" }
        }
        if ($theme -eq 'dark') {
            Click (Find 'Durum' 'TabItem'); Start-Sleep 1
            Click-At 600 632; Get-Burst 'details-open' 500; Start-Sleep 1; Get-Shot 'details'
            Wheel -20; Get-Shot 'details-end'
            Click (Find 'Yöntem' 'TabItem'); Start-Sleep 1
            Click-At 500 446; Get-Burst 'list-open' 400; Get-Shot 'list'
            Click-At 850 130; Start-Sleep 1
            Click (Find 'Ayarlar' 'TabItem'); Start-Sleep 1
            Wheel 200
            foreach ($turn in 1, 2) { Click-At 984 281; Get-Burst "switch-$turn" 400; Start-Sleep 1; Get-Shot "switch-$turn-after" }
            Click-At 372 164; Get-Burst 'jump' 1600 60; Get-Shot 'jump-after'
        }
        Stop-App
    }

    if (Wants 'sizes') {
        Set-Look 'dark'
        Set-Settings $done
        Start-App
        Start-Sleep 3
        foreach ($size in @(760, 560), @(1500, 950)) {
            Set-Size @size
            foreach ($page in $pages) {
                Click (Find $page 'TabItem')
                if ($page -eq 'Günlük') { Get-Burst "size-$($size[0])-$page-to" 1500 40 }
                Start-Sleep 1
                Get-Shot "size-$($size[0])-$page"
            }
        }
        Set-Size 900 600
        for ($i = 0; $i -lt 14; $i++) {
            [void][Desk]::SetWindowPos($script:window, [IntPtr]::Zero, 60, 20, 900 + 45 * $i, 600 + 25 * $i, 0x40)
            Start-Sleep -Milliseconds 16
            Save-Shot (Get-Screen) "growing-$i" 'jpg'
        }
        [void][Desk]::ShowWindow($script:window, 3); Get-Burst 'maximise' 500; Start-Sleep 1; Get-Shot 'size-maximised'
        [void][Desk]::ShowWindow($script:window, 9); Get-Burst 'restore' 500
        [void][Desk]::ShowWindow($script:window, 6); Start-Sleep 2
        [void][Desk]::ShowWindow($script:window, 9); Get-Burst 'from-minimised' 700
        [void][Desk]::PostMessageW($script:window, 0x10, [IntPtr]::Zero, [IntPtr]::Zero); Start-Sleep 3
        Start-App 'from-tray'; Start-Sleep 1; Get-Shot 'from-tray-after'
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
            Set-Size 1080 660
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
        Click-At 341 217
        Get-Burst 'connect' 1500
        Get-Burst 'connect-later' 24000 600
        Start-Sleep 8
        Get-Shot 'connected'
        foreach ($page in 'Neler korunsun', 'Siteler', 'Yöntem', 'Ayarlar', 'Durum') { Click (Find $page 'TabItem'); Start-Sleep 1; Get-Shot "connected-$page" }
        Click-At 341 217
        Get-Burst 'disconnect' 1500
        Start-Sleep 8
        Get-Shot 'disconnected'
        Stop-App
    }
}
finally {
    Stop-App
    $watch | Stop-Process -Force -ErrorAction SilentlyContinue
    Get-ChildItem (Join-Path $env:ProgramData 'DPI Bypass\logs') -File -ErrorAction SilentlyContinue | Copy-Item -Destination $Out
}
