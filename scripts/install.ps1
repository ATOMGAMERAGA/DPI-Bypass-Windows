<#
.SYNOPSIS
    One line installer and updater for DPI Bypass.

.DESCRIPTION
    Compares what is installed against the newest published release. If they match
    it says so and stops; if the release is newer it downloads the installer,
    checks it against the published checksum, removes the old installation and
    installs the new one.

    Run it with:
      irm https://raw.githubusercontent.com/ATOMGAMERAGA/DPI-Bypass-Windows/main/scripts/install.ps1 | iex

    Running it again later is the supported way to update.

.PARAMETER Force
    Install even when the same version is already there.

.PARAMETER Tag
    Install a specific release (for example v1.0.0.30) instead of the newest one.
#>
[CmdletBinding()]
param(
    [string]$Repository = 'ATOMGAMERAGA/DPI-Bypass-Windows',
    [string]$Tag,
    [switch]$Force,
    [switch]$Quiet
)

$ErrorActionPreference = 'Stop'

function Write-Step([string]$Message) { Write-Host "==> $Message" -ForegroundColor Cyan }
function Write-Ok([string]$Message) { Write-Host "    $Message" -ForegroundColor Green }
function Write-Warn([string]$Message) { Write-Host "    $Message" -ForegroundColor Yellow }
function Write-Note([string]$Message) { Write-Host "    $Message" -ForegroundColor Gray }

# The Inno Setup AppId. The uninstall key Windows writes is this plus "_is1", and it
# is the only reliable way to find an installation the user may have moved.
$AppId = '{9F4C1C3E-7B21-4C0A-9E52-6A2D5B71C4A8}_is1'

$UninstallKeys = @(
    "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\$AppId",
    "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\$AppId",
    "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\$AppId"
)

<#
    Everything known about the copy that is already on this machine: the recorded
    version, where it lives, and how to remove it silently.
#>
function Get-InstalledRelease {
    foreach ($path in $UninstallKeys) {
        if (-not (Test-Path $path)) { continue }

        $key = Get-ItemProperty -Path $path -ErrorAction SilentlyContinue
        if (-not $key) { continue }

        $location = $key.InstallLocation
        $version = $null

        # The executable is the truth. The registry value is what the installer wrote
        # and survives a failed upgrade that never replaced the files.
        if ($location) {
            $exe = Join-Path $location 'DpiBypass.exe'
            if (Test-Path $exe) {
                try {
                    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
                    if ($info.FileVersion) { $version = $info.FileVersion.Trim() }
                }
                catch {
                    # Fall back to the registry value below.
                }
            }
        }

        if (-not $version -and $key.DisplayVersion) { $version = $key.DisplayVersion }

        return [pscustomobject]@{
            Version         = $version
            DisplayName     = $key.DisplayName
            InstallLocation = $location
            UninstallString = $key.UninstallString
            QuietUninstall  = $key.QuietUninstallString
            RegistryPath    = $path
        }
    }

    return $null
}

<#
    A directory every Start-Process in this script can safely be handed.

    Start-Process gives the working directory straight to CreateProcess, and a
    PowerShell session's location is not necessarily one CreateProcess will take: it
    can be a registry key or a certificate store rather than a folder, a mapped drive
    the elevated token does not have, or a network share that needs credentials the
    new process will not carry. Any of those fails the launch outright with "the
    system cannot find the path specified" - a path error, reported before the
    install has done anything, about a path the user never chose. The Windows
    directory is the one answer that is a real folder in every context this runs in,
    and nothing here cares what the working directory actually is.

    Returns null only if none of the candidates exist, in which case the callers
    leave the parameter off and get the old behaviour.
#>
function Get-SafeWorkingDirectory {
    $candidates = @($env:SystemRoot, $env:windir, 'C:\Windows', $env:TEMP)

    try { $candidates += [System.IO.Path]::GetTempPath() } catch { }

    foreach ($candidate in $candidates) {
        if ([string]::IsNullOrWhiteSpace($candidate)) { continue }

        try {
            if ([System.IO.Directory]::Exists($candidate)) { return $candidate }
        }
        catch {
            # Not reachable from here; try the next one.
        }
    }

    return $null
}

<#
    Turns "1.0.0.28", "v1.0.0.28" or "1.0.0" into something comparable. Returns null
    for anything that is not a version, so the caller can fall back to installing.
#>
function ConvertTo-ComparableVersion([string]$Text) {
    if (-not $Text) { return $null }

    $cleaned = $Text.Trim().TrimStart('v', 'V')
    $match = [regex]::Match($cleaned, '^\d+(\.\d+){0,3}')
    if (-not $match.Success) { return $null }

    try { return [version]$match.Value } catch { return $null }
}

<#
    What running this command should do, given what is installed and what is
    published. Kept as one function with no side effects because it is the whole
    point of the script - "update me if there is something newer, and tell me if
    there is not" - and because scripts/tests/install.tests.ps1 checks it.

    Returns one of:
      install         nothing installed, or nothing we can compare: install it
      update          the release is newer than what is here
      up-to-date      the newest release is already installed
      newer-installed the installed build is ahead of the published release
#>
function Get-UpdateDecision {
    param(
        [string]$InstalledVersion,
        [string]$LatestVersion,
        [switch]$Force
    )

    $installed = ConvertTo-ComparableVersion $InstalledVersion
    $latest = ConvertTo-ComparableVersion $LatestVersion

    $action = 'install'

    if (-not $Force -and $installed -and $latest) {
        if ($installed -eq $latest) { $action = 'up-to-date' }
        elseif ($installed -lt $latest) { $action = 'update' }
        else { $action = 'newer-installed' }
    }

    return [pscustomobject]@{
        Action    = $action
        Installed = $installed
        Latest    = $latest
    }
}

<#
    What an Inno Setup exit code means, in a sentence the person who ran the one liner
    can do something with.

    The installer is run with /SUPPRESSMSGBOXES, which is what makes it silent - and
    also what stops it from ever printing why it stopped. Without this the whole of a
    failed installation is a number.
#>
function Get-SetupExitReason([int]$ExitCode) {
    switch ($ExitCode) {
        1 { 'Kurulum başlatılamadı (geçersiz parametre ya da kurulum betiği hatası).' }
        2 { 'Kurulum, dosyalar kopyalanmadan önce iptal edildi.' }
        3 { 'Kuruluma hazırlanırken önemli bir hata oluştu.' }
        4 { 'Dosyalar kurulurken önemli bir hata oluştu.' }
        5 { 'Kurulum, dosyalar kopyalanırken iptal edildi.' }
        6 { 'Kurulum işlemi dışarıdan sonlandırıldı.' }
        7 { 'Hazırlık aşaması kurulumun sürdürülemeyeceğine karar verdi.' }
        8 { 'Hazırlık aşaması bilgisayarın yeniden başlatılmasını istiyor.' }
        default { "Kurulum bilinmeyen bir hatayla ($ExitCode) sonlandı." }
    }
}

<#
    What the copy on this machine was told, as switches for Setup.

    Updating removes the old copy first, and removing it switches off both starting with
    Windows and lowering the ping. Setup then cannot tell a choice from a new machine.
#>
function Get-SetupChoices([string]$SettingsPath, [string[]]$Desktops) {
    $choices = @()
    $tasks = @()

    try {
        $settings = Get-Content -Path $SettingsPath -Raw -Encoding UTF8 -ErrorAction Stop | ConvertFrom-Json
        if ($settings.StartWithWindows -eq $false) { $tasks += '!autostart' }
        if ($settings.LowLatencyMode -eq $true) { $choices += '/PING=1' }
    }
    catch {
        # No settings, or none that can be read: Setup's own answers are used.
    }

    $shortcuts = @($Desktops | Where-Object { $_ } | ForEach-Object { Join-Path $_ 'DPI Bypass.lnk' } | Where-Object { Test-Path $_ })
    if (-not $shortcuts) { $tasks += '!desktopicon' }

    if ($tasks) { $choices += "/MERGETASKS=$($tasks -join ',')" }
    return $choices
}

<#
    Waits until the condition holds and says so while it does: a wait that prints nothing
    cannot be told from a hang, and gets ended by hand.

    Returns whether the condition held. No timeout means waiting for as long as it takes;
    a clock carried from one wait to the next keeps the count from starting again.
#>
function Wait-Reporting {
    param(
        [scriptblock]$Until,
        [string]$Message,
        [int]$TimeoutSeconds = 0,
        [int]$EverySeconds = 10,
        [scriptblock]$Detail,
        [Diagnostics.Stopwatch]$Clock = [Diagnostics.Stopwatch]::StartNew()
    )

    $waited = [Diagnostics.Stopwatch]::StartNew()
    $next = $EverySeconds

    while (-not (& $Until)) {
        if ($TimeoutSeconds -gt 0 -and $waited.Elapsed.TotalSeconds -ge $TimeoutSeconds) { return $false }

        if ($waited.Elapsed.TotalSeconds -ge $next) {
            $extra = ''
            if ($Detail) { $extra = & $Detail }
            if ($extra) { $extra = ", $extra" }
            Write-Note "$Message ($([int][math]::Floor($Clock.Elapsed.TotalSeconds)) sn$extra)"
            $next += $EverySeconds
        }

        Start-Sleep -Milliseconds 500
    }

    return $true
}

<#
    Waits for this exact process, none of its children, and returns its exit code.
#>
function Wait-ProcessReporting([Diagnostics.Process]$Process, [string]$Message, [int]$EverySeconds = 10) {
    # Windows PowerShell loses the exit code of a process that ends before anything has
    # asked for its handle.
    $null = $Process.Handle

    [void](Wait-Reporting -Until { $Process.HasExited } -Message $Message -EverySeconds $EverySeconds)
    $Process.WaitForExit()
    return $Process.ExitCode
}

<#
    Runs a command that blocks, such as a download, beside this script, so that this
    script can report on it. The command, its own timeouts and its errors stay the same.
#>
function Invoke-Reporting {
    param(
        [string]$Command,
        [hashtable]$Parameters,
        [string]$Message,
        [int]$EverySeconds = 10,
        [scriptblock]$Detail
    )

    $runspace = [runspacefactory]::CreateRunspace()
    $shell = [powershell]::Create()

    try {
        $runspace.Open()
        # Windows PowerShell reports progress for every chunk a download reads, and that is
        # where most of the time in a 50 MB download goes.
        $runspace.SessionStateProxy.SetVariable('ProgressPreference', 'SilentlyContinue')
        $runspace.SessionStateProxy.SetVariable('ErrorActionPreference', 'Stop')
        $shell.Runspace = $runspace
        [void]$shell.AddCommand($Command).AddParameters($Parameters)

        $running = $shell.BeginInvoke()
        [void](Wait-Reporting -Until { $running.IsCompleted } -Message $Message -EverySeconds $EverySeconds -Detail $Detail)

        try {
            return $shell.EndInvoke($running)
        }
        catch {
            # The command's own error, not "Exception calling EndInvoke" around it.
            if ($_.Exception.InnerException) { throw $_.Exception.InnerException }
            throw
        }
    }
    finally {
        $shell.Dispose()
        $runspace.Dispose()
    }
}

if ($PSVersionTable.PSVersion.Major -lt 5) {
    throw 'Windows PowerShell 5.1 veya daha yenisi gerekiyor.'
}

if (-not ($IsWindows -or $env:OS -eq 'Windows_NT')) {
    throw 'DPI Bypass yalnızca Windows üzerinde çalışır.'
}

# The installer writes to Program Files and registers a scheduled task, so it needs
# elevation. Re-run the same one liner in an elevated shell rather than failing.
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$isAdmin = (New-Object Security.Principal.WindowsPrincipal $identity).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)

if (-not $isAdmin) {
    Write-Step 'Yönetici hakları gerekiyor, yükseltilmiş bir pencere açılıyor...'
    $url = "https://raw.githubusercontent.com/$Repository/main/scripts/install.ps1"

    # The elevated shell has to be told what this one was told, and it has to stay
    # open long enough to read: a window that closes on its own takes the result of
    # the update with it.
    $switches = ''
    if ($Force) { $switches += " -Force" }
    if ($Quiet) { $switches += " -Quiet" }
    if ($Tag) { $switches += " -Tag '$Tag'" }

    $command = "& ([scriptblock]::Create((irm $url)))$switches"

    $startArgs = @{
        FilePath     = 'powershell.exe'
        Verb         = 'RunAs'
        ArgumentList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-NoExit', '-Command', $command)
    }

    # Never the caller's location: see Get-SafeWorkingDirectory. The elevated shell
    # downloads the script again, so it needs nothing from the folder this ran in.
    $safeDirectory = Get-SafeWorkingDirectory
    if ($safeDirectory) { $startArgs['WorkingDirectory'] = $safeDirectory }

    try {
        Start-Process @startArgs | Out-Null
    }
    catch {
        Write-Host ''
        Write-Warn "Yükseltilmiş pencere açılamadı: $($_.Exception.Message)"
        Write-Note 'Başlat menüsünde PowerShell''e sağ tıklayıp "Yönetici olarak çalıştır"'
        Write-Note 'seçeneğiyle aç ve aynı komutu orada çalıştır.'
        exit 1
    }

    return
}

# Used for every process this script starts from here on, for the reason above.
$SafeWorkingDirectory = Get-SafeWorkingDirectory

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$headers = @{
    'User-Agent' = 'DpiBypass-Installer'
    'Accept'     = 'application/vnd.github+json'
}

$installed = Get-InstalledRelease
if ($installed -and $installed.Version) {
    Write-Note "Kurulu sürüm: $($installed.Version)"
}

Write-Step 'Son sürüm bilgisi alınıyor...'
$apiUrl = if ($Tag) {
    "https://api.github.com/repos/$Repository/releases/tags/$Tag"
} else {
    "https://api.github.com/repos/$Repository/releases/latest"
}

$release = Invoke-Reporting 'Invoke-RestMethod' @{ Uri = $apiUrl; Headers = $headers; UseBasicParsing = $true } `
    -Message 'GitHub yanıtı bekleniyor...'
Write-Ok "GitHub'daki sürüm: $($release.tag_name)"

$setupAsset = $release.assets | Where-Object { $_.name -like 'DpiBypass-Setup-*.exe' } | Select-Object -First 1
if (-not $setupAsset) {
    throw "Bu sürümde kurulum dosyası bulunamadı ($($release.tag_name))."
}

# The comparison is what makes running this command again an update rather than a
# blind reinstall - and what lets it answer "you already have the newest one".
$installedVersionText = ''
if ($installed) { $installedVersionText = $installed.Version }
$decision = Get-UpdateDecision -InstalledVersion $installedVersionText -LatestVersion $release.tag_name -Force:$Force

switch ($decision.Action) {
    'up-to-date' {
        Write-Host ''
        Write-Ok "GitHub'da olan zaten en güncel sürüm: $($decision.Installed) bilgisayarında kurulu."
        Write-Note 'Güncellenecek bir şey yok, hiçbir dosya indirilmedi.'
        Write-Note 'Aynı sürümü yeniden kurmak istersen komutu -Force ile çalıştır.'
        Write-Host ''
        Write-Note 'Uygulama Başlat menüsünde "DPI Bypass" adıyla yer alır;'
        Write-Note 'pencereyi her koşulda açmak için: DpiBypass.exe --show'
        return
    }

    'newer-installed' {
        Write-Warn "Kurulu sürüm ($($decision.Installed)) yayınlanandan ($($decision.Latest)) yeni; bir şey yapılmadı."
        Write-Note 'Yine de kurmak için aynı komutu -Force ile çalıştır.'
        return
    }

    'update' {
        Write-Step "Güncelleme bulundu: $($decision.Installed) -> $($decision.Latest)"
    }
}

$checksumAsset = $release.assets | Where-Object { $_.name -like '*SHA256SUMS*' } | Select-Object -First 1

$work = Join-Path $env:TEMP ("dpibypass-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work -Force | Out-Null
$setupPath = Join-Path $work $setupAsset.name

try {
    Write-Step "Kurulum dosyası indiriliyor ($([math]::Round($setupAsset.size / 1MB, 1)) MB)..."
    [void](Invoke-Reporting 'Invoke-WebRequest' @{
            Uri = $setupAsset.browser_download_url; OutFile = $setupPath; Headers = $headers; UseBasicParsing = $true
        } -Message 'İndirme sürüyor...' -Detail {
            $file = [IO.FileInfo]$setupPath
            if ($file.Exists) { "$([math]::Round($file.Length / 1MB, 1)) MB indi" }
        })
    $actual = (Get-FileHash -Path $setupPath -Algorithm SHA256).Hash

    if ($checksumAsset) {
        Write-Step 'Sağlama toplamı doğrulanıyor...'
        $sumsPath = Join-Path $work $checksumAsset.name
        [void](Invoke-Reporting 'Invoke-WebRequest' @{
                Uri = $checksumAsset.browser_download_url; OutFile = $sumsPath; Headers = $headers; UseBasicParsing = $true
            } -Message 'Sağlama listesi bekleniyor...')

        $expected = $null
        foreach ($line in Get-Content -Path $sumsPath) {
            if ($line -match '^\s*([0-9a-fA-F]{64})\s+\*?(.+?)\s*$' -and
                $Matches[2].Trim() -eq $setupAsset.name) {
                $expected = $Matches[1]
                break
            }
        }

        if (-not $expected) {
            throw "Sağlama listesinde $($setupAsset.name) için kayıt yok; kurulum durduruldu."
        }

        if ($expected -ne $actual) {
            throw "Sağlama toplamı uyuşmuyor. Beklenen $expected, bulunan $actual. Kurulum durduruldu."
        }

        Write-Ok 'Sağlama toplamı doğrulandı.'
    }
    else {
        Write-Warn "Sağlama listesi yayınlanmamış; indirilen dosyanın SHA256 değeri: $actual"
    }

    # Only now, with a verified installer on disk, is it safe to take the working
    # copy away. Removing it first and then failing to download would leave the user
    # with no protection at all.
    $choices = @()
    if ($installed) {
        $choices = @(Get-SetupChoices -SettingsPath (Join-Path $env:ProgramData 'DPI Bypass\settings.json') -Desktops @(
                [Environment]::GetFolderPath('CommonDesktopDirectory'), [Environment]::GetFolderPath('Desktop')))

        $uninstaller = $installed.QuietUninstall
        if (-not $uninstaller) { $uninstaller = $installed.UninstallString }

        if ($uninstaller) {
            Write-Step 'Eski sürüm kaldırılıyor...'
            $exe = $uninstaller

            # Kept outside the temporary folder like Setup's below: when the uninstall does
            # not finish, this is what says which of its steps it stopped in.
            $uninstallLog = Join-Path $env:TEMP ('dpibypass-uninstall-{0:yyyyMMdd-HHmmss}.log' -f (Get-Date))
            $uninstallArgs = @('/VERYSILENT', '/NORESTART', '/SUPPRESSMSGBOXES', "`"/LOG=$uninstallLog`"")

            # UninstallString is a quoted path, sometimes with arguments of its own.
            if ($uninstaller -match '^\s*"([^"]+)"\s*(.*)$') {
                $exe = $Matches[1]
                if ($Matches[2].Trim()) { $uninstallArgs = @($Matches[2].Trim().Split(' ')) + $uninstallArgs }
            }

            if (Test-Path $exe) {
                # No -Wait, for the same reason Setup below is not given one: on Windows
                # it waits for the whole process tree, and the uninstall runs the
                # application's own restore verbs and closes the running copy - work that
                # starts helpers built to outlive the process that started them. Waiting
                # on the tree left the updater sitting on "Eski sürüm kaldırılıyor..."
                # with no time limit, long after the uninstall itself had finished.
                $uninstallStart = @{ FilePath = $exe; ArgumentList = $uninstallArgs; PassThru = $true }
                if ($SafeWorkingDirectory) { $uninstallStart['WorkingDirectory'] = $SafeWorkingDirectory }
                $uninstallProcess = Start-Process @uninstallStart

                # Inno's uninstaller copies itself to the temp folder and this first
                # process exits immediately, so this returns at once and proves nothing
                # on its own. It is bounded anyway: an uninstaller that does hold the
                # foreground must not be able to stop the update either.
                $removing = @{ Message = 'Kaldırma sürüyor...'; Clock = [Diagnostics.Stopwatch]::StartNew() }
                if ($uninstallProcess) {
                    [void](Wait-Reporting -Until { $uninstallProcess.HasExited } -TimeoutSeconds 60 @removing)
                }

                # The registry key disappearing is what actually means "finished", and
                # this wait is the one with the budget that decides how long the update
                # is willing to wait for it.
                $removed = Wait-Reporting -Until { -not (Test-Path $installed.RegistryPath) } -TimeoutSeconds 180 @removing

                if (-not $removed) {
                    # An uninstaller still running after three minutes is not working,
                    # it is waiting - and the only thing it waits for is a copy of the
                    # application it started to do its restore work. Builds before this
                    # one answered --restore-hosts with the main window rather than the
                    # job, hidden, so the wait was for a window nobody could close.
                    #
                    # Ending that copy is what lets the uninstall finish, and it has to
                    # happen here rather than being left to Setup: Setup clears the same
                    # process on its way in, which would release a half-finished
                    # uninstall to carry on deleting the folder the installation is at
                    # that moment writing into. DNS is already back by this point - the
                    # uninstaller restores it before it reaches the step it is stuck on.
                    Write-Note 'Kaldırma beklemede; takılan kopya kapatılıyor.'
                    Get-Process -Name 'DpiBypass' -ErrorAction SilentlyContinue |
                        Stop-Process -Force -ErrorAction SilentlyContinue

                    $removed = Wait-Reporting -Until { -not (Test-Path $installed.RegistryPath) } -TimeoutSeconds 60 @removing
                }

                if (-not $removed) {
                    Write-Warn 'Eski sürüm kaldırılamadı; kurulum yine de üzerine yazacak.'

                    if (Test-Path $uninstallLog) {
                        Write-Note "Kaldırma günlüğü: $uninstallLog"
                        Write-Note 'Günlüğün son satırları:'
                        foreach ($line in @(Get-Content -Path $uninstallLog -Tail 8 -ErrorAction SilentlyContinue)) {
                            Write-Note "  $line"
                        }
                    }
                }
                else {
                    Write-Ok 'Eski sürüm kaldırıldı.'
                }
            }
            else {
                Write-Warn 'Kaldırma aracı bulunamadı; kurulum üzerine yazacak.'
            }
        }
    }

    Write-Step 'Kurulum çalıştırılıyor...'

    # Kept outside the temporary folder deliberately: that folder is deleted on the way
    # out of this script, and when the installation fails this file is the only account
    # of what it was doing when it stopped.
    $setupLog = Join-Path $env:TEMP ('dpibypass-setup-{0:yyyyMMdd-HHmmss}.log' -f (Get-Date))

    # Quoted here, not by Start-Process: it joins ArgumentList with spaces and adds
    # nothing of its own, so an unquoted path through "C:\Users\Ad Soyad\..." would
    # reach the installer as a truncated switch followed by junk it never asked for.
    $mode = if ($Quiet) { '/VERYSILENT' } else { '/SILENT' }
    $arguments = @($mode, '/NORESTART', '/SUPPRESSMSGBOXES', "`"/LOG=$setupLog`"") + $choices

    # Do not give Start-Process -Wait here. On Windows it waits for the whole child
    # process tree, not only Setup. The final [Run] entry deliberately starts the
    # long-lived DPI Bypass UI, so -Wait leaves this script on "Kurulum
    # çalıştırılıyor..." for as long as the application remains open even though
    # Setup itself has already completed. Wait-ProcessReporting waits for this exact
    # installer PID and no descendant.
    $setupStart = @{ FilePath = $setupPath; ArgumentList = $arguments; PassThru = $true }
    if ($SafeWorkingDirectory) { $setupStart['WorkingDirectory'] = $SafeWorkingDirectory }

    $process = Start-Process @setupStart
    $setupExitCode = Wait-ProcessReporting $process 'Kurulum sürüyor...'
    if ($setupExitCode -ne 0) {
        Write-Host ''
        Write-Warn (Get-SetupExitReason $setupExitCode)

        if (Test-Path $setupLog) {
            Write-Note "Kurulum günlüğü: $setupLog"
            Write-Note 'Günlüğün son satırları:'
            foreach ($line in @(Get-Content -Path $setupLog -Tail 12 -ErrorAction SilentlyContinue)) {
                Write-Note "  $line"
            }
        }

        Write-Host ''
        throw "Kurulum $setupExitCode kodu ile sonlandı."
    }

    $now = Get-InstalledRelease
    if ($now -and $now.Version) {
        Write-Ok "DPI Bypass $($now.Version) kuruldu."
    }
    else {
        Write-Ok 'DPI Bypass kuruldu.'
    }

    # The installer's own last step already launched the app: a silent install runs
    # the WizardSilent entry in [Run], which is there because a silent install never
    # reaches the "launch now" checkbox and the logon task does not fire until the
    # next sign-in.
    #
    # So this does NOT launch it again. It used to, and that second launch was the
    # bug: the copy the installer started was still loading its runtime, had no
    # window and no control channel to answer with, and the second copy read that
    # silence as a dead instance and killed it. What the user saw was the window
    # appearing and vanishing again the moment the installation finished. The health
    # check below asks the copy that is already there to show itself - it never takes
    # the single instance lock, so it cannot be mistaken for a rival - and only if
    # nothing is running at all does this start one.
    $appExe = $null
    if ($now -and $now.InstallLocation) { $appExe = Join-Path $now.InstallLocation 'DpiBypass.exe' }
    if ($appExe -and (Test-Path $appExe)) {
        Write-Step 'Uygulama başlatılıyor...'

        $appProcess = $null

        # Starting a process only proves CreateProcess accepted the file. It does not
        # prove WPF built a window, the dispatcher is alive, or a tray icon exists. The
        # internal health check asks the running instance to show a real window and only
        # returns zero after that instance acknowledges it. Do not print a success-shaped
        # message while the app is dead or stuck behind an unresponsive old copy.
        #
        # It waits out a copy that answers "still starting", so a slow first launch on a
        # machine still busy with the installation is waited for rather than written off.
        Write-Step 'Pencere ve başlangıç durumu doğrulanıyor...'
        $healthy = $false
        $healthExitCode = $null

        # Two turns is exactly what this needs. The first asks whether anything is
        # already serving - answered instantly when nothing is, because the named
        # objects a running copy owns simply are not there - and the second waits out
        # the copy that is starting, whether the installer launched it or this script
        # did. Each turn waits for a window rather than polling for one.
        for ($attempt = 1; $attempt -le 2 -and -not $healthy; $attempt++) {
            Start-Sleep -Milliseconds 750

            $healthStart = @{
                FilePath         = $appExe
                ArgumentList     = @('--health-check', '45')
                WorkingDirectory = $now.InstallLocation
                PassThru         = $true
                WindowStyle      = 'Hidden'
            }

            try {
                $health = Start-Process @healthStart
                $healthExitCode = Wait-ProcessReporting $health 'Pencere bekleniyor...'
                $healthy = $healthExitCode -eq 0
            }
            catch {
                $healthExitCode = -1
            }

            # Exit code 2 means the named objects a running copy owns do not exist.
            # That is the one case where this script has to launch the app itself: an
            # installer that did not run the launch entry, or a copy that has already
            # exited. Exit code 1 is different: a primary copy answered but its window
            # failed. Starting another copy over it only repeats the same recovery and
            # used to double the wait before the installer reported the real error.
            #
            # Started in its own folder, not in this script's temporary one: that folder
            # is deleted in the finally block below, and a running process whose working
            # directory has been removed cannot launch a child of its own - which is how
            # the very first run after an install ends up unable to register its logon
            # task or configure DNS, reporting a path error about neither.
            if ($healthExitCode -eq 2 -and -not $appProcess) {
                $appProcess = Start-Process -FilePath $appExe -ArgumentList '--show' `
                    -WorkingDirectory $now.InstallLocation -PassThru
            }
            elseif (-not $healthy) {
                break
            }
        }

        if (-not $healthy) {
            Write-Warn 'Uygulama işlemi pencere açtığını doğrulamadı; DNS güvenli biçimde geri alınıyor.'

            # The failed copy may have redirected DNS before it became unreachable.
            # Restore from a separate helper before ending it, then let the external
            # watchdog make the same idempotent check when the owner disappears.
            try {
                $restoreStart = @{
                    FilePath         = $appExe
                    ArgumentList     = @('--restore-dns')
                    WorkingDirectory = $now.InstallLocation
                    PassThru         = $true
                    WindowStyle      = 'Hidden'
                }
                [void](Wait-ProcessReporting (Start-Process @restoreStart) 'DNS geri alınıyor...')
            }
            catch {
                Write-Warn "DNS kurtarma yardımcısı çalıştırılamadı: $($_.Exception.Message)"
            }

            # Only a copy this script started. The one the installer launched is not
            # ours to end: it may be a healthy instance that is simply slower than the
            # budget above, and killing it would leave the machine with the DNS
            # redirect and none of the protection.
            if ($appProcess) {
                $appProcess.Refresh()
                if (-not $appProcess.HasExited) {
                    Stop-Process -Id $appProcess.Id -Force -ErrorAction SilentlyContinue
                }
            }

            $logPath = Join-Path $env:ProgramData 'DPI Bypass\logs'
            throw "DPI Bypass kuruldu ancak görünür bir pencere başlatamadı (sağlık kodu: $healthExitCode). " +
                "İnternet ayarları geri alma işlemine alındı. Ayrıntılar: $logPath"
        }

        Write-Ok 'Uygulama açıldı ve pencere doğrulandı.'
    }
    else {
        throw 'Kurulum tamamlandı ancak DpiBypass.exe kurulum klasöründe bulunamadı.'
    }

    Write-Host ''
    Write-Note 'Uygulama Başlat menüsünde "DPI Bypass" adıyla yer alıyor ve her'
    Write-Note 'Windows açılışında kendiliğinden başlar. Pencereyi kapattığında'
    Write-Note 'saatin yanındaki ok (^) altındaki simgeden geri açabilirsin.'
    Write-Note 'Durum sekmesindeki "discord.com testi" düğmesiyle çalıştığını'
    Write-Note 'doğrulayabilirsin.'
}
finally {
    Remove-Item -Path $work -Recurse -Force -ErrorAction SilentlyContinue
}
