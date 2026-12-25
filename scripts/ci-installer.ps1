<#
.SYNOPSIS
    Installs the previous release, upgrades it with the setup that was just built, and
    removes it again, on a real and disposable Windows.

.DESCRIPTION
    Changes the machine it runs on - Program Files, scheduled tasks, services - so it is
    for the build machine only. The unit tests cover the parts; what they cannot answer is
    whether the program Setup leaves behind is one whose permission is remembered, because
    that depends on the owner and rights of the files Setup itself created.
#>
param(
    [Parameter(Mandatory)] [string] $Setup,
    [string] $Previous
)

$ErrorActionPreference = 'Stop'
if (-not $env:CI) { throw 'This installs and removes the app; it is for the build machine.' }

$app = Join-Path $env:ProgramFiles 'DPI Bypass'
$logs = Join-Path $env:RUNNER_TEMP 'setup-logs'
New-Item -ItemType Directory -Path $logs -Force | Out-Null

function Invoke-Bounded([string] $file, [string[]] $arguments, [string] $what) {
    $process = Start-Process -FilePath $file -ArgumentList $arguments -PassThru
    $null = $process.Handle
    if (-not $process.WaitForExit(180000)) {
        $process.Kill()
        throw "$what did not finish in three minutes."
    }
    Write-Host "$what finished with $($process.ExitCode)."
    return $process.ExitCode
}

function Install([string] $file, [string] $name) {
    $log = Join-Path $logs "$name.log"
    $code = Invoke-Bounded $file @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$log`"") "Setup ($name)"
    if ($code -ne 0) { Get-Content $log -Tail 60 | Write-Host; throw "Setup ($name) failed with $code." }
}

function Get-EngineTask { Get-ScheduledTask -TaskName 'DpiBypass-Engine-*' -ErrorAction SilentlyContinue }

try {
    if ($Previous) { Install $Previous 'previous' }
    Install $Setup 'current'

    $exe = Join-Path $app 'DpiBypass.exe'
    Write-Host "Installed: $((Get-Item $exe).VersionInfo.FileVersion)"
    foreach ($name in 'DpiBypass.exe', 'DpiBypass.Recovery.exe', 'DpiBypass.Updater.exe', 'DpiBypass.Native.dll', 'WinDivert.dll', 'WinDivert64.sys') {
        if (-not (Test-Path (Join-Path $app $name))) { throw "$name was not installed." }
    }

    # The point of the exercise: the permission given to Setup is the only one asked for.
    $task = Get-EngineTask
    if (-not $task) {
        (Get-Acl $app).Sddl, (Get-Acl $exe).Sddl | Write-Host
        throw 'Setup did not record the permission; every logon would ask again.'
    }
    if ($task.Principal.RunLevel -ne 'Highest') { throw "The engine task runs as $($task.Principal.RunLevel)." }
    if ($task.Actions[0].Execute.Trim('"') -ne $exe) { throw "The engine task starts $($task.Actions[0].Execute)." }
    if ($task.Triggers) { throw 'The engine task starts by itself.' }
    if (-not (Get-ScheduledTask -TaskName 'DpiBypass-Autostart' -ErrorAction SilentlyContinue)) {
        throw 'The logon task was not registered.'
    }

    # The way the app updates itself: the small window is started, asks, runs Setup and
    # opens the app again. The user has turned autostart off since, and that has to last.
    Get-Process DpiBypass -ErrorAction SilentlyContinue | Stop-Process -Force
    Invoke-Bounded $exe @('--uninstall-autostart') 'Turning autostart off' | Out-Null
    $folder = Join-Path $env:RUNNER_TEMP "DpiBypass-Update-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $folder | Out-Null
    $updater = Join-Path $folder 'DpiBypass.Updater.exe'
    $copy = Join-Path $folder (Split-Path $Setup -Leaf)
    Copy-Item (Join-Path $app 'DpiBypass.Updater.exe') $updater
    Copy-Item $Setup $copy
    $said = Join-Path $folder 'said.txt'
    $before = Get-Date
    function Get-AppLog { @(Get-ChildItem (Join-Path $env:ProgramData 'DPI Bypass\logs') -Filter *.log | Sort-Object Name | Get-Content -Encoding utf8) }

    function Start-Update([string] $hash) {
        $process = Start-Process -FilePath $updater -PassThru -WorkingDirectory $folder -RedirectStandardOutput $said -ArgumentList @(
            '--setup', "`"$copy`"", '--sha256', $hash, '--app', "`"$exe`"", '--version', '1.2.3.4')
        $null = $process.Handle
        if (-not $process.WaitForExit(240000)) { $process.Kill(); throw 'The update did not finish in four minutes.' }
        Write-Host "The update finished with $($process.ExitCode) and said '$((Get-Content $said -Raw) -replace '\s')'."
        return $process.ExitCode
    }

    if ((Start-Update ('0' * 64)) -ne 4) { throw 'A setup with another hash was not refused.' }
    if (Get-Process DpiBypass -ErrorAction SilentlyContinue) { throw 'A refused update still did something.' }

    # Closing the running copy puts the network card back and switches this off with it.
    $settings = Join-Path $env:ProgramData 'DPI Bypass\settings.json'
    $chosen = Get-Content $settings -Raw | ConvertFrom-Json
    $chosen | Add-Member LowLatencyMode $true -Force
    $chosen | ConvertTo-Json -Depth 20 | Set-Content $settings -Encoding utf8

    $logged = (Get-AppLog).Count
    $code = Start-Update (Get-FileHash $Setup -Algorithm SHA256).Hash
    $log = Get-ChildItem $env:TEMP -Filter 'Setup Log*.txt' | Where-Object LastWriteTime -ge $before | Sort-Object LastWriteTime | Select-Object -Last 1
    if ($log) { Copy-Item $log.FullName (Join-Path $logs 'update.log') }
    if ($code -ne 0) { throw "The update failed with $code." }
    if ((Get-Content $said -Raw).Trim() -ne 'started') { throw 'The app would not have known when to close.' }
    if (-not $log) { throw 'Setup left no log of the update.' }
    if (-not (Select-String -Path $log.FullName -SimpleMatch 'every file is in place' -Quiet)) { throw 'The window was not told how far Setup was.' }
    if (Get-ScheduledTask -TaskName 'DpiBypass-Autostart' -ErrorAction SilentlyContinue) { throw 'The update turned autostart back on.' }
    if (-not (Get-EngineTask)) { throw 'The update lost the recorded permission.' }
    if (-not (Get-Content $settings -Raw | ConvertFrom-Json).LowLatencyMode) { throw 'The update turned ping lowering off.' }

    # Opened once, from the new installation, and with a window. This machine has UAC switched
    # off, which is where the app once left without a word.
    $limit = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 500
        $opened = @(Get-AppLog | Select-Object -Skip $logged | Where-Object { $_ -match 'klasör: (.+?)\\? · komut satırı: --show$' -and $Matches[1] -eq $app })
    } while ($opened.Count -eq 0 -and $limit.Elapsed.TotalSeconds -lt 30)
    if ($opened.Count -ne 1) { throw "The app was opened $($opened.Count) times after the update, not once." }
    $limit = [Diagnostics.Stopwatch]::StartNew()
    do { Start-Sleep -Milliseconds 500; $shown = Get-Process DpiBypass -ErrorAction SilentlyContinue | Where-Object MainWindowTitle -eq 'DPI Bypass' }
    while (-not $shown -and $limit.Elapsed.TotalSeconds -lt 60)
    if (-not $shown) { throw 'The app was started after the update but showed no window.' }
    Write-Host "Opened again: $($opened[0])"
    Invoke-Bounded $exe @('--install-autostart') 'Turning autostart on' | Out-Null

    $code = Invoke-Bounded (Join-Path $app 'unins000.exe') @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') 'Uninstall'
    if ($code -ne 0) { throw "Uninstall failed with $code." }

    # Only now: the app that was opened after the update held the file its opener wrote to.
    Remove-Item $folder -Recurse -Force -ErrorAction SilentlyContinue

    # The uninstaller hands over to a copy of itself, so the first process ending is not
    # the end of the work.
    $limit = [Diagnostics.Stopwatch]::StartNew()
    while (((Test-Path $exe) -or (Get-EngineTask)) -and $limit.Elapsed.TotalSeconds -lt 90) { Start-Sleep -Seconds 1 }
    if (Test-Path $exe) { throw 'The program is still installed.' }
    if (Get-EngineTask) { throw 'The recorded permission outlived the program.' }
    if (Get-ScheduledTask -TaskName 'DpiBypass-Autostart' -ErrorAction SilentlyContinue) { throw 'The logon task outlived the program.' }

    Write-Host 'Installed over the previous release, updated from the app, permission recorded, removed without a trace.'
}
finally {
    Get-ChildItem $logs -Filter *.log | ForEach-Object {
        Write-Host "--- $($_.Name)"
        Select-String -Path $_.FullName -Pattern 'Parameters:|exit code|rror' | ForEach-Object { Write-Host $_.Line }
    }
    Get-ChildItem (Join-Path $env:ProgramData 'DPI Bypass\logs') -Filter *.log -ErrorAction SilentlyContinue |
        ForEach-Object { Get-Content $_.FullName -Tail 40 | Write-Host }
}
