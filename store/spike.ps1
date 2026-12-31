param([string] $Package)
$ErrorActionPreference = 'Continue'
$signtool = (Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\signtool.exe" | Sort-Object { [version]$_.Directory.Parent.Name } | Select-Object -Last 1).FullName
$cert = New-SelfSignedCertificate -Type Custom -Subject 'CN=DPI Bypass store trial' -KeyUsage DigitalSignature -CertStoreLocation Cert:\CurrentUser\My -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
Export-Certificate -Cert $cert -FilePath "$env:RUNNER_TEMP\trial.cer" | Out-Null
foreach ($store in 'TrustedPeople', 'Root') { certutil.exe -f -addstore $store "$env:RUNNER_TEMP\trial.cer" | Select-Object -Last 2 }
Set-ItemProperty HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock AllowAllTrustedApps 1 -ErrorAction Continue
$signed = "$env:RUNNER_TEMP\trial.msix"; Copy-Item $Package $signed
& $signtool sign /fd SHA256 /sha1 $cert.Thumbprint $signed
Write-Host "== UAC: $((Get-ItemProperty HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System).EnableLUA)  OS: $([Environment]::OSVersion.Version)"
Write-Host '== install'
Get-AuthenticodeSignature $signed | Format-List Status, StatusMessage
powershell.exe -NoProfile -Command "Add-AppxPackage '$signed'"
$app = Get-AppxPackage -Name 'Atom.DPIBypass.Trial'
if (-not $app) {
    Get-WinEvent -LogName 'Microsoft-Windows-AppXDeploymentServer/Operational', 'Microsoft-Windows-AppxPackaging/Operational' -MaxEvents 25 -ErrorAction Ignore | Format-List TimeCreated, Id, Message
    throw 'not installed'
}
$app | Format-List Name, PackageFamilyName, InstallLocation, SignatureKind, Status, Version
Write-Host '== tasks and services before'
Get-ScheduledTask -TaskName 'DpiBypass*' -ErrorAction Ignore | Format-Table TaskName, State
Get-CimInstance Win32_SystemDriver -Filter "Name='WinDivert'" | Format-List Name, PathName, State

Write-Host '== the driver, opened from inside the package'
$inside = "$env:RUNNER_TEMP\inside.ps1"; $told = "$env:RUNNER_TEMP\inside.txt"
@"
`$ErrorActionPreference = 'Continue'
Start-Transcript '$told' | Out-Null
Add-Type @'
using System; using System.Text; using System.Runtime.InteropServices;
public static class D {
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] public static extern int GetCurrentPackageFullName(ref int n, StringBuilder s);
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern IntPtr LoadLibraryW(string p);
  [DllImport("WinDivert.dll", SetLastError=true)] public static extern IntPtr WinDivertOpen(string f, int layer, short pri, ulong flags);
  [DllImport("WinDivert.dll", SetLastError=true)] public static extern bool WinDivertClose(IntPtr h);
  [DllImport("WinDivert.dll", SetLastError=true)] public static extern bool WinDivertRecv(IntPtr h, byte[] p, uint l, out uint r, byte[] a);
}
'@
`$n = 1000; `$s = New-Object Text.StringBuilder 1000
"identity: `$([D]::GetCurrentPackageFullName([ref] `$n, `$s)) `$s"
"admin: `$(([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole('Administrators'))"
`$lib = [D]::LoadLibraryW('$($app.InstallLocation)\WinDivert.dll'); "library: `$lib `$([Runtime.InteropServices.Marshal]::GetLastWin32Error())"
`$h = [D]::WinDivertOpen('outbound and tcp.DstPort == 443', 0, 0, 1); "open: `$h error `$([Runtime.InteropServices.Marshal]::GetLastWin32Error())"
if (`$h -ne -1) {
  Get-CimInstance Win32_SystemDriver -Filter "Name='WinDivert'" | Format-List Name, PathName, State, StartMode | Out-String
  Start-Process curl.exe '-s https://example.com -o nul' -WindowStyle Hidden
  `$p = New-Object byte[] 2000; `$a = New-Object byte[] 80; `$r = 0
  "received: `$([D]::WinDivertRecv(`$h, `$p, 2000, [ref] `$r, `$a)) `$r bytes"
  "close: `$([D]::WinDivertClose(`$h))"
}
Stop-Transcript | Out-Null
"@ | Set-Content $inside -Encoding utf8
Invoke-CommandInDesktopPackage -PackageFamilyName $app.PackageFamilyName -AppId DpiBypass -Command powershell.exe -Args "-NoProfile -ExecutionPolicy Bypass -File $inside" -PreventBreakaway
Start-Sleep 40
Get-Content $told
Write-Host '== code integrity'
Get-WinEvent -LogName 'Microsoft-Windows-CodeIntegrity/Operational' -MaxEvents 30 -ErrorAction Ignore | Where-Object { $_.Message -match 'WinDivert' } | Format-List TimeCreated, Id, Message
CiTool.exe -lp -json 2>$null | ConvertFrom-Json | Select-Object -ExpandProperty Policies | Where-Object { $_.FriendlyName -match 'Driver' -or $_.PolicyID -match '784c4414|8f9cb695' } | Format-Table PolicyID, FriendlyName, IsEnforced, IsOnDisk

Write-Host '== the app itself'
Start-Process "shell:AppsFolder\$($app.PackageFamilyName)!DpiBypass"
Start-Sleep 25
Get-Process DpiBypass* | Format-Table Id, Name, Path, MainWindowTitle
Write-Host '== tasks after the first start'
Get-ScheduledTask -TaskName 'DpiBypass*' -ErrorAction Ignore | ForEach-Object { "$($_.TaskName) $($_.State) $($_.Actions.Execute)" }
Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' | Format-List DPI*
Get-ChildItem "$env:ProgramData\DPI Bypass", "$env:LOCALAPPDATA\DPI Bypass", "$env:LOCALAPPDATA\Packages\$($app.PackageFamilyName)" -Recurse -File -ErrorAction Ignore | Select-Object -ExpandProperty FullName -First 30
Get-ChildItem "$env:ProgramData\DPI Bypass\logs", "$env:LOCALAPPDATA\DPI Bypass\logs", "$env:LOCALAPPDATA\Packages\$($app.PackageFamilyName)\LocalCache\Local\DPI Bypass\logs" -File -ErrorAction Ignore | ForEach-Object { "--- $($_.FullName)"; Get-Content $_.FullName -Tail 60 }
Write-Host '== protection on'
$exe = Join-Path $app.InstallLocation 'DpiBypass.exe'
& $exe enable 2>&1 | Out-String
Start-Sleep 30
& $exe status 2>&1 | Out-String
Get-CimInstance Win32_SystemDriver -Filter "Name='WinDivert'" | Format-List Name, PathName, State
Get-DnsClientServerAddress -AddressFamily IPv4 | Format-Table InterfaceAlias, ServerAddresses
Write-Host '== removed while it runs'
Remove-AppxPackage $app.PackageFullName
Start-Sleep 10
Get-Process DpiBypass* | Format-Table Id, Name
Get-AppxPackage -Name 'Atom.DPIBypass.Trial' | Format-List Name
Get-CimInstance Win32_SystemDriver -Filter "Name='WinDivert'" | Format-List Name, PathName, State
Get-DnsClientServerAddress -AddressFamily IPv4 | Format-Table InterfaceAlias, ServerAddresses
Get-ScheduledTask -TaskName 'DpiBypass*' -ErrorAction Ignore | ForEach-Object { "$($_.TaskName) $($_.State) $($_.Actions.Execute)" }
Test-Path $app.InstallLocation
exit 0
