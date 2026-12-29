<#
.SYNOPSIS
    Installs the app the way a person does, through the setup window, and takes pictures.

.DESCRIPTION
    scripts/ci-installer.ps1 covers the silent installation, which never draws the window
    in installer/SetupScreen.iss. When that window fails Setup falls back to its plain
    pages and still installs, so nothing else would notice; this does.

    Changes the machine it runs on, so it is for the build machine only.
#>
param(
    [Parameter(Mandatory)] [string] $Setup,
    [Parameter(Mandatory)] [string] $Out
)

$ErrorActionPreference = 'Stop'
if (-not $env:CI) { throw 'This installs and removes the app; it is for the build machine.' }

Add-Type -AssemblyName System.Drawing, System.Windows.Forms
Add-Type -Namespace Native -Name Window -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool GetWindowRect(System.IntPtr window, out System.Drawing.Rectangle area);
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr window);
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern int GetWindowLong(System.IntPtr window, int index);
'@ -ReferencedAssemblies System.Drawing.Primitives, System.Runtime

New-Item -ItemType Directory -Path $Out -Force | Out-Null
$exe = Join-Path $env:ProgramFiles 'DPI Bypass\DpiBypass.exe'
$shortcut = Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory')) 'DPI Bypass.lnk'
$log = Join-Path $env:RUNNER_TEMP 'setup-screen.log'

function Get-SetupWindow {
    Get-Process | Where-Object { $_.ProcessName -like 'DpiBypass-Setup*' -and $_.MainWindowHandle -ne 0 } |
        Select-Object -First 1 -ExpandProperty MainWindowHandle
}

function Save-Picture([IntPtr] $window, [string] $name) {
    # Read as left, top, right and bottom, whatever the type calls them.
    $area = New-Object System.Drawing.Rectangle
    [void][Native.Window]::GetWindowRect($window, [ref] $area)
    $size = New-Object System.Drawing.Size ($area.Width - $area.X), ($area.Height - $area.Y)
    if ($size.Width -le 0) { return }
    $picture = New-Object System.Drawing.Bitmap $size.Width, $size.Height
    $graphics = [System.Drawing.Graphics]::FromImage($picture)
    $graphics.CopyFromScreen($area.X, $area.Y, 0, 0, $size)
    $picture.Save((Join-Path $Out "$name.png"))
    $graphics.Dispose(); $picture.Dispose()
}

function Wait-For([string] $what, [int] $seconds, [scriptblock] $condition) {
    $limit = [Diagnostics.Stopwatch]::StartNew()
    while (-not (& $condition)) {
        if ($limit.Elapsed.TotalSeconds -gt $seconds) { throw "Waited $seconds seconds for $what." }
        Start-Sleep -Milliseconds 100
    }
}

function Get-Log { if (Test-Path $log) { Get-Content $log -Raw } else { '' } }

if (Test-Path $exe) { throw 'The app is already installed.' }
[void][Native.Window]::SetCursorPos(2, 2)
$process = Start-Process $Setup '/LANG=turkish', "/LOG=`"$log`"" -PassThru
$null = $process.Handle
try {
    Wait-For 'the setup window' 60 { Get-SetupWindow }
    Start-Sleep -Seconds 2
    $window = Get-SetupWindow

    # The plain pages have a title bar and the setup window has not.
    if ([Native.Window]::GetWindowLong($window, -16) -band 0x00C00000) { throw 'Setup shows its plain pages.' }
    Save-Picture $window '1-start'

    [void][Native.Window]::SetForegroundWindow($window)
    Start-Sleep -Milliseconds 300
    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')

    $limit = [Diagnostics.Stopwatch]::StartNew()
    for ($index = 0; (Get-Log) -notmatch 'Need to restart Windows\?'; $index++) {
        if ($limit.Elapsed.TotalSeconds -gt 180) { throw 'Setup did not finish in three minutes.' }
        Save-Picture $window ('2-installing-{0:00}' -f $index)
        Start-Sleep -Milliseconds 700
    }
    Start-Sleep -Seconds 1
    Save-Picture $window '3-finished'

    # Opens the app and closes Setup.
    [void][Native.Window]::SetForegroundWindow($window)
    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
    if (-not $process.WaitForExit(60000)) { throw 'Setup did not close.' }
    if ($process.ExitCode -ne 0) { throw "Setup ended with $($process.ExitCode)." }

    if (-not (Test-Path $exe)) { throw 'The app was not installed.' }
    if (-not (Test-Path $shortcut)) { throw 'The desktop shortcut was chosen and not made.' }
    if (-not (Get-ScheduledTask -TaskName 'DpiBypass-Autostart' -ErrorAction SilentlyContinue)) { throw 'Starting with Windows was chosen and not set up.' }
    if ((Get-Log) -match 'The setup screen (failed|could not be made)[^\r\n]*') { throw $Matches[0] }
    Wait-For 'the app' 30 { Get-Process DpiBypass -ErrorAction SilentlyContinue }
    Write-Host 'Installed through the setup window.'
}
finally {
    if (-not $process.HasExited) { Save-Picture (Get-SetupWindow) '9-stuck'; $process.Kill($true) }
    Get-Content $log -ErrorAction SilentlyContinue | Where-Object { $_ -notmatch 'DLL|dll' } | Select-Object -Last 60 | Write-Host
    $remover = Join-Path $env:ProgramFiles 'DPI Bypass\unins000.exe'
    if (Test-Path $remover) { Start-Process $remover '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait }
}
