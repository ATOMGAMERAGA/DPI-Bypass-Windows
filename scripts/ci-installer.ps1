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
    foreach ($name in 'DpiBypass.exe', 'DpiBypass.Recovery.exe', 'DpiBypass.Native.dll', 'WinDivert.dll', 'WinDivert64.sys') {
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

    $code = Invoke-Bounded (Join-Path $app 'unins000.exe') @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') 'Uninstall'
    if ($code -ne 0) { throw "Uninstall failed with $code." }

    # The uninstaller hands over to a copy of itself, so the first process ending is not
    # the end of the work.
    $limit = [Diagnostics.Stopwatch]::StartNew()
    while (((Test-Path $exe) -or (Get-EngineTask)) -and $limit.Elapsed.TotalSeconds -lt 90) { Start-Sleep -Seconds 1 }
    if (Test-Path $exe) { throw 'The program is still installed.' }
    if (Get-EngineTask) { throw 'The recorded permission outlived the program.' }
    if (Get-ScheduledTask -TaskName 'DpiBypass-Autostart' -ErrorAction SilentlyContinue) { throw 'The logon task outlived the program.' }

    Write-Host 'Installed over the previous release, permission recorded, removed without a trace.'
}
finally {
    Get-ChildItem $logs -Filter *.log | ForEach-Object {
        Write-Host "--- $($_.Name)"
        Select-String -Path $_.FullName -Pattern 'Parameters:|exit code|rror' | ForEach-Object { Write-Host $_.Line }
    }
    Get-ChildItem (Join-Path $env:ProgramData 'DPI Bypass\logs') -Filter *.log -ErrorAction SilentlyContinue |
        ForEach-Object { Get-Content $_.FullName -Tail 40 | Write-Host }
}
