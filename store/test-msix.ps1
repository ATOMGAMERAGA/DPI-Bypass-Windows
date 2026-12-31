<#
.SYNOPSIS
    Installs the Store package on this machine and looks at what Windows did with it.

.DESCRIPTION
    For a throwaway build machine only: it trusts a certificate made on the spot, loads the
    network driver and removes the package while the app is running. The Store signs the
    real package itself.
#>
param(
    [Parameter(Mandatory)] [string] $Package,
    [Parameter(Mandatory)] [ValidateSet('driver', 'app', 'removed')] [string] $Part,
    [string] $Shots
)

$ErrorActionPreference = 'Stop'
if (-not $env:CI) { throw 'This is for the build machine: it changes trust, drivers and DNS.' }
$name = 'Atom.DPIBypass.Trial'
$script:failed = [Collections.Generic.List[string]]::new()

function Check([string] $What, [scriptblock] $Is, [int] $Within = 1, [scriptblock] $Tell) {
    $clock = [Diagnostics.Stopwatch]::StartNew(); $good = $false; $why = ''
    do {
        try { $good = [bool](& $Is); $why = '' } catch { $why = $_.Exception.Message }
        if ($good) { break }
        Start-Sleep -Milliseconds 500
    } while ($clock.Elapsed.TotalSeconds -lt $Within)
    if ($Tell) { try { $why += " [$(& $Tell)]" } catch { $why += " [$($_.Exception.Message)]" } }
    Write-Host ('{0} {1} ({2:0.0} s) {3}' -f ($good ? 'ok  ' : 'FAIL'), $What, $clock.Elapsed.TotalSeconds, $why)
    if (-not $good) { $script:failed.Add($What) }
}
function Run([string] $File, [string] $With, [int] $Seconds = 30) {
    $process = Start-Process $File $With -PassThru -WindowStyle Hidden
    if (-not $process.WaitForExit($Seconds * 1000)) { $process.Kill(); return 'did not finish' }
    $process.ExitCode
}
function Driver { Get-CimInstance Win32_SystemDriver -Filter "Name='WinDivert'" }
function Servers { (Get-DnsClientServerAddress -AddressFamily IPv4 | Where-Object ServerAddresses | ForEach-Object { "$($_.InterfaceAlias)=$($_.ServerAddresses -join ',')" }) -join ' ' }
function Tasks { @(Get-ScheduledTask -TaskName 'DpiBypass*' -ErrorAction Ignore | ForEach-Object TaskName) }
function Logs {
    foreach ($folder in "$env:ProgramData\DPI Bypass\logs", "$env:LOCALAPPDATA\DPI Bypass\logs", "$env:LOCALAPPDATA\Packages\$($app.PackageFamilyName)\LocalCache\Local\DPI Bypass\logs") {
        Get-ChildItem $folder -File -ErrorAction Ignore | ForEach-Object { Write-Host "--- $($_.FullName)"; Get-Content $_.FullName -Tail 70 | Write-Host }
    }
}
function Shot([string] $Name) {
    if (-not $Shots) { return }
    Add-Type -AssemblyName System.Drawing, System.Windows.Forms
    New-Item -ItemType Directory -Force $Shots | Out-Null
    $area = [Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bitmap = New-Object Drawing.Bitmap $area.Width, $area.Height
    $canvas = [Drawing.Graphics]::FromImage($bitmap); $canvas.CopyFromScreen(0, 0, 0, 0, $bitmap.Size); $canvas.Dispose()
    $bitmap.Save((Join-Path (Resolve-Path $Shots) "$Name.png")); $bitmap.Dispose()
}

# --- install --------------------------------------------------------------------------
$temp = $env:RUNNER_TEMP
$signtool = (Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\signtool.exe" | Sort-Object { [version]$_.Directory.Parent.Name } | Select-Object -Last 1).FullName
$certificate = New-SelfSignedCertificate -Type Custom -Subject 'CN=DPI Bypass store trial' -KeyUsage DigitalSignature -CertStoreLocation Cert:\CurrentUser\My -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
Export-Certificate -Cert $certificate -FilePath "$temp\trial.cer" | Out-Null
certutil.exe -f -addstore Root "$temp\trial.cer" | Out-Null
if ($LASTEXITCODE) { throw 'The trial certificate was not trusted.' }
$signed = "$temp\trial.msix"
Copy-Item $Package $signed
& $signtool sign /fd SHA256 /sha1 $certificate.Thumbprint $signed | Select-Object -Last 2
powershell.exe -NoProfile -Command "Add-AppxPackage '$signed'"
$app = Get-AppxPackage -Name $name
if (-not $app) { throw 'The package did not install.' }
Write-Host "installed $($app.PackageFullName) in $($app.InstallLocation), UAC $((Get-ItemProperty HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System).EnableLUA), Windows $([Environment]::OSVersion.Version)"
$before = Servers
$hosts = (Get-FileHash "$env:SystemRoot\System32\drivers\etc\hosts").Hash
Write-Host "servers before: $before"

switch ($Part) {
    'driver' {
        # Windows PowerShell started with the package's identity, holding the package's own driver.
        $told = "$temp\inside.txt"; $inside = "$temp\inside.ps1"
        @"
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
`$code = [D]::GetCurrentPackageFullName([ref] `$n, `$s)
"identity=`$code `$s" | Add-Content '$told'
"library=`$([D]::LoadLibraryW('$($app.InstallLocation)\WinDivert.dll'))" | Add-Content '$told'
`$h = [D]::WinDivertOpen('outbound and tcp.DstPort == 443', 0, 0, 1)
"open=`$h error=`$([Runtime.InteropServices.Marshal]::GetLastWin32Error())" | Add-Content '$told'
if (`$h -ne -1) {
  Start-Process curl.exe '-s https://example.com -o nul' -WindowStyle Hidden
  `$p = New-Object byte[] 2000; `$a = New-Object byte[] 80; `$r = 0
  `$ok = [D]::WinDivertRecv(`$h, `$p, 2000, [ref] `$r, `$a)
  "received=`$ok `$r" | Add-Content '$told'
  Start-Sleep 5
  "closed=`$([D]::WinDivertClose(`$h))" | Add-Content '$told'
}
"end" | Add-Content '$told'
"@ | Set-Content $inside -Encoding utf8
        powershell.exe -NoProfile -Command "Invoke-CommandInDesktopPackage -PackageFamilyName '$($app.PackageFamilyName)' -AppId DpiBypass -Command powershell.exe -Args '-NoProfile -ExecutionPolicy Bypass -File $inside' -PreventBreakaway"
        Check 'The driver opens from inside the package' { (Get-Content $told -Raw) -match 'open=(?!-1)\d+ error' } 30 -Tell { (Get-Content $told) -join ' | ' }
        Check 'Windows loaded it from the package folder' { (Driver).PathName -match 'WindowsApps' } 3 -Tell { "$((Driver).PathName) $((Driver).State)" }
        Check 'A real packet came through it' { (Get-Content $told -Raw) -match 'received=True [1-9]' } 15 -Tell { (Get-Content $told) -join ' | ' }
        Check 'Closed, nothing of the driver is left' { (Get-Content $told -Raw) -match 'end' -and -not (Driver) } 20 -Tell { "$((Driver).State)" }
        Write-Host '== code integrity about the driver'
        Get-WinEvent -LogName 'Microsoft-Windows-CodeIntegrity/Operational' -MaxEvents 200 -ErrorAction Ignore | Where-Object Message -match 'WinDivert' | Format-List TimeCreated, Id, Message | Out-String | Write-Host
        (CiTool.exe -lp -json | ConvertFrom-Json).Policies | Where-Object FriendlyName -match 'Driver|Cross' | ForEach-Object { Write-Host "$($_.PolicyID) $($_.FriendlyName) enforced=$($_.IsEnforced) on disk=$($_.IsOnDisk)" }
    }
    default {
        $exe = Join-Path $app.InstallLocation 'DpiBypass.exe'
        Start-Process explorer.exe "shell:AppsFolder\$($app.PackageFamilyName)!DpiBypass"
        Check 'The window opens' { Get-Process DpiBypass -ErrorAction Ignore | Where-Object MainWindowTitle -eq 'DPI Bypass' } 40 -Tell { (Get-Process DpiBypass* | ForEach-Object { "$($_.Id) $($_.MainWindowTitle)" }) -join ', ' }
        Start-Sleep 8; Shot 'opened'
        Write-Host "enable: $(Run $exe 'enable' 40)"
        Check 'Protection opens the driver' { (Driver).State -eq 'Running' } 60 -Tell { "$((Driver).PathName) $((Driver).State)" }
        Start-Sleep 8; Shot 'protected'
        Write-Host "servers while it runs: $(Servers)"
        Write-Host "tasks while it runs: $(Tasks)"
        if ($Part -eq 'app') { Check 'Names still resolve' { Clear-DnsClientCache; Resolve-DnsName discord.com -Type A -ErrorAction Stop } 10 }
        if ($Part -eq 'removed') {
            powershell.exe -NoProfile -Command "Remove-AppxPackage '$($app.PackageFullName)'"
            Check 'The package is gone' { -not (Get-AppxPackage -Name $name) } 20
            Check 'The app is gone' { -not (Get-Process DpiBypass* -ErrorAction Ignore) } 10
            Check 'The driver is gone' { -not (Driver) } 20 -Tell { "$((Driver).PathName) $((Driver).State)" }
            Check 'The name servers are what they were' { (Servers) -eq $before } 10 -Tell { Servers }
            Check 'Names still resolve' { Clear-DnsClientCache; Resolve-DnsName example.com -Type A -ErrorAction Stop } 10
            Check 'No task is left' { -not (Tasks) } 1 -Tell { Tasks }
            Check 'The hosts file is what it was' { (Get-FileHash "$env:SystemRoot\System32\drivers\etc\hosts").Hash -eq $hosts }
        }
        Logs
    }
}
if ($script:failed.Count) { Write-Host "== $($script:failed.Count) failed"; exit 1 }
Write-Host '== all good'
exit 0
