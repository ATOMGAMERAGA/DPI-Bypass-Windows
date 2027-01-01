. "$PSScriptRoot\common.ps1"
$work = Join-Path $env:RUNNER_TEMP 'scan'; New-Item -ItemType Directory -Force $work | Out-Null
Get-MpPreference | ForEach-Object { $_.ExclusionPath } | Where-Object { $_ } | ForEach-Object { Remove-MpPreference -ExclusionPath $_ }
Set-MpPreference -PUAProtection Enabled
$cmd = "$env:ProgramFiles\Windows Defender\MpCmdRun.exe"
$latest = Get-ChildItem "$env:ProgramData\Microsoft\Windows Defender\Platform\*\MpCmdRun.exe" -ErrorAction SilentlyContinue | Select-Object -Last 1
if ($latest) { $cmd = $latest.FullName }
& $cmd -SignatureUpdate | Select-Object -Last 2
Get-MpComputerStatus | Select-Object AMProductVersion, AntivirusSignatureVersion, AntivirusSignatureLastUpdated, AntivirusEnabled | Format-List | Out-String
function Scan($path) { $o = & $cmd -Scan -ScanType 3 -File $path -DisableRemediation 2>&1 | Out-String; [pscustomobject]@{ code = $LASTEXITCODE; text = $o.Trim() } }
# A file every scanner has to find, so that a clean answer means something.
$probe = Join-Path $work 'probe.txt'; [IO.File]::WriteAllText($probe, ('X5O!P%@AP[4\PZX54(P^)7CC)7}$' + 'EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*'))
$r = Scan $probe; Check 'the scanner finds its test file' ($r.code -eq 2) $r.text
$setup = Join-Path $work 'setup.exe'
$y = Get-Content "$PSScriptRoot\..\Atom.DPIBypass.installer.yaml" -Raw
$url = [regex]::Match($y, 'InstallerUrl: (\S+)').Groups[1].Value; $hash = [regex]::Match($y, 'InstallerSha256: (\S+)').Groups[1].Value
Invoke-WebRequest $url -OutFile $setup
Check 'hash of the published file' ((Get-FileHash $setup).Hash -eq $hash) $hash
$r = Scan $setup; Check 'Defender, setup file' ($r.code -eq 0) $r.text
Start-Process $setup '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait
$r = Scan "$env:ProgramFiles\DPI Bypass"; Check 'Defender, installed files' ($r.code -eq 0) $r.text
"signature of the setup file: $((Get-AuthenticodeSignature $setup).Status)"
"signature of the driver: $((Get-AuthenticodeSignature "$env:ProgramFiles\DPI Bypass\WinDivert64.sys").Status)"
"failed checks: $failed"; exit $failed
