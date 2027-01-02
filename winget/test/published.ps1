. "$PSScriptRoot\common.ps1"
Get-WinGet
(Run winget 'source update --name winget --disable-interactivity' 120).text
$r = Run winget 'show --id Atom.DPIBypass --exact --source winget --accept-source-agreements --disable-interactivity' 90; $r.text
Check 'listed in the public source' ($r.code -eq 0) $r.code
if ($r.code -ne 0) { "failed checks: $failed"; exit $failed }
$before = Get-State
$r = Run winget 'install --id Atom.DPIBypass --exact --source winget --silent --accept-package-agreements --accept-source-agreements --disable-interactivity' 200; $r.text
Check 'winget install, as a user types it' ($r.code -eq 0) $r.code
Check 'version' ((Get-Entry).DisplayVersion -eq '1.1.0.346') (Get-Entry).DisplayVersion
Start-Sleep 12
Check 'the app runs' ([bool](Get-Process DpiBypass -ErrorAction SilentlyContinue))
$r = Run winget 'uninstall --id Atom.DPIBypass --exact --silent --disable-interactivity' 180; $r.text
Check 'winget uninstall' ($r.code -eq 0) $r.code
for ($i = 0; $i -lt 30 -and (Get-Entry); $i++) { Start-Sleep 2 }
Start-Sleep 3
$after = Get-State
foreach ($p in 'dns', 'hosts', 'tasks', 'driver', 'run') { Check "$p as before" ($before.$p -eq $after.$p) $after.$p }
"failed checks: $failed"; exit $failed
