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
    [Parameter(Mandatory)] [ValidateSet('driver', 'app', 'removed', 'ordinary', 'pictures')] [string] $Part,
    [string] $Shots
)

$ErrorActionPreference = 'Stop'
if (-not $env:CI) { throw 'This is for the build machine: it changes trust, drivers and DNS.' }
$identity = Get-Content "$PSScriptRoot\identity.json" -Raw -Encoding utf8 | ConvertFrom-Json
$name = $identity.IdentityName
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
# The TTL that pings really leave the network card with, read from Windows' own packet monitor.
function Ttl {
    $file = "$temp\ttl.etl"; $packets = "$temp\ttl.pcapng"; Remove-Item $file, $packets -ErrorAction Ignore
    pktmon.exe filter remove | Out-Null
    pktmon.exe filter add Ping -i 1.1.1.1 -t ICMP | Out-Null
    pktmon.exe start --capture --comp nics --pkt-size 128 --file-name $file | Out-Null
    ping.exe -4 -n 2 -w 300 1.1.1.1 | Out-Null
    pktmon.exe stop | Out-Null
    pktmon.exe etl2pcap $file --out $packets | Out-Null
    $bytes = [IO.File]::ReadAllBytes($packets); $seen = @{}
    for ($at = 0; $at -lt $bytes.Length - 20; $at++) {
        if ($bytes[$at] -eq 0x45 -and $bytes[$at + 9] -eq 1 -and $bytes[$at + 16] -eq 1 -and $bytes[$at + 17] -eq 1 -and $bytes[$at + 18] -eq 1 -and $bytes[$at + 19] -eq 1) { $seen[[int] $bytes[$at + 8]] = $true }
    }
    if (-not $seen.Count) { throw 'The packet monitor saw no ping.' }
    @($seen.Keys | Sort-Object) -join ','
}
function HopLimits { (Get-NetIPInterface -ConnectionState Connected | Sort-Object InterfaceAlias, AddressFamily | ForEach-Object { "$($_.InterfaceAlias)/$($_.AddressFamily)=$($_.CurrentHopLimit)" }) -join ' ' }
function Marks { @('WinDivert', 'EventLog\System\WinDivert' | Where-Object { Test-Path "HKLM:\SYSTEM\CurrentControlSet\Services\$_" }) }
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
$certificate = New-SelfSignedCertificate -Type Custom -Subject $identity.Publisher -KeyUsage DigitalSignature -CertStoreLocation Cert:\CurrentUser\My -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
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
Check 'Windows gives it the family name of Partner Center' { $app.PackageFamilyName -ceq $identity.PackageFamilyName } 1 -Tell { $app.PackageFamilyName }
$before = Servers
$folder = $app.InstallLocation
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
        Write-Host "left by the library itself: $((Driver).State) $(Marks)"
        Write-Host '== code integrity about the driver'
        Get-WinEvent -LogName 'Microsoft-Windows-CodeIntegrity/Operational' -MaxEvents 200 -ErrorAction Ignore | Where-Object Message -match 'WinDivert' | Format-List TimeCreated, Id, Message | Out-String | Write-Host
        (CiTool.exe -lp -json | ConvertFrom-Json).Policies | Where-Object FriendlyName -match 'Driver|Cross' | ForEach-Object { Write-Host "$($_.PolicyID) $($_.FriendlyName) enforced=$($_.IsEnforced) on disk=$($_.IsOnDisk)" }
    }
    'ordinary' {
        # What a customer has: an account that is an administrator but runs without its rights,
        # and Windows raising them when the app asks. Here Windows says yes by itself.
        $place = 'C:\trial'; New-Item -ItemType Directory $place | Out-Null
        Copy-Item $signed "$place\trial.msix"; icacls.exe $place /grant '*S-1-1-0:(OI)(CI)F' | Out-Null
        $policy = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
        Set-ItemProperty $policy ConsentPromptBehaviorAdmin 0
        Set-ItemProperty $policy PromptOnSecureDesktop 0
        $secret = ConvertTo-SecureString "$([guid]::NewGuid())aA1!" -AsPlainText -Force
        New-LocalUser customer -Password $secret | Out-Null
        Add-LocalGroupMember Administrators customer
        @"
Start-Transcript '$place\told.txt' | Out-Null
whoami; whoami /groups | findstr Mandatory
Add-AppxPackage '$place\trial.msix'
`$app = Get-AppxPackage $name
"installed for customer: `$(`$app.PackageFullName)"
Start-Process explorer.exe "shell:AppsFolder\`$(`$app.PackageFamilyName)!DpiBypass"
Start-Sleep 8
if (-not (Get-Process DpiBypass -ErrorAction Ignore)) {
    'started another way'
    Invoke-CommandInDesktopPackage -PackageFamilyName `$app.PackageFamilyName -AppId DpiBypass -Command "`$(`$app.InstallLocation)\DpiBypass.exe" -PreventBreakaway
    Start-Sleep 8
}
Invoke-CommandInDesktopPackage -PackageFamilyName `$app.PackageFamilyName -AppId DpiBypass -Command "`$(`$app.InstallLocation)\DpiBypass.exe" -Args 'enable' -PreventBreakaway
Start-Sleep 25
"end"
Stop-Transcript | Out-Null
"@ | Set-Content "$place\customer.ps1" -Encoding utf8
        Start-Process powershell.exe "-NoProfile -ExecutionPolicy Bypass -File $place\customer.ps1" -Credential (New-Object PSCredential customer, $secret) -LoadUserProfile -WorkingDirectory $place -WindowStyle Hidden
        Check 'The window opens without rights' { Get-Process DpiBypass -IncludeUserName -ErrorAction Ignore | Where-Object UserName -like '*\customer' } 60 -Tell { (Get-Process DpiBypass* -IncludeUserName | ForEach-Object { "$($_.Id) $($_.UserName) $($_.MainWindowTitle)" }) -join ', ' }
        Check 'Raised by Windows, it opens the driver' { (Driver).State -eq 'Running' } 60 -Tell { "$((Driver).PathName) $((Driver).State)" }
        Check 'Lookups are answered by the app' { Resolve-DnsName discord.com -Type A -Server 192.0.2.53 -DnsOnly -QuickTimeout -ErrorAction Stop } 20
        Shot 'ordinary'
        Get-CimInstance Win32_Process -Filter "Name like 'DpiBypass%'" | ForEach-Object { Write-Host "$($_.ProcessId) from $($_.ParentProcessId): $($_.CommandLine)" }
        Get-Process DpiBypass -ErrorAction Ignore | Where-Object MainWindowTitle -eq 'DPI Bypass' | Stop-Process -Force
        Check 'Closed, the driver is unloaded' { -not (Driver) } 20 -Tell { (Driver).State }
        Get-Content "$place\told.txt" -ErrorAction Ignore | Write-Host
        Get-ChildItem "$env:ProgramData\DPI Bypass\logs", 'C:\Users\customer\AppData\Local\DPI Bypass\logs', "C:\Users\customer\AppData\Local\Packages\$($app.PackageFamilyName)\LocalCache\Local\DPI Bypass\logs" -File -ErrorAction Ignore | ForEach-Object { Write-Host "--- $($_.FullName)"; Get-Content $_.FullName -Tail 60 | Write-Host }
    }
    'pictures' {
        # The Store wants at least 1366x768; the build machine starts smaller.
        Set-DisplayResolution -Width 1920 -Height 1080 -Force -ErrorAction Continue | Out-Null
        $exe = Join-Path $app.InstallLocation 'DpiBypass.exe'
        New-Item -ItemType Directory -Force "$env:ProgramData\DPI Bypass" | Out-Null
        # Past the welcome tour, which covers the pages.
        '{ "WelcomeCompleted": true, "ShowWelcomeOnStartup": false }' | Set-Content "$env:ProgramData\DPI Bypass\settings.json"
        Start-Process explorer.exe "shell:AppsFolder\$($app.PackageFamilyName)!DpiBypass"
        Check 'The window opens' { Get-Process DpiBypass -ErrorAction Ignore | Where-Object MainWindowTitle -eq 'DPI Bypass' } 40
        Start-Sleep 5
        Run $exe 'enable' 40 | Out-Null
        Start-Sleep 12
        powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot\pictures.ps1" -Out $Shots
        Check 'Four pictures were taken' { @(Get-ChildItem $Shots -Filter '?-*.png').Count -eq 4 } 1 -Tell { (Get-ChildItem $Shots).Name -join ', ' }
    }
    default {
        $exe = Join-Path $app.InstallLocation 'DpiBypass.exe'
        Start-Process explorer.exe "shell:AppsFolder\$($app.PackageFamilyName)!DpiBypass"
        Check 'The window opens' { Get-Process DpiBypass -ErrorAction Ignore | Where-Object MainWindowTitle -eq 'DPI Bypass' } 40 -Tell { (Get-Process DpiBypass* | ForEach-Object { "$($_.Id) $($_.MainWindowTitle)" }) -join ', ' }
        Start-Sleep 5; Shot 'opened'
        Write-Host "enable: $(Run $exe 'enable' 40)"
        Check 'Protection opens the driver' { (Driver).State -eq 'Running' } 60 -Tell { "$((Driver).PathName) $((Driver).State)" }
        # Nobody lives at this address, so only the app can answer for it.
        Check 'Lookups are answered by the app' { Resolve-DnsName discord.com -Type A -Server 192.0.2.53 -DnsOnly -QuickTimeout -ErrorAction Stop } 40 -Tell { (Resolve-DnsName discord.com -Type A -Server 192.0.2.53 -DnsOnly -QuickTimeout).IPAddress -join ',' }
        Check 'Names still resolve' { Clear-DnsClientCache; Resolve-DnsName example.com -Type A -ErrorAction Stop } 10
        Check 'A site still opens' { (curl.exe -s -o nul -m 10 -w '%{http_code}' https://discord.com) -match '^[23]' } 20
        Check 'No name server was changed' { (Servers) -eq $before } 1 -Tell { Servers }
        Check 'No task was registered' { -not (Tasks) } 1 -Tell { Tasks }
        Check 'The hosts file was not touched' { (Get-FileHash "$env:SystemRoot\System32\drivers\etc\hosts").Hash -eq $hosts }
        $plain = Ttl; $limits = HopLimits
        Write-Host "pings leave with TTL $plain, adapters: $limits"
        Write-Host "vodafone on: $(Run $exe 'vodafone on' 40)"
        Check 'The Vodafone mode sends with TTL 65' { (Ttl) -eq '65' } 30 -Tell { Ttl }
        Check 'No adapter setting was changed for it' { (HopLimits) -eq $limits } 1 -Tell { HopLimits }
        Check 'Names resolve in the Vodafone mode' { Clear-DnsClientCache; Resolve-DnsName example.com -Type A -ErrorAction Stop } 10
        Check 'A site opens in the Vodafone mode' { (curl.exe -s -o nul -m 10 -w '%{http_code}' https://discord.com) -match '^[23]' } 20
        Start-Sleep 3; Shot 'protected'
        if ($Part -eq 'app') {
            Write-Host "vodafone off: $(Run $exe 'vodafone off' 40)"
            Check 'Switched off, the TTL is the usual one' { (Ttl) -eq $plain } 20 -Tell { Ttl }
        }
        if ($Part -eq 'app') {
            # The window's process, ended the hard way: the elevated one has to clean up alone.
            Get-Process DpiBypass | Where-Object MainWindowTitle -eq 'DPI Bypass' | Stop-Process -Force
            Check 'Closed, no process is left' { -not (Get-Process DpiBypass* -ErrorAction Ignore) } 30 -Tell { (Get-Process DpiBypass*).Id }
            Check 'Closed, the driver is unloaded' { -not (Driver) } 20 -Tell { (Driver).State }
            Check 'Closed, the registry is as it was' { -not (Marks) } 5 -Tell { Marks }
            Check 'Closed, names still resolve' { Clear-DnsClientCache; Resolve-DnsName example.com -Type A -ErrorAction Stop } 10
            Logs
        }
        $remove = Start-Process powershell.exe "-NoProfile -Command Remove-AppxPackage '$($app.PackageFullName)'" -PassThru -WindowStyle Hidden
        Check 'Removing it finishes' { $remove.HasExited } 90 -Tell { Get-Process | Where-Object MainWindowTitle | ForEach-Object { "$($_.Name): $($_.MainWindowTitle)" } }
        Check 'The package is gone' { -not (Get-AppxPackage -Name $name) } 10
        Check 'The app is gone' { -not (Get-Process DpiBypass* -ErrorAction Ignore) } 10 -Tell { (Get-Process DpiBypass*).Id }
        # Taken away while it ran, the driver file stays loaded until Windows restarts.
        if ($Part -eq 'app') { Check 'The driver is gone' { -not (Driver) } 5 }
        Write-Host "driver after removal: $((Driver).PathName) $((Driver).State); registry: $(Marks)"
        Write-Host "folder after removal: $(Test-Path $folder) $((Get-ChildItem $folder -Recurse -File -ErrorAction Ignore).Name -join ', ')"
        Check 'The name servers are what they were' { (Servers) -eq $before } 10 -Tell { Servers }
        Check 'Names still resolve after it' { Clear-DnsClientCache; Resolve-DnsName example.com -Type A -ErrorAction Stop } 10
        Check 'Packets leave with the usual TTL' { (Ttl) -eq $plain } 10 -Tell { Ttl }
        Check 'The adapters are what they were' { (HopLimits) -eq $limits } 1 -Tell { HopLimits }
        Check 'No task is left' { -not (Tasks) } 1 -Tell { Tasks }
        Check 'The hosts file is what it was' { (Get-FileHash "$env:SystemRoot\System32\drivers\etc\hosts").Hash -eq $hosts }
        foreach ($place in "$env:ProgramData\DPI Bypass", "$env:LOCALAPPDATA\DPI Bypass") { Write-Host "$place after removal: $(@(Get-ChildItem $place -Recurse -File -ErrorAction Ignore).Name -join ', ')" }
        if ($Part -eq 'removed') { Logs }
    }
}
if ($script:failed.Count) { Write-Host "== $($script:failed.Count) failed"; exit 1 }
Write-Host '== all good'
exit 0
