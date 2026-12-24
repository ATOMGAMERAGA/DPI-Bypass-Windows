# Runs beside functions-live.ps1. When this machine can no longer reach the outside, or the
# other script stands still, it writes down what the machine looked like at that moment,
# takes the app away and writes down whether that brought the connection back.
param(
    [Parameter(Mandatory)] [int] $Watched,
    [Parameter(Mandatory)] [string] $Beat,
    [Parameter(Mandatory)] [string] $Out
)

$log = Join-Path $Out 'watch.txt'
function Note([string] $Text) { Add-Content $log ('{0:HH:mm:ss} {1}' -f [DateTime]::UtcNow, $Text) }

# '' when a new secure connection can be made, or the step that could not be done.
function Reach([string] $Name) {
    $step = 'name'
    $client = [Net.Sockets.TcpClient]::new()
    try {
        $address = [Net.Dns]::GetHostAddressesAsync($Name, 'InterNetwork')
        if (-not $address.Wait(6000)) { return 'name: no answer' }
        $step = 'connect'
        if (-not $client.ConnectAsync($address.Result[0], 443).Wait(6000)) { return 'connect: no answer' }
        $step = 'secure'
        $secure = [Net.Security.SslStream]::new($client.GetStream())
        if (-not $secure.AuthenticateAsClientAsync($Name).Wait(8000)) { return 'secure: no answer' }
        return ''
    } catch { return "${step}: $($_.Exception.GetBaseException().Message)" } finally { $client.Dispose() }
}

function State([string] $Why) {
    Note "=== $Why. The step was: $(Get-Content $Beat -ErrorAction Ignore)"
    Note (Get-Process DpiBypass* -ErrorAction Ignore | ForEach-Object {
        "$($_.ProcessName) $($_.Id) since $($_.StartTime.ToUniversalTime().ToString('HH:mm:ss')) cpu $([int]$_.CPU) s threads $($_.Threads.Count) answers $($_.Responding)" } | Out-String)
    foreach ($command in 'sc.exe query WinDivert', 'ipconfig.exe /all', 'route.exe print -4', 'netstat.exe -ano') { Note "$command`n$(Invoke-Expression $command | Out-String)" }
    foreach ($name in 'api.github.com', 'example.com', 'discord.com') { Note "${name}: $((Reach $name) ? (Reach $name) : 'fine')" }
    Get-ChildItem (Join-Path $env:ProgramData 'DPI Bypass') -Recurse -File -ErrorAction Ignore | Where-Object Extension -in '.log', '.json' |
        ForEach-Object { Copy-Item $_.FullName (Join-Path $Out "watch-$($_.Name)") -ErrorAction Ignore }
}

function Take-Away {
    Get-Process DpiBypass* -ErrorAction Ignore | Stop-Process -Force -ErrorAction Ignore
    Start-Sleep 5
    Note "left running: $((Get-Process DpiBypass* -ErrorAction Ignore).Id -join ',')"
    Note "without the app: $((Reach 'api.github.com') ? (Reach 'api.github.com') : 'fine')"
    sc.exe stop WinDivert | Out-Null
    Set-DnsClientServerAddress -InterfaceIndex (Get-NetAdapter -Physical | Where-Object Status -eq 'Up').ifIndex -ResetServerAddresses -ErrorAction Ignore
    Start-Sleep 5
    Note "without its driver and name server: $((Reach 'api.github.com') ? (Reach 'api.github.com') : 'fine')"
}

$lastFine = [DateTime]::UtcNow
$was = ''
while (Get-Process -Id $Watched -ErrorAction Ignore) {
    $said = Reach 'api.github.com'
    if ($said -ne $was) { Note "$($said ? $said : 'fine') [$(Get-Content $Beat -ErrorAction Ignore)]"; $was = $said }
    if (-not $said) { $lastFine = [DateTime]::UtcNow }

    $silent = [DateTime]::UtcNow - $lastFine
    $still = [DateTime]::UtcNow - (Get-Item $Beat).LastWriteTimeUtc
    if ($silent.TotalSeconds -gt 100 -or $still.TotalSeconds -gt 240) {
        State ($silent.TotalSeconds -gt 100 ? "nothing outside answered for $([int]$silent.TotalSeconds) s" : "the script stood still for $([int]$still.TotalSeconds) s")
        Take-Away
        Stop-Process -Id $Watched -Force
        return
    }

    Start-Sleep 5
}
