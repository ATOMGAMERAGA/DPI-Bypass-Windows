# Uses every switch, list and button of the installed app on this machine, the way a person
# would, and looks at Windows itself for the answer: the name servers, the hosts file, the
# tasks, the settings on disk. What the window claims is only half of it.
param(
    [Parameter(Mandatory)] [string] $App,
    [Parameter(Mandatory)] [string] $Out,
    [string[]] $Only,
    # With the rights this machine gives every program, the way it is with UAC switched off.
    [switch] $AsAdministrator,
    # The version that is released, for the part that looks at an older one.
    [string] $Newest
)

$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path
Add-Type -AssemblyName System.Drawing, UIAutomationClient, UIAutomationTypes, WindowsBase, PresentationFramework
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class Win
{
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowW(string kind, string title);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr window, uint message, IntPtr first, IntPtr second);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out Rect value);
}
'@
[void][Win]::SetProcessDpiAwarenessContext([IntPtr](-4))

$state = Join-Path $env:ProgramData 'DPI Bypass'
$file = Join-Path $state 'settings.json'
$hosts = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$adapter = (Get-NetRoute -DestinationPrefix '0.0.0.0/0' | Sort-Object RouteMetric | Select-Object -First 1).ifIndex
$guid = (Get-NetAdapter -InterfaceIndex $adapter).InterfaceGuid
$script:failed = [Collections.Generic.List[string]]::new()
$script:shots = 0

# Another script watches this one: a machine that lost its connection, or a call that never
# comes back, would otherwise end without a word about why.
$beat = Join-Path $Out 'step.txt'
function Beat([string] $What) { try { [IO.File]::WriteAllText($beat, $What) } catch { } }
Beat 'start'
$watcher = Start-Process pwsh -PassThru -WindowStyle Hidden -ArgumentList '-NoProfile', '-File', "`"$PSScriptRoot\functions-watch.ps1`"",
    '-Watched', $PID, '-Beat', "`"$beat`"", '-Out', "`"$Out`""

# --- looking -------------------------------------------------------------------------

function Setting([string] $Name) { (Get-Content $file -Raw | ConvertFrom-Json).$Name }
function Servers { @((Get-DnsClientServerAddress -InterfaceIndex $adapter -AddressFamily IPv4).ServerAddresses) -join ',' }
function Fixed-Servers { (Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\$guid").NameServer }
function Logon-Task { Get-ScheduledTask -TaskName 'DpiBypass-Autostart' -ErrorAction Ignore }
function Logon-Entry { (Get-ItemProperty $run).'DPI Bypass' }
function Windows-Of-App { @(Get-Process DpiBypass -ErrorAction Ignore) }
function Opens([string] $Url) {
    try { [int](Invoke-WebRequest $Url -TimeoutSec 15 -SkipHttpErrorCheck -MaximumRedirection 3).StatusCode -gt 0 } catch { $false }
}

function Root { [Windows.Automation.AutomationElement]::FromHandle($script:window) }
function Find([string] $Name, [string] $Type) {
    $named = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), $Name
    foreach ($found in (Root).FindAll('Descendants', $named)) {
        if (-not $Type -or $found.Current.ControlType.ProgrammaticName -eq "ControlType.$Type") { return $found }
    }
}
function Find-List([string] $Name) { (Find $Name 'ComboBox') ?? (Find $Name 'List') }
function On-Screen([string] $Name, [string] $Type) { $found = Find $Name $Type; $found -and -not $found.Current.IsOffscreen }
function Shown-Page([string] $Name) {
    (Find $Name 'TabItem').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
}
function Window-Called([string] $Title) {
    $found = [Win]::FindWindowW([NullString]::Value, $Title)
    if ($found -ne [IntPtr]::Zero -and [Win]::IsWindowVisible($found)) { $found }
}
function Texts {
    $kind = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ControlTypeProperty), ([Windows.Automation.ControlType]::Text)
    @((Root).FindAll('Descendants', $kind) | ForEach-Object { $_.Current.Name })
}
function Says([string] $Pattern) { @(Texts) -match $Pattern }
function Enabled([string] $Name) { $found = Find $Name 'Button'; $found -and $found.Current.IsEnabled }
function Is-On([string] $Name) { (Find $Name 'CheckBox').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq 'On' }
function Chosen([string] $Name) {
    $found = Find-List $Name
    @($found.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection() | ForEach-Object { $_.Current.Name }) -join ','
}

# --- doing ---------------------------------------------------------------------------

function Page([string] $Name) {
    Beat "page $Name"
    (Find $Name 'TabItem').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 900
}
function Press([string] $Name) {
    Beat "press $Name"
    $found = Find $Name 'Button'
    if (-not $found) { throw "no button '$Name'" }
    $found.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Flip([string] $Name) { Beat "flip $Name"; (Find $Name 'CheckBox').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle() }
function Write-In([string] $Name, [string] $Text) { (Find $Name 'Edit').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($Text) }
function Open-All {
    $kind = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::IsExpandCollapsePatternAvailableProperty), $true
    foreach ($found in (Root).FindAll('Descendants', $kind)) {
        if ($found.Current.ClassName -ne 'Expander') { continue }
        $pattern = $found.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        if ($pattern.Current.ExpandCollapseState -eq 'Collapsed') { $pattern.Expand() }
    }
    Start-Sleep -Milliseconds 700
}
function Items([string] $List) {
    $found = Find-List $List
    $pattern = $null
    if ($found.TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern, [ref] $pattern)) { $pattern.Expand(); Start-Sleep -Milliseconds 400 }
    $kind = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ControlTypeProperty), ([Windows.Automation.ControlType]::ListItem)
    @($found.FindAll('Descendants', $kind))
}
function Choose([string] $List, [string] $Like) {
    Beat "choose $Like in $List"
    $item = Items $List | Where-Object { $_.Current.Name -match $Like } | Select-Object -First 1
    if (-not $item) { throw "'$List' has nothing like '$Like': $((Items $List | ForEach-Object { $_.Current.Name }) -join ' | ')" }
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $pattern = $null
    if ((Find-List $List).TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern, [ref] $pattern)) { try { $pattern.Collapse() } catch { } }
    Start-Sleep -Milliseconds 300
}

function Shot([string] $Name) {
    $rect = New-Object Win+Rect
    if (-not [Win]::GetWindowRect($script:window, [ref] $rect) -or $rect.Right -le $rect.Left) { return }
    $bitmap = New-Object Drawing.Bitmap ($rect.Right - $rect.Left), ($rect.Bottom - $rect.Top)
    $canvas = [Drawing.Graphics]::FromImage($bitmap)
    $canvas.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $bitmap.Size)
    $canvas.Dispose()
    $script:shots++
    $bitmap.Save((Join-Path $Out ('{0:000}-{1}.jpg' -f $script:shots, ($Name -replace '[^\w]+', '-'))), [Drawing.Imaging.ImageFormat]::Jpeg)
    $bitmap.Dispose()
}

# True within $Within seconds, and then still true for $Stays more: a switch that turns
# itself back, and a message that is gone before it can be read, both start out right.
function Check([string] $What, [scriptblock] $Is, [int] $Within = 8, [int] $Stays = 0, [scriptblock] $Tell) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $why = ''
    $good = $false
    do {
        Beat $What
        try { $good = [bool](& $Is); $why = '' } catch { $good = $false; $why = $_.Exception.Message }
        if ($good) { break }
        Start-Sleep -Milliseconds 300
    } while ($clock.Elapsed.TotalSeconds -lt $Within)
    $took = $clock.Elapsed.TotalSeconds
    if ($good -and $Stays) {
        $clock.Restart()
        while ($good -and $clock.Elapsed.TotalSeconds -lt $Stays) {
            Start-Sleep -Milliseconds 250
            Beat $What
            try { $good = [bool](& $Is) } catch { $good = $false; $why = $_.Exception.Message }
        }
        if (-not $good) { $why = "true at first, no longer after $([int]$clock.Elapsed.TotalSeconds) s. $why" }
    }
    if (-not $good -and $Tell) { try { $why += " [$(& $Tell)]" } catch { $why += " [$($_.Exception.Message)]" } }
    Write-Host ('{0} {1} ({2:0.0} s) {3}' -f ($good ? 'ok  ' : 'FAIL'), $What, $took, $why)
    if (-not $good) { $script:failed.Add($What); try { Shot $What } catch { } }
}

function Part([string] $Name, [scriptblock] $Body) {
    if ($Only -and $Only -notcontains $Name) { return }
    Write-Host "== $Name"
    Beat $Name
    try { & $Body } catch {
        Write-Host "FAIL $Name stopped: $($_.Exception.Message) at line $($_.InvocationInfo.ScriptLineNumber)"
        $script:failed.Add("$Name stopped")
        try { Shot "$Name-stopped" } catch { }
    }
}

# A build machine has UAC switched off; most people's do not, and there the window runs as a plain user.
function Open-App([string] $With = '') {
    if (-not $AsAdministrator) { runas.exe /trustlevel:0x20000 "`"$App`" $With" | Out-Null }
    elseif ($With) { Start-Process $App $With } else { Start-Process $App }
}
function Start-App([string] $With = '') {
    Open-App $With
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed.TotalSeconds -lt 40) {
        $found = [Win]::FindWindowW([NullString]::Value, 'DPI Bypass')
        if ($found -ne [IntPtr]::Zero -and [Win]::IsWindowVisible($found)) { $script:window = $found; Start-Sleep 3; return }
        Start-Sleep -Milliseconds 100
    }
    throw 'The window never came.'
}
function Stop-App {
    Windows-Of-App | Stop-Process -Force -ErrorAction SilentlyContinue
    Get-Process DpiBypass.Recovery -ErrorAction Ignore | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep 2
}
function Set-Settings([hashtable] $Values) {
    New-Item -ItemType Directory -Force $state | Out-Null
    $Values | ConvertTo-Json | Set-Content $file -Encoding utf8
    icacls $state /grant '*S-1-5-32-545:(OI)(CI)F' /T /Q | Out-Null
}
$quiet = @{ StartEngineOnLaunch = $false; StartWithWindows = $true; CheckForUpdates = $false; MicaIntroduced = $true; Appearance = 'Mica'
    WelcomeCompleted = $true; ShowWelcomeOnStartup = $false; HasShownWindow = $true }

function Connect { Page 'Durum'; Press 'Korumayı aç' }
function Is-Open { [bool](Find 'Korumayı kapat' 'Button') }
# How often the engine has gone looking: a look that finds nothing blocked is over in a blink.
function Looks { @(Get-ChildItem (Join-Path $state 'logs') -Filter *.log -ErrorAction Ignore | Select-String -SimpleMatch 'Operator detection').Count }

$before = Servers
$beforeFixed = Fixed-Servers
Write-Host "adapter $adapter, servers '$before', set by hand: '$beforeFixed'"

try {
    Part 'installed' {
        Check 'The logon task is there' { Logon-Task }
        Check 'The logon entry is there' { Logon-Entry }
        Check 'The permission task is there' { Get-ScheduledTask -TaskName 'DpiBypass-Engine-*' -ErrorAction Ignore }
    }

    Part 'switches' {
        Stop-App; Set-Settings $quiet; Start-App
        Check 'The whole window is on the screen' {
            $rect = New-Object Win+Rect; [void][Win]::GetWindowRect($script:window, [ref] $rect)
            $area = [Windows.SystemParameters]::WorkArea
            # Windows counts an unseen border of a few pixels.
            $rect.Left -ge $area.Left - 12 -and $rect.Top -ge $area.Top - 1 -and $rect.Right -le $area.Right + 12 -and $rect.Bottom -le $area.Bottom + 12
        } 3 -Tell { "$($rect.Left),$($rect.Top) $($rect.Right),$($rect.Bottom) on $([Windows.SystemParameters]::WorkArea)" }
        foreach ($name in 'Durum', 'Neler korunsun', 'Siteler', 'Yöntem', 'Ayarlar', 'Günlük') {
            Page $name; Open-All
            (Root).FindAll('Descendants', [Windows.Automation.Condition]::TrueCondition) | ForEach-Object {
                "$($_.Current.ControlType.ProgrammaticName)`t$($_.Current.Name)`t$($_.Current.IsEnabled)`t$($_.Current.AutomationId)" } | Set-Content (Join-Path $Out "page-$name.txt")
        }
        $switches = @(
            @('Neler korunsun', "QUIC'i engelle (önerilen)", 'BlockQuicHandshakes'),
            @('Siteler', 'Yeni engelli siteleri kendiliğinden bul (önerilen)', 'AutoDiscoverBlockedSites'),
            @('Yöntem', 'Ağ değişince yöntemi kendiliğinden yeniden ara', 'AutoTuneOnNetworkChange'),
            @('Yöntem', 'Her otomatik taramada hızı da ölç', 'MeasureThroughputDuringTuning'),
            @('Ayarlar', 'Açılışta pencere gösterme', 'StartMinimised'),
            @('Ayarlar', 'Uygulama açılınca korumayı da aç', 'StartEngineOnLaunch'),
            @('Ayarlar', 'Pencereyi kapatınca arka planda çalışmaya devam et', 'MinimiseToTrayOnClose'),
            @('Ayarlar', 'Açılışta karşılamayı göster', 'ShowWelcomeOnStartup'),
            @('Ayarlar', 'Yeni sürümleri kendiliğinden kontrol et', 'CheckForUpdates'),
            @('Ayarlar', 'Kayıtlı ağlarda otomatik kontrol', 'HotspotDiagnostics'),
            @('Ayarlar', 'Paylaşılan bağdaştırıcıda giden IPv6 trafiğini kapat', 'VodafoneDropIPv6'),
            @('Ayarlar', 'Uygulama içi hareketi azalt', 'ReduceMotion'))
        foreach ($one in $switches) {
            Page $one[0]; Open-All
            $was = Is-On $one[1]
            foreach ($turn in 1, 2) {
                $want = if ($turn -eq 1) { -not $was } else { $was }
                Flip $one[1]
                Check "Switch '$($one[1])' to $want stays" { (Is-On $one[1]) -eq $want } -Within 2 -Stays 3
                Check "Switch '$($one[1])' to $want is saved" { [bool](Setting $one[2]) -eq $want } -Tell { Setting $one[2] }
            }
        }
        # All of them turned the other way, and the app started again. The welcome is left
        # alone, or it would stand in front of the pages.
        $kept = $switches | Where-Object { $_[2] -notin 'ShowWelcomeOnStartup', 'StartEngineOnLaunch' }
        $wants = @{}
        foreach ($one in $kept) { Page $one[0]; Open-All; $wants[$one[1]] = -not (Is-On $one[1]); Flip $one[1]; Start-Sleep -Milliseconds 500 }
        Start-Sleep 2; Stop-App; Start-App
        foreach ($one in $kept) {
            Page $one[0]; Open-All
            Check "Switch '$($one[1])' is as it was left after a restart" { (Is-On $one[1]) -eq $wants[$one[1]] } -Within 4
        }
    }

    Part 'lists' {
        Stop-App; Set-Settings $quiet; Start-App
        foreach ($one in @(@('Yöntem', 'Operatör', 'Superonline|Türk', 'ManualIspProfileId', 'Otomatik'),
                @('Ayarlar', 'DNS modu', 'Genel', 'DnsMode', 'Şifreli'),
                @('Ayarlar', 'Yeniden denetleme sıklığı', 'Saatte', 'RecheckIntervalSeconds', '30'))) {
            Page $one[0]; Open-All
            $was = Setting $one[3]
            Choose $one[1] $one[2]
            Check "List '$($one[1])' is saved" { (Setting $one[3]) -ne $was } -Tell { Setting $one[3] }
            Check "List '$($one[1])' stays" { (Chosen $one[1]) -match $one[2] } -Within 2 -Stays 3 -Tell { Chosen $one[1] }
            Choose $one[1] $one[4]
            Check "List '$($one[1])' goes back" { (Setting $one[3]) -eq $was } -Tell { Setting $one[3] }
        }
        Page 'Neler korunsun'
        foreach ($scope in 'Tüm sistem', 'Yalnızca Discord', 'Discord ve engelli') {
            $was = Setting 'Scope'
            Choose 'Koruma kapsamı' $scope
            Check "Scope '$scope' is saved" { (Setting 'Scope') -ne $was } -Tell { Setting 'Scope' }
            Check "Scope '$scope' stays" { (Chosen 'Koruma kapsamı') -match $scope } -Within 2 -Stays 3 -Tell { Chosen 'Koruma kapsamı' }
        }
        Page 'Ayarlar'
        foreach ($look in 'Düz', 'Acrylic', 'Mica') {
            Choose 'Pencere görünümü' $look
            Check "Look '$look' is saved" { (Setting 'Appearance') -match (@{ 'Düz' = 'Plain' }[$look] ?? $look) } -Tell { Setting 'Appearance' }
        }
    }

    Part 'logon' {
        Stop-App; Set-Settings $quiet; Start-App
        Page 'Ayarlar'
        $name = 'Windows açılışında başlat'
        Check 'Starting with Windows shows as on' { Is-On $name } -Stays 3
        Flip $name
        Check 'Turned off, the entry is gone' { -not (Logon-Entry) }
        Check 'Turned off, the task is gone' { -not (Logon-Task) } -Tell { schtasks.exe /Query /TN DpiBypass-Autostart /XML 2>&1 | Out-String }
        Check 'Turned off, it stays off' { -not (Is-On $name) } -Stays 3
        Stop-App; Start-App; Page 'Ayarlar'
        Check 'Still off after a restart' { -not (Is-On $name) } -Stays 8
        Stop-App
        Open-App '--autostart'
        Start-Sleep 12
        Check 'Off, a start by Windows does not open the app' { -not (Windows-Of-App) } -Within 1
        Stop-App; Start-App; Page 'Ayarlar'
        Flip $name
        Check 'Turned on, the task is back' { Logon-Task } 20
        Check 'Turned on, the entry is back' { Logon-Entry } 20
        Check 'Turned on, it stays on' { Is-On $name } -Stays 3
    }

    Part 'sites' {
        Stop-App; Set-Settings $quiet; Start-App
        Page 'Siteler'
        foreach ($one in @(@('https://www.ornek-bir.com/yol?a=1', 'ornek-bir.com'), @('  ORNEK-IKI.com. ', 'ornek-iki.com'), @('*.ornek-uc.com:8443', 'ornek-uc.com'))) {
            Write-In 'Eklenecek alan adı' $one[0]; Press 'Ekle'
            Check "'$($one[0])' is kept as $($one[1])" { @(Setting 'ExtraDomains') -contains $one[1] } -Tell { @(Setting 'ExtraDomains') -join ',' }
        }
        foreach ($wrong in 'abc', 'iki kelime.com', 'http://') {
            $count = @(Setting 'ExtraDomains').Count
            Write-In 'Eklenecek alan adı' $wrong; Press 'Ekle'
            Start-Sleep 2
            Check "'$wrong' is not taken" { @(Setting 'ExtraDomains').Count -eq $count } -Within 1 -Tell { @(Setting 'ExtraDomains') -join ',' }
        }
        Write-In 'Eklenecek alan adı' ''
        Write-In 'Alan adı ara' 'ornek-bir'
        Check 'The filter finds the added site' { @(Items 'Korunan alan adları').Count -eq 1 } -Tell { @(Items 'Korunan alan adları').Count }
        Choose 'Korunan alan adları' 'ornek-bir'
        Check 'A chosen site can be removed' { Enabled 'Seçileni çıkar' } -Stays 3
        Press 'Seçileni çıkar'
        Check 'The removed site is gone' { @(Setting 'ExtraDomains') -notcontains 'ornek-bir.com' }
        Write-In 'Alan adı ara' 'discord.com'
        Choose 'Korunan alan adları' '\bdiscord\.com'
        Press 'Seçileni çıkar'
        Check 'A shipped site can be left out' { @(Setting 'ExcludedDomains') -contains 'discord.com' }
        Write-In 'Eklenecek alan adı' 'discord.com'; Press 'Ekle'
        Check 'And taken back in' { @(Setting 'ExcludedDomains') -notcontains 'discord.com' }
        Write-In 'Alan adı ara' ''
    }

    Part 'connect' {
        Stop-App; Set-Settings $quiet; Start-App
        Page 'Yöntem'
        Check 'No scan while it is off' { -not (Enabled 'Yeniden tara') } -Within 1
        Connect
        Check 'It opens' { Is-Open } 60 -Tell { Texts | Select-Object -First 25 }
        Check 'Windows asks our own resolver' { (Servers) -match '127\.0\.0\.1' } 20 -Tell { Servers }
        Check 'Names resolve' { Resolve-DnsName 'example.com' -Type A -DnsOnly -ErrorAction Stop }
        Check 'discord.com opens' { Opens 'https://discord.com' } 30
        Check 'Another site opens' { Opens 'https://example.com' } 30
        Check 'It stays open' { Is-Open } -Stays 15
        Shot 'open'
        Page 'Yöntem'
        Check 'It can be scanned again' { Enabled 'Yeniden tara' } 40
        Check 'It can be scanned with the speed' { Enabled 'Hızı da ölçerek yeniden tara' } 40
        $looks = Looks
        Press 'Yeniden tara'
        Check 'The scan shows' { (Says 'ölçülüyor|^\d+/\d+ · ') -or (Looks) -gt $looks } 15
        Check 'No second scan meanwhile' { -not (Enabled 'Hızı da ölçerek yeniden tara') -or -not (Says 'ölçülüyor|^\d+/\d+ · ') } 3
        Check 'The scan ends' { Enabled 'Yeniden tara' } 240
        Check 'And says how it went' { -not (Says '^\d+/\d+ · |ölçülüyor…') } -Within 5 -Stays 4 -Tell { Says '^\d+/\d+ · |ölçülüyor…' }
        Shot 'scanned'
        Choose 'Aşma yöntemi seçimi' 'arçala|ölme|SNI'
        Check 'A method chosen by hand is saved' { Setting 'ManualStrategyId' }
        Check 'And stays chosen' { (Chosen 'Aşma yöntemi seçimi') -match 'arçala|ölme|SNI' } -Within 2 -Stays 4 -Tell { Chosen 'Aşma yöntemi seçimi' }
        Check 'discord.com still opens' { Opens 'https://discord.com' } 30
        Choose 'Aşma yöntemi seçimi' 'Otomatik'
        Check 'Back to automatic' { -not (Setting 'ManualStrategyId') }
        Check 'That scan ends too' { Enabled 'Yeniden tara' } 240
        Page 'Durum'; Open-All
        Press 'discord.com testi'
        Check 'The test answers' { Says '^discord\.com: ' } 30 -Stays 3
        Press 'Tüm Discord adresleri'
        Check 'The long test answers' { Says 'gateway\.discord\.gg: ' } 60
        Page 'Siteler'
        Check 'Visited sites are shown' { Page 'Yöntem'; Items 'Son korunan adresler' } 5
        Check 'And looking at the pages changed nothing' { Page 'Durum'; Is-Open } 5
        $looks = Looks
        Press 'Discord ya da bir site hâlâ açılmıyor: Yeniden dene'
        Check 'Trying again looks for a way' { (Says 'deneniyor|aranıyor|ölçülüyor') -or (Looks) -gt $looks } 10 -Tell { Texts | Select-Object -First 25 }
        Check 'And ends with protection on' { (Is-Open) -and (Enabled 'Discord ya da bir site hâlâ açılmıyor: Yeniden dene') } 240 -Stays 3 -Tell { Texts | Select-Object -First 25 }
        Page 'Durum'; Press 'Korumayı kapat'
        Check 'It closes' { Find 'Korumayı aç' 'Button' } 30
        Check 'The name servers are back' { (Servers) -eq $before -and (Fixed-Servers) -eq $beforeFixed } 20 -Tell { "$(Servers) / $(Fixed-Servers)" }
        Check 'discord.com opens without it' { Opens 'https://discord.com' } 30
    }

    Part 'servers' {
        Stop-App; Set-Settings $quiet; Start-App
        Connect
        Check 'It opens' { Is-Open } 60
        Page 'Ayarlar'
        Choose 'DNS modu' 'Genel'
        Check 'Public servers are used at once' { (Servers) -match '1\.1\.1\.1' } 40 -Tell { Servers }
        Check 'And protection is on again' { Page 'Durum'; Is-Open } 40
        Page 'Ayarlar'
        Choose 'DNS modu' 'Sistem'
        Check 'The own servers are used at once' { (Servers) -eq $before } 40 -Tell { Servers }
        Check 'And protection is on again after that' { Page 'Durum'; Is-Open } 40
        Page 'Ayarlar'
        Choose 'DNS modu' 'Şifreli'
        Check 'Encrypted again' { (Servers) -match '127\.0\.0\.1' } 40 -Tell { Servers }
        Check 'discord.com opens' { Opens 'https://discord.com' } 40
    }

    Part 'crash' {
        if (-not $script:window) { Stop-App; Set-Settings $quiet; Start-App }
        if (-not (Is-Open)) { Connect; Check 'It opens' { Is-Open } 60 }
        $ours = Windows-Of-App | Where-Object MainWindowHandle -ne 0
        $ours | Stop-Process -Force
        Check 'The window dies, the engine leaves' { -not (Windows-Of-App | Where-Object Id -ne $ours.Id) } 40 -Tell { Windows-Of-App | ForEach-Object Id }
        Check 'And the name servers are back' { (Servers) -eq $before } 60 -Tell { Servers }
        Start-App; Connect
        Check 'It opens again' { Is-Open } 90
        Windows-Of-App | Where-Object MainWindowHandle -eq 0 | Stop-Process -Force
        Check 'The engine dies, the name servers are back' { (Servers) -eq $before } 90 -Tell { Servers }
        Check 'The window says so' { Find 'Korumayı aç' 'Button' } 20 -Tell { Texts | Select-Object -First 25 }
        Shot 'engine-died'
        Press 'Korumayı aç'
        Check 'And it can be opened again from there' { Is-Open } 90 -Tell { Texts | Select-Object -First 25 }
        Check 'discord.com opens' { Opens 'https://discord.com' } 40
        # What a power cut leaves behind: nothing of ours running, and Windows still asking us.
        Stop-App
        Check 'Everything killed, Windows still asks us' { (Servers) -match '127\.0\.0\.1' } 5 -Tell { Servers }
        $task = Get-ScheduledTask -TaskName 'DpiBypass-DnsRecovery' -ErrorAction Ignore
        Check 'The recovery task is there, for every start and logon' { @($task.Triggers).Count -eq 2 -and $task.Principal.UserId -match 'SYSTEM' } 1 -Tell { $task | Format-List * | Out-String }
        Start-ScheduledTask 'DpiBypass-DnsRecovery'
        Check 'Run by Windows, it puts the name servers back' { (Servers) -eq $before -and (Fixed-Servers) -eq $beforeFixed } 60 -Tell { "$(Servers) / $(Fixed-Servers)" }
        Check 'Sites open without the app' { Opens 'https://example.com' } 30
        Start-App; Connect
        Check 'It opens after that' { Is-Open } 90
        Start-ScheduledTask 'DpiBypass-DnsRecovery'
        Check 'While protection is on the task leaves it alone' { (Servers) -match '127\.0\.0\.1' } 10 -Stays 6 -Tell { Servers }
        Stop-App
        Start-App
        Check 'Opening the app after a power cut puts them back too' { (Servers) -eq $before } 60 -Tell { Servers }
        Stop-App
        $asked = $quiet.Clone(); $asked.StartEngineOnLaunch = $true; Set-Settings $asked
        Start-App
        Check 'Asked to, it opens by itself' { Is-Open } 90 -Tell { Texts | Select-Object -First 25 }
        Press 'Çıkış'
        Check 'Leaving ends all of it' { -not (Windows-Of-App) } 40 -Tell { Windows-Of-App | ForEach-Object Id }
        Check 'And the name servers are back then' { (Servers) -eq $before -and (Fixed-Servers) -eq $beforeFixed } 20 -Tell { "$(Servers) / $(Fixed-Servers)" }
    }

    Part 'rough' {
        Stop-App; Set-Settings $quiet; Start-App; Page 'Durum'
        # As fast as a finger, and wherever the opening happens to be.
        foreach ($pause in 0, 150, 400, 900, 1500, 2500) {
            Press 'Korumayı aç'
            Check 'The press is answered' { -not (Enabled 'Korumayı aç') } 5
            Start-Sleep -Milliseconds $pause
            $stop = (Find 'İptal et' 'Button') ?? (Find 'Korumayı kapat' 'Button')
            if ($stop) { try { $stop.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() } catch { Write-Host "     $($_.Exception.Message)" } }
            Check "Opened and stopped after $pause ms, it settles" { (Enabled 'Korumayı aç') -or (Enabled 'Korumayı kapat') } 60 -Stays 2 -Tell { Texts | Select-Object -First 12 }
            if (Is-Open) { Press 'Korumayı kapat' }
            Check 'It is closed' { Enabled 'Korumayı aç' } 60 -Stays 2 -Tell { Texts | Select-Object -First 12 }
            Check 'And the name servers are back' { (Servers) -eq $before } 20 -Tell { Servers }
        }
        Connect
        Check 'After all that it opens' { Is-Open } 60
        Check 'And sites open' { Opens 'https://discord.com' } 30

        # A provider nobody can reach, then none of them.
        New-NetFirewallRule -DisplayName 'dpb-live-dns' -Direction Outbound -Action Block -RemoteAddress 1.1.1.1, 1.0.0.1 | Out-Null
        try {
            Check 'Without Cloudflare names still resolve' { Resolve-DnsName 'www.wikipedia.org' -Type A -DnsOnly -ErrorAction Stop } 30
            Set-NetFirewallRule -DisplayName 'dpb-live-dns' -RemoteAddress 1.1.1.1, 1.0.0.1, 8.8.8.8, 8.8.4.4, 9.9.9.9, 149.112.112.112
            Start-Sleep 2
            Check 'With every provider blocked names still resolve' { Resolve-DnsName 'www.iana.org' -Type A -DnsOnly -ErrorAction Stop } 40
            Check 'And the next one does not take long' { $took = [Diagnostics.Stopwatch]::StartNew(); [void](Resolve-DnsName 'www.debian.org' -Type A -DnsOnly -ErrorAction Stop); $took.Elapsed.TotalSeconds -lt 3 } 20
            Check 'Sites open' { Opens 'https://discord.com' } 40
            Page 'Ayarlar'; Open-All
            Check 'It says where names come from' { Says 'ağın kendi DNS sunucusu kullanılıyor' } 40 -Tell { Says 'DNS' }
            Page 'Durum'
            Check 'And that protection is on' { Is-Open } 60 -Stays 10 -Tell { Texts | Select-Object -First 8 }
            Shot 'no-dns'
            Remove-NetFirewallRule -DisplayName 'dpb-live-dns'
            Check 'It goes back to the encrypted ones' {
                [void](Resolve-DnsName "$([guid]::NewGuid().ToString('N')).example.com" -Type A -DnsOnly -ErrorAction SilentlyContinue)
                Select-String -Path (Join-Path $state 'logs/*.log') -SimpleMatch 'Şifreli DNS sunucularına yeniden ulaşılıyor'
            } 60
            if (Is-Open) { Press 'Korumayı kapat' }
            Check 'It can still be closed' { Enabled 'Korumayı aç' } 60
            Check 'And names resolve again' { Clear-DnsClientCache; Resolve-DnsName 'www.wikipedia.org' -Type A -DnsOnly -ErrorAction Stop } 30
        } finally { Remove-NetFirewallRule -DisplayName 'dpb-live-dns' -ErrorAction Ignore }

        foreach ($broken in '{ "StartEngineOnLaunch": tru', '', '[]', 'null', '{"DnsMode":99,"ExtraDomains":null,"SocialAccess":null,"Appearance":"yok","WindowPlacement":7}') {
            Stop-App
            Set-Content $file $broken -Encoding utf8
            Start-App
            if (Enabled 'Tanıtımı atla') { Press 'Tanıtımı atla'; Start-Sleep 2 }
            Check "It opens with the settings '$broken'" { On-Screen 'Durum' 'TabItem' } 10
            foreach ($page in 'Neler korunsun', 'Siteler', 'Yöntem', 'Ayarlar', 'Günlük', 'Durum') { Page $page }
            Check 'And every page can be opened' { Shown-Page 'Durum' }
        }
        # Without a mouse: everything on a page can be reached, and seen when it is.
        Stop-App; Set-Settings $quiet; Start-App
        Add-Type -AssemblyName System.Windows.Forms
        foreach ($page in 'Durum', 'Neler korunsun', 'Siteler', 'Yöntem', 'Ayarlar', 'Günlük') {
            Page $page; Open-All
            $mine = (Root).Current.ProcessId
            (Find $page 'TabItem').SetFocus()
            $names = @(); $hidden = @()
            foreach ($i in 1..150) {
                Beat "keys $page"
                [Windows.Forms.SendKeys]::SendWait('{TAB}'); Start-Sleep -Milliseconds 60
                $now = [Windows.Automation.AutomationElement]::FocusedElement
                if ($now.Current.ProcessId -ne $mine) { $names += '(another program)'; break }
                $name = "$($now.Current.ControlType.ProgrammaticName -replace 'ControlType\.') $($now.Current.Name)"
                if ($name -eq "TabItem $page") { break }
                $names += $name
                if ($now.Current.IsOffscreen) { $hidden += $name }
            }
            Write-Host "     $page, $($names.Count) stops: $($names -join ' | ')"
            Check "The keyboard goes round $page" { $names.Count -ge 3 -and $names.Count -lt 150 -and $names -notcontains '(another program)' -and -not ($names -match '^TabItem ') } 1
            Check "And shows where it is on $page" { $hidden.Count -eq 0 } 1 -Tell { $hidden -join ' | ' }
            Check "And everything it stops at on $page has a name" { -not ($names -match '^\w+ $| \{ ') } 1
        }
        # Files the app may not write to.
        Stop-App; Set-Settings $quiet; Set-ItemProperty $file IsReadOnly $true
        try {
            Start-App; Page 'Ayarlar'; Flip 'Yeni sürümleri kendiliğinden kontrol et'
            Check 'Settings that cannot be saved do not take the window down' { Find 'Durum' 'TabItem' } -Stays 4
        } finally { Set-ItemProperty $file IsReadOnly $false }
    }

    Part 'offline' {
        Stop-App; Set-Settings $quiet; Start-App; Page 'Durum'
        $cards = @((Get-NetAdapter | Where-Object Status -eq 'Up').Name)
        # Whatever happens to this script, the machine gets its connection back.
        $rescue = Start-Process powershell -PassThru -WindowStyle Hidden '-NoProfile', '-Command', "Start-Sleep 150; Get-NetAdapter | Enable-NetAdapter -Confirm:`$false"
        try {
            Disable-NetAdapter $cards -Confirm:$false
            Start-Sleep 5
            Connect
            Check 'Without a connection it says so' { Says 'İnternet bağlantısı bulunamadı' } 40 -Stays 3 -Tell { Texts | Select-Object -First 10 }
            Shot 'offline'
            Enable-NetAdapter $cards -Confirm:$false
            Check 'The connection is back, and so is protection' { (Is-Open) -and (Says '^Koruma açık') } 90 -Stays 3 -Tell { Texts | Select-Object -First 10 }
            Check 'And sites open' { Opens 'https://discord.com' } 60
            Disable-NetAdapter $cards -Confirm:$false
            Check 'Lost while open, it says so' { Says 'İnternet bağlantısı bulunamadı' } 60 -Tell { Texts | Select-Object -First 10 }
            Enable-NetAdapter $cards -Confirm:$false
            Check 'And comes back by itself' { Says '^Koruma açık' } 90 -Stays 3 -Tell { Texts | Select-Object -First 10 }
            Check 'Sites open again' { Opens 'https://discord.com' } 60
        } finally { Get-NetAdapter | Enable-NetAdapter -Confirm:$false; $rescue | Stop-Process -Force -ErrorAction Ignore }
        Page 'Durum'; Press 'Korumayı kapat'
        Check 'It closes' { Enabled 'Korumayı aç' } 40
        Check 'The name servers are back' { (Servers) -eq $before -and (Fixed-Servers) -eq $beforeFixed } 30 -Tell { "$(Servers) / $(Fixed-Servers)" }
        Check 'Sites open without it' { Opens 'https://example.com' } 30
    }

    Part 'long' {
        Stop-App; Set-Settings $quiet; Start-App; Connect
        Check 'It opens' { Is-Open } 60
        Start-Sleep 60
        $first = @(Windows-Of-App | ForEach-Object { [pscustomobject]@{ Id = $_.Id; Memory = $_.PrivateMemorySize64 / 1MB; Handles = $_.HandleCount; Cpu = $_.TotalProcessorTime.TotalSeconds } })
        Get-CimInstance Win32_Processor | ForEach-Object { Write-Host "     $($_.Name), $([int]($_.L3CacheSize / 1024)) MB of cache" }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while ($clock.Elapsed.TotalMinutes -lt 12) {
            Beat 'long'
            foreach ($site in 'https://discord.com', 'https://example.com', 'https://www.wikipedia.org') { [void](Opens $site) }
            foreach ($page in 'Yöntem', 'Ayarlar', 'Durum') { Page $page }
            Start-Sleep 5
        }
        foreach ($was in $first) {
            $now = Get-Process -Id $was.Id -ErrorAction Ignore
            $said = if ($now) { "$([int]$was.Memory) -> $([int]($now.PrivateMemorySize64 / 1MB)) MB, $($was.Handles) -> $($now.HandleCount) handles, $([Math]::Round(100 * ($now.TotalProcessorTime.TotalSeconds - $was.Cpu) / $clock.Elapsed.TotalSeconds, 2)) % of a core" } else { 'gone' }
            Check "Process $($was.Id) has not grown: $said" { $now -and $now.PrivateMemorySize64 / 1MB -lt $was.Memory + 60 -and $now.HandleCount -lt $was.Handles + 300 } 1
        }
        Check 'Protection is still on' { Page 'Durum'; Is-Open } 5
    }

    Part 'ads' {
        $was = Get-FileHash $hosts
        Stop-App; Set-Settings $quiet; Start-App
        Page 'Ayarlar'
        $name = 'Lunar Client reklam engelini etkinleştir'
        Flip $name
        Check 'The hosts file has them' { (Get-FileHash $hosts).Hash -ne $was.Hash } 20
        Check 'The switch stays on' { Is-On $name } 20 -Stays 3
        Flip $name
        Check 'The hosts file is as it was' { (Get-FileHash $hosts).Hash -eq $was.Hash } 20 -Tell { Get-Content $hosts -Tail 5 }
        Check 'The switch stays off' { -not (Is-On $name) } 20 -Stays 3
    }

    Part 'vodafone' {
        Stop-App; Set-Settings $quiet; Start-App
        Page 'Ayarlar'; Open-All
        $name = "Vodafone Sınırsız Modu'nu etkinleştir"
        Flip $name
        Check 'It is on' { Setting 'VodafoneModeEnabled' } 40
        Check 'The switch stays on' { Is-On $name } 40 -Stays 4
        Check 'This network is remembered' { @(Setting 'VodafoneModeNetworks').Count -eq 1 }
        Check 'The rewrite is running' { Says 'TTL.*(çalışıyor|etkin|açık|uygulan|yollanıyor)' } 30 -Tell { Says 'TTL' }
        Check 'Sites still open' { Opens 'https://example.com' } 30
        Press 'Bağlantıyı kontrol et'
        Check 'The check ends' { Enabled 'Bağlantıyı kontrol et' } 90
        Check 'And shows its answer' { Says 'Son kontrol: ' } 10 -Tell { Says 'kontrol' }
        Shot 'vodafone'
        Choose 'Kayıtlı ağlar' '.'
        Check 'The chosen network stays chosen' { Enabled 'Seçili ağı unut' } -Stays 4
        Press 'Seçili ağı unut'
        Check 'It is forgotten' { @(Setting 'VodafoneModeNetworks').Count -eq 0 } -Tell { Setting 'VodafoneModeNetworks' | ConvertTo-Json }
        if (Is-On $name) { Flip $name }
        Check 'It is off' { -not (Setting 'VodafoneModeEnabled') }
        Check 'The switch stays off' { -not (Is-On $name) } -Stays 4
    }

    Part 'ping' {
        Stop-App; Set-Settings $quiet; Start-App
        Page 'Ayarlar'; Open-All
        Press 'Hızlı ölçüm'
        Check 'The quick test runs' { -not (Enabled 'Hızlı ölçüm') } 5
        Check 'The quick test ends' { Enabled 'Hızlı ölçüm' } 120
        Check 'And leaves a number' { Says '^\d+ ms$' } 10
        Press 'Kayıtlı sonuçları sil'
        Check 'What it says can be read' { Says 'Kayıtlı gecikme sonuçları silindi|Silinecek kayıtlı' } 5 -Stays 5
        $name = 'Ping optimizasyonu'
        Flip $name
        Check 'It is on' { Setting 'LowLatencyMode' } 30
        Check 'The switch stays on' { Is-On $name } 5 -Stays 6
        Check 'It settles' { Enabled 'Hızlı ölçüm' } 420
        Shot 'ping'
        Press 'Yük altında test et'
        Check 'The loaded test runs' { -not (Enabled 'Yük altında test et') } 10
        Check 'The loaded test ends' { Enabled 'Yük altında test et' } 420
        Shot 'ping-loaded'
        Press 'Ayarları geri al'
        Check 'Undoing ends' { Enabled 'Hızlı ölçüm' } 60
        if (-not (Is-On $name)) { Flip $name; Check 'It is on again' { Setting 'LowLatencyMode' } 30; Check 'It settles again' { Enabled 'Hızlı ölçüm' } 420 }
        Check 'Sites still open' { Opens 'https://example.com' } 30
        Choose 'Ölçüm hedefi' 'Özel'
        Write-In 'Sunucu adresi' 'udp://1.1.1.1:7777'
        Check 'A server of your own is saved' { (Setting 'Latency').TargetHost -eq '1.1.1.1' } -Tell { Setting 'Latency' | ConvertTo-Json -Compress }
        Choose 'Ölçüm hedefi' 'Çalışan'
        Press 'Yenile'
        Start-Sleep 3
        $items = @(Items 'Ölçülecek uygulama')
        Write-Host "programs offered: $($items.Count)"
        if ($items.Count) {
            $first = $items[0].Current.Name
            Choose 'Ölçülecek uygulama' ([regex]::Escape($first))
            Press 'Yenile'
            Check 'The chosen program stays chosen' { (Chosen 'Ölçülecek uygulama') -eq $first } 5 -Stays 5 -Tell { Chosen 'Ölçülecek uygulama' }
        }
        Choose 'Ölçüm hedefi' 'Genel'
        Flip $name
        Check 'It is off' { -not (Setting 'LowLatencyMode') } 60
        Check 'The switch stays off' { -not (Is-On $name) } 60 -Stays 4
    }

    Part 'tray' {
        Stop-App; Set-Settings $quiet; Start-App
        [void][Win]::PostMessageW($script:window, 0x10, [IntPtr]::Zero, [IntPtr]::Zero)
        Check 'Closing hides the window' { -not [Win]::IsWindowVisible($script:window) }
        Check 'The app goes on' { Windows-Of-App } -Stays 3
        $was = (Windows-Of-App).Id
        Start-App
        Check 'Starting it again brings the window back' { [Win]::IsWindowVisible($script:window) }
        Check 'And no second copy' { -not (Compare-Object $was (Windows-Of-App).Id) } 10 -Tell { "$was -> $((Windows-Of-App).Id)" }
        Page 'Ayarlar'; Flip 'Pencereyi kapatınca arka planda çalışmaya devam et'
        Check 'Saved' { -not (Setting 'MinimiseToTrayOnClose') }
        [void][Win]::PostMessageW($script:window, 0x10, [IntPtr]::Zero, [IntPtr]::Zero)
        Check 'Now closing ends it' { -not (Windows-Of-App) } 30 -Tell { Windows-Of-App | ForEach-Object Id }
        Set-Settings ($quiet + @{ StartMinimised = $true })
        Open-App '--autostart'
        Start-Sleep 12
        $found = [Win]::FindWindowW([NullString]::Value, 'DPI Bypass')
        Check 'Started by Windows it stays out of sight' { (Windows-Of-App) -and -not ($found -ne [IntPtr]::Zero -and [Win]::IsWindowVisible($found)) } -Within 1
    }

    Part 'commands' {
        Stop-App; Set-Settings $quiet; Start-App
        foreach ($line in 'status', 'domains', 'strategies', 'isps', 'version', 'help',
            'enable', 'status', 'test', 'latency status', 'vodafone status', 'hotspot', 'disable', 'bilinmeyen') {
            Beat "command $line"
            $said = Join-Path $Out ('command-' + ($line -replace '\W+', '-') + '.txt')
            $process = Start-Process $App $line -PassThru -RedirectStandardOutput $said -WindowStyle Hidden
            $ended = $process.WaitForExit(90000)
            if (-not $ended) { $process | Stop-Process -Force }
            Write-Host "$($ended ? 'ok  ' : 'FAIL') command '$line' -> $($process.ExitCode): $((Get-Content $said -TotalCount 6 -ErrorAction Ignore) -join ' / ')"
            if (-not $ended) { $script:failed.Add("command $line") }
        }
        Check 'The name servers are back' { (Servers) -eq $before } 30 -Tell { Servers }
    }

    Part 'log' {
        Stop-App; Set-Settings $quiet; Start-App
        Page 'Günlük'
        Check 'It has lines' { (Items 'Günlük satırları').Count -gt 3 }
        Write-In 'Günlükte ara' 'Sürüm'
        Check 'The search narrows it' { $found = @(Items 'Günlük satırları'); $found.Count -ge 1 -and -not ($found | Where-Object { $_.Current.Name -notmatch 'sürüm' }) } 5 -Tell { (Items 'Günlük satırları').Count }
        Write-In 'Günlükte ara' ''
        Choose 'Günlük düzeyi süzgeci' 'hata'
        Check 'Only errors are left' { -not (@(Items 'Günlük satırları') | Where-Object { $_.Current.Name -match '\[[IDW]\]' }) } 5 -Tell { @(Items 'Günlük satırları')[0].Current.Name }
        Choose 'Günlük düzeyi süzgeci' 'Hepsi'
        Check 'All lines are back' { (Items 'Günlük satırları').Count -gt 3 }
        Set-Clipboard 'x'
        Press 'Kopyala'
        Check 'The lines can be copied' { @(Get-Clipboard).Count -gt 3 } 5 -Tell { Get-Clipboard }
        Press 'Tanı raporu kaydet'
        Check 'It asks where to save the report' { $script:report = Window-Called 'Tanı raporunu kaydet'; $script:report } 15
        $home1 = $script:window; $script:window = $script:report
        (New-Object -ComObject WScript.Shell).SendKeys('{ENTER}')
        Start-Sleep 1; $script:window = $home1
        Check 'The report is there' { Get-ChildItem ([Environment]::GetFolderPath('Desktop')) -Filter 'dpibypass-tani-*.zip' } 20 -Tell { Says 'rapor' }
        Check 'And it says so' { Says 'kaydedildi' } 5 -Tell { Says 'rapor|Rapor' }
        Press 'Görünümü temizle'
        Check 'It can be cleared' { @(Items 'Günlük satırları').Count -lt 4 }
    }

    Part 'shortcuts' {
        Stop-App; Set-Settings $quiet; Start-App
        foreach ($one in @(@('Açılmayan site listede yok: Site ekle', 'Siteler', 'Eklenecek alan adı', 'Edit'),
                @('Telefonumun internetini kullanıyorum: Modu göster', 'Ayarlar', "Vodafone Sınırsız Modu'nu etkinleştir", 'CheckBox'),
                @('Oyunda ping yüksek: Pingi düşür', 'Ayarlar', 'Ping optimizasyonu', 'CheckBox'))) {
            Page 'Durum'; Press $one[0]
            Check "'$($one[0])' goes to $($one[1])" { Shown-Page $one[1] } 5
            Check "And '$($one[2])' is in view" { On-Screen $one[2] $one[3] } 5 -Stays 2
        }
        Page 'Durum'
        $scope = (Root).FindAll('Descendants', [Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.Name -match '^Korunan: .*Değiştir$' } | Select-Object -First 1
        $scope.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Check 'What is protected can be changed from the first page' { Shown-Page 'Neler korunsun' } 5
        Page 'Ayarlar'
        foreach ($one in @(@('Ping düşürme', 'Ping optimizasyonu'), @('Vodafone Sınırsız Modu', "Vodafone Sınırsız Modu'nu etkinleştir"))) {
            Press $one[0]
            Check "The shortcut '$($one[0])' gets there" { On-Screen $one[1] 'CheckBox' } 5 -Stays 2
        }
        Press 'Tanıtımı yeniden göster'
        Check 'The tour is there' { Find 'Tanıtımı atla' 'Button' } 5
        Shot 'tour'
        Press 'İleri'
        Check 'It can go back' { Enabled 'Geri' } 5
        Press 'Geri'; Start-Sleep 1
        for ($card = 0; $card -lt 9 -and (Find 'İleri' 'Button'); $card++) { Press 'İleri'; Start-Sleep -Milliseconds 700 }
        Press 'Başla'
        Check 'It ends with the app' { (Find 'Durum' 'TabItem') -and -not (Find 'Tanıtımı atla' 'Button') } 8
        Check 'Leaving it starts nothing' { Page 'Durum'; Find 'Korumayı aç' 'Button' } 5
    }

    Part 'social' {
        Stop-App; Set-Settings $quiet; Start-App
        Page 'Yöntem'; Press 'Sosyal Erişim Deneyleri (Alpha)'
        $main = $script:window
        Check 'Its window comes' { Window-Called 'Sosyal Erişim Deneyleri' } 10
        $script:window = Window-Called 'Sosyal Erişim Deneyleri'
        Shot 'social'
        Check 'Off, nothing can be started' { -not (Find 'Başlat' 'Button') -and (Says '^Kapalı') } 3
        Flip 'Deneyleri aç'
        Check 'On, it can' { Enabled 'Başlat' } 10
        Press 'Başlat'
        Check 'Without a link it says what is missing' { Says 'bağlantısını yapıştır' } 5 -Stays 5 -Tell { Texts }
        Write-In 'İçeriğin bağlantısı' 'https://youtu.be/dQw4w9WgXcQ?si=a'
        Press 'Başlat'
        Check 'With nothing allowed it says so' { Says 'Denenecek bir şey seçilmedi' } 40 -Stays 4 -Tell { Texts }
        Flip 'Aşma yöntemini değiştirmeyi dene'
        Press 'Başlat'
        Check 'With protection off it says so' { Says 'Koruma kapalı' } 40 -Stays 4 -Tell { Texts }
        $script:window = $main; Connect
        Check 'It opens' { Is-Open } 60
        $script:window = Window-Called 'Sosyal Erişim Deneyleri'
        Press 'Başlat'
        Check 'It tries a method and asks' { Find 'Evet, açıldı' 'Button' } 60 -Tell { Texts }
        Shot 'social-asks'
        Press 'Hayır, sıradakini dene'
        Check 'It tries the next and asks again' { (Says 'Açıldı mı') -and (Enabled 'Evet, açıldı') } 60 -Tell { Texts }
        Press 'Evet, açıldı'
        Check 'It keeps what worked' { Says '^Açıldı\.' } 20 -Stays 3 -Tell { Texts }
        Press 'Durdur ve geri al'
        Check 'And can put it back' { Says 'önceki hâline' } 20 -Tell { Texts }
        [void][Win]::PostMessageW($script:window, 0x10, [IntPtr]::Zero, [IntPtr]::Zero)
        Check 'It closes' { -not (Window-Called 'Sosyal Erişim Deneyleri') } 15
        $script:window = $main
        Check 'And protection is still on' { Page 'Durum'; Is-Open } 5
    }

    Part 'update' {
        # The copy under test says it is older than what is released.
        Stop-App; Set-Settings $quiet; Start-App
        Page 'Ayarlar'; Press 'Güncellemeleri kontrol et'
        Check 'It finds the released version' { Find 'Şimdi değil' 'Button' } 40 -Tell { Says 'güncel|sürüm|Sürüm|kontrol' }
        Shot 'update'
        Press 'Şimdi değil'
        Check 'It can wait' { -not (Find 'Şimdi değil' 'Button') } 5 -Stays 4
        Press 'Güncellemeleri kontrol et'
        Check 'Asked again it offers again' { Find 'İndir ve kur' 'Button' } 40
        $was = (Get-Item $App).VersionInfo.FileVersion
        $old = (Windows-Of-App | Where-Object MainWindowHandle -eq $script:window).Id
        Press 'İndir ve kur'
        Check 'It downloads' { Find 'İndirmeyi iptal et' 'Button' } 10
        # A window opened by runas can never be given more rights, on this machine or any other,
        # so Setup starts and has to give up. ci-installer.ps1 covers the one that is allowed to.
        Check 'The app closes for Setup' { -not (Get-Process -Id $old -ErrorAction Ignore) } 120
        if ($AsAdministrator) {
            Check 'The released version is installed' { (Get-Item $App).VersionInfo.FileVersion -ne $was } 180
            Check 'Its settings are still there' { (Setting 'WelcomeCompleted') -and -not (Setting 'StartEngineOnLaunch') } 20
            # Up to this one, a release opened no window at all with these rights.
            if ([version] (Get-Item $App).VersionInfo.FileVersion -gt [version] '1.1.0.225') {
                Check 'And it opens again' { Window-Called 'DPI Bypass' } 120
            }
            return
        }
        Check 'Setup gave up, and the app is back' { $script:window = Window-Called 'DPI Bypass'; $script:window -and (Find 'Durum' 'TabItem') } 120
        Check 'Still the same version' { (Get-Item $App).VersionInfo.FileVersion -eq $was }
        Page 'Ayarlar'; Press 'Güncellemeleri kontrol et'
        Check 'It can be tried again' { Find 'İndir ve kur' 'Button' } 40
        Check 'And shows what is new' { Says 'Şunlar eklendi' }
        Shot 'updated'
        Check 'Its settings are still there' { (Setting 'WelcomeCompleted') -and -not (Setting 'StartEngineOnLaunch') }
    }

    # Only when asked for by name: an older release, asked about the newest one (release-check.yml).
    if ($Newest) {
        Part 'released' {
            # By itself, the way it reaches everybody: 1.1.0.225 hides what is on its pages from here.
            $settings = $quiet.Clone(); $settings.CheckForUpdates = $true
            Stop-App; Set-Settings $settings; Start-App
            if ((Get-Item $App).VersionInfo.FileVersion -eq $Newest) {
                Check 'It has nothing newer to offer' { -not (Find 'Şimdi değil' 'Button') } 3 -Stays 45
            } else {
                Check "It offers $Newest" { (Find 'Şimdi değil' 'Button') -and (Says ([regex]::Escape($Newest))) } 120 -Tell { Texts | Select-Object -Last 25 }
                Check 'And says what is new' { Says 'Şunlar eklendi' } 5
            }
            Shot 'released'
        }
    }

    Part 'removed' {
        Stop-App; Set-Settings $quiet; Start-App
        Connect
        Check 'It opens' { Is-Open } 60
        $remover = Get-ChildItem (Split-Path $App) -Filter 'unins*.exe' | Select-Object -First 1
        $process = Start-Process $remover.FullName '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -PassThru
        Check 'The uninstaller ends' { $process.HasExited } 240
        Check 'The app is gone' { -not (Test-Path $App) } 30
        Check 'Nothing is left running' { -not (Get-Process DpiBypass* -ErrorAction Ignore) } 30
        Check 'The name servers are back' { (Servers) -eq $before -and (Fixed-Servers) -eq $beforeFixed } 60 -Tell { "$(Servers) / $(Fixed-Servers)" }
        Check 'No task is left' { -not (Get-ScheduledTask -TaskName 'DpiBypass-*' -ErrorAction Ignore) } 10 -Tell { (Get-ScheduledTask 'DpiBypass-*').TaskName }
        Check 'No logon entry is left' { -not (Logon-Entry) }
        Check 'No driver is left' { -not (Get-Service WinDivert -ErrorAction Ignore) } 10
        Check 'Sites still open' { Opens 'https://example.com' } 30
    }
}
finally {
    Stop-App
    # Killing the app like that is a power cut: Windows would go on asking a resolver that is
    # gone, and this machine could not even tell GitHub that it is done.
    if ((Test-Path $App) -and (Servers) -match '127\.0\.0\.1') { Start-Process $App '--restore-dns' -Wait }
    $watcher | Stop-Process -Force -ErrorAction SilentlyContinue
    Get-ChildItem (Join-Path $state 'logs') -File -ErrorAction SilentlyContinue | Copy-Item -Destination $Out
    Write-Host "== $($script:failed.Count) failed"
    $script:failed | ForEach-Object { Write-Host "   $_" }
}
exit [Math]::Min(1, $script:failed.Count)
