param([string]$From)
. "$PSScriptRoot\common.ps1"
Get-WinGet
$m = Get-Manifests
$version = '1.1.0.346'
$out = & $winget validate --manifest $m --disable-interactivity 2>&1 | Out-String; $out
Check 'winget validate' ($LASTEXITCODE -eq 0) $LASTEXITCODE
$before = Get-State; $before | Format-List | Out-String
if ($From) {
  $old = Join-Path $env:RUNNER_TEMP 'old.exe'
  Invoke-WebRequest "https://github.com/ATOMGAMERAGA/DPI-Bypass-Windows/releases/download/v$From/DpiBypass-Setup-$From.exe" -OutFile $old
  Start-Process $old '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait
  Check "older version $From is on" ((Get-Entry).DisplayVersion -eq $From) (Get-Entry).DisplayVersion
}
$clock = [Diagnostics.Stopwatch]::StartNew()
& $winget install --manifest $m --silent --accept-package-agreements --accept-source-agreements --disable-interactivity --verbose-logs 2>&1 | Where-Object { $_ -match '[a-zA-Z]{3}' } | Select-Object -Last 15
$code = $LASTEXITCODE
Check 'winget install' ($code -eq 0) ("exit {0} in {1:n0} s" -f $code, $clock.Elapsed.TotalSeconds)
$e = Get-Entry
Check 'one entry in Apps' (@($e).Count -eq 1) ($e | ForEach-Object { "$($_.PSChildName) | $($_.DisplayName) | $($_.DisplayVersion) | $($_.Publisher)" })
Check 'version' ($e.DisplayVersion -eq $version) $e.DisplayVersion
Check 'product code' ($e.PSChildName -eq '{9F4C1C3E-7B21-4C0A-9E52-6A2D5B71C4A8}_is1')
Check 'publisher and name' ($e.Publisher -eq 'Atom (@atomvyn)' -and $e.DisplayName -eq 'DPI Bypass')
Start-Sleep 12
Check 'the app runs' ([bool](Get-Process DpiBypass -ErrorAction SilentlyContinue)) ((Get-Process DpiBypass -ErrorAction SilentlyContinue).Count)
Get-State | Format-List | Out-String
& $winget list --name 'DPI Bypass' --accept-source-agreements --disable-interactivity 2>&1 | Where-Object { $_ -match 'DPI|Name' }
& $winget uninstall --manifest $m --silent --disable-interactivity 2>&1 | Where-Object { $_ -match '[a-zA-Z]{3}' } | Select-Object -Last 6
Check 'winget uninstall' ($LASTEXITCODE -eq 0) $LASTEXITCODE
for ($i = 0; $i -lt 30 -and (Get-Entry); $i++) { Start-Sleep 2 }
Start-Sleep 3
$after = Get-State; $after | Format-List | Out-String
Check 'no entry left' (-not (Get-Entry))
Check 'no process left' (-not (Get-Process DpiBypass* -ErrorAction SilentlyContinue))
foreach ($p in 'dns', 'hosts', 'tasks', 'driver', 'run') { Check "$p as before" ($before.$p -eq $after.$p) $after.$p }
'left on disk:'
foreach ($d in "$env:ProgramFiles\DPI Bypass", "$env:ProgramData\DPI Bypass", "$env:LOCALAPPDATA\DPI Bypass") { if (Test-Path $d) { Get-ChildItem $d -Recurse -File | ForEach-Object { "  $($_.FullName) $($_.Length)" } } }
"failed checks: $failed"; exit $failed
