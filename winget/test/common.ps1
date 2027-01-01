$ErrorActionPreference = 'Stop'
$script:failed = 0
$script:clock0 = [Diagnostics.Stopwatch]::StartNew()
function Say($t) { Write-Host ("[{0,4:n0}s] {1}" -f $clock0.Elapsed.TotalSeconds, $t) }
# Waits for the program itself and never for what it starts: the app stays open after the setup ends.
function Run([string]$exe, [string]$arguments, [int]$seconds = 120) {
  $o = Join-Path $env:RUNNER_TEMP 'run.out'; $e = Join-Path $env:RUNNER_TEMP 'run.err'
  $p = Start-Process $exe $arguments -PassThru -NoNewWindow -RedirectStandardOutput $o -RedirectStandardError $e
  $null = $p.Handle
  $done = $p.WaitForExit($seconds * 1000)
  if (-not $done) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
  $t = foreach ($f in $o, $e) { try { $r = [IO.StreamReader]::new([IO.File]::Open($f, 'Open', 'Read', 'ReadWrite')); $r.ReadToEnd(); $r.Dispose() } catch { } }
  Say "$([IO.Path]::GetFileName($exe)) $($arguments.Substring(0, [Math]::Min(60, $arguments.Length))) -> $(if ($done) { $p.ExitCode } else { 'did not end in time' })"
  [pscustomobject]@{ code = $(if ($done) { $p.ExitCode } else { 'timeout' }); text = (($t -join "`n") -split "`r?`n" | Where-Object { $_ -match '[A-Za-z]{2}' -and $_ -notmatch '█|▒' }) -join "`n" }
}
function Check([string]$what, [bool]$ok, $seen = '') { if (-not $ok) { $script:failed++ }; "{0,-5} {1}  {2}" -f $(if ($ok) { 'ok' } else { 'FAIL' }), $what, $seen }
function Get-WinGet {
  # The runner's own copy may not know schema 1.28, so Microsoft's newest release is put over it.
  Say "winget on the runner: $((Run winget --version 30).text)"
  $work = Join-Path $env:RUNNER_TEMP 'winget-cli'; New-Item -ItemType Directory -Force $work | Out-Null
  $base = 'https://github.com/microsoft/winget-cli/releases/latest/download'
  Invoke-WebRequest "$base/Microsoft.DesktopAppInstaller_8wekyb3d8bbwe.msixbundle" -OutFile "$work\winget.msixbundle"
  Invoke-WebRequest "$base/DesktopAppInstaller_Dependencies.zip" -OutFile "$work\deps.zip"
  Expand-Archive "$work\deps.zip" "$work\deps" -Force
  Say 'downloaded'
  $sign = Get-AuthenticodeSignature "$work\winget.msixbundle"
  Check 'winget is signed by Microsoft' ($sign.Status -eq 'Valid' -and $sign.SignerCertificate.Subject -like '*O=Microsoft Corporation*')
  try { Add-AppxPackage "$work\winget.msixbundle" -DependencyPath (Get-ChildItem "$work\deps\x64" -File).FullName -ForceApplicationShutdown -ForceUpdateFromAnyVersion } catch { "could not update winget: $($_.Exception.Message.Trim().Split("`n")[0])" }
  $script:winget = 'winget'
  Say 'put on'
  for ($i = 0; $i -lt 8; $i++) { try { $v = Run winget --version 30; if ($v.text) { "winget used here: $($v.text)"; break } } catch { }; Start-Sleep 2 }
  (Run winget 'settings --enable LocalManifestFiles' 60).text
}
function Get-Manifests { $d = Join-Path $env:RUNNER_TEMP 'manifest'; New-Item -ItemType Directory -Force $d | Out-Null; Copy-Item "$PSScriptRoot\..\*.yaml" $d; $d }
function Get-Entry {
  Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
    Where-Object { $_.DisplayName -like '*DPI Bypass*' }
}
function Get-State {
  [pscustomobject]@{
    dns = (Get-DnsClientServerAddress -AddressFamily IPv4 | Sort-Object InterfaceIndex | ForEach-Object { "$($_.InterfaceIndex)=$($_.ServerAddresses -join ',')" }) -join ' '
    hosts = (Get-FileHash "$env:windir\System32\drivers\etc\hosts").Hash
    tasks = (Get-ScheduledTask | Where-Object TaskName -like '*DpiBypass*' | ForEach-Object TaskName) -join ','
    driver = (Get-CimInstance Win32_SystemDriver -Filter "Name='WinDivert'" | ForEach-Object State) -join ''
    run = ((Get-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -ErrorAction SilentlyContinue).Property | Where-Object { $_ -like '*Dpi*' }) -join ','
  }
}
