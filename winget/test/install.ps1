param([string]$From)
. "$PSScriptRoot\common.ps1"
Get-WinGet
$m = Get-Manifests
$version = '1.1.0.346'
$r = Run winget "validate --manifest $m --disable-interactivity" 90; $r.text
Check 'winget validate' ($r.code -eq 0) $r.code
$before = Get-State; $before | Format-List | Out-String
if ($From) {
  $old = Join-Path $env:RUNNER_TEMP 'old.exe'
  Invoke-WebRequest "https://github.com/ATOMGAMERAGA/DPI-Bypass-Windows/releases/download/v$From/DpiBypass-Setup-$From.exe" -OutFile $old
  $null = Run $old '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' 150
  Start-Sleep 5
  Check "older version $From is on" ((Get-Entry).DisplayVersion -eq $From) (Get-Entry).DisplayVersion
}
$install = "install --manifest $m --silent --accept-package-agreements --accept-source-agreements --disable-interactivity"
if (-not $From) { 'plain, as a local manifest:'; $r = Run winget $install 60; $r.text; Get-Process DpiBypass-Setup*, *1.1.0.346* -ErrorAction SilentlyContinue | Stop-Process -Force; "ended: $($r.code)" }
# What Microsoft's own test script (winget-pkgs, Tools/SandboxTest.ps1) sets before it installs a local manifest.
$a = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Policies\Associations'
New-Item $a -Force | Out-Null; New-ItemProperty $a -Name ModRiskFileTypes -Value '.bat;.exe;.reg;.vbs;.chm;.msi;.js;.cmd' -Force | Out-Null
$clock = [Diagnostics.Stopwatch]::StartNew()
$r = Run winget $install 150; $r.text
Check 'winget install' ($r.code -eq 0) ("exit {0} in {1:n0} s" -f $r.code, $clock.Elapsed.TotalSeconds)
$e = Get-Entry
Check 'one entry in Apps' (@($e).Count -eq 1) ($e | ForEach-Object { "$($_.PSChildName) | $($_.DisplayName) | $($_.DisplayVersion) | $($_.Publisher)" })
Check 'version' ($e.DisplayVersion -eq $version) $e.DisplayVersion
Check 'product code' ($e.PSChildName -eq '{9F4C1C3E-7B21-4C0A-9E52-6A2D5B71C4A8}_is1')
Check 'publisher and name' ($e.Publisher -eq 'Atom (@atomvyn)' -and $e.DisplayName -eq 'DPI Bypass')
Start-Sleep 12
Check 'the app runs' ([bool](Get-Process DpiBypass -ErrorAction SilentlyContinue)) ((Get-Process DpiBypass -ErrorAction SilentlyContinue).Count)
Get-State | Format-List | Out-String
(Run winget 'list --accept-source-agreements --disable-interactivity' 90).text -split "`n" | Where-Object { $_ -match 'DPI' }
$r = Run winget "uninstall --manifest $m --silent --disable-interactivity" 180; $r.text
Check 'winget uninstall' ($r.code -eq 0) $r.code
for ($i = 0; $i -lt 30 -and (Get-Entry); $i++) { Start-Sleep 2 }
Start-Sleep 3
$after = Get-State; $after | Format-List | Out-String
Check 'no entry left' (-not (Get-Entry))
Check 'no process left' (-not (Get-Process DpiBypass* -ErrorAction SilentlyContinue))
foreach ($p in 'dns', 'hosts', 'tasks', 'driver', 'run') { Check "$p as before" ($before.$p -eq $after.$p) $after.$p }
'left on disk:'
foreach ($d in "$env:ProgramFiles\DPI Bypass", "$env:ProgramData\DPI Bypass", "$env:LOCALAPPDATA\DPI Bypass") { if (Test-Path $d) { Get-ChildItem $d -Recurse -File | ForEach-Object { "  $($_.FullName) $($_.Length)" } } }
"failed checks: $failed"; exit $failed
