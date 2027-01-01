$ErrorActionPreference = 'Stop'
$script:failed = 0
function Check([string]$what, [bool]$ok, $seen = '') { if (-not $ok) { $script:failed++ }; "{0,-5} {1}  {2}" -f $(if ($ok) { 'ok' } else { 'FAIL' }), $what, $seen }
function Get-WinGet {
  # The runner's own copy may not know schema 1.28.
  Set-PSRepository PSGallery -InstallationPolicy Trusted
  Install-Module Microsoft.WinGet.Client -Scope AllUsers -Force -Repository PSGallery | Out-Null
  Import-Module Microsoft.WinGet.Client
  Repair-WinGetPackageManager -Latest -Force -AllUsers | Out-Null
  $exe = Get-ChildItem "$env:ProgramFiles\WindowsApps" -Filter winget.exe -Recurse -ErrorAction SilentlyContinue | Sort-Object { $_.VersionInfo.FileVersion } | Select-Object -Last 1
  $script:winget = if (Get-Command winget -ErrorAction SilentlyContinue) { 'winget' } else { $exe.FullName }
  & $script:winget --version
  & $script:winget settings --enable LocalManifestFiles | Out-Null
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
