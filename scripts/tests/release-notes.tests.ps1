# The file the app reads to learn about a new version, made from the real notes: a line too
# many or a stray backtick has to stop the build, not reach everybody's screen.
$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot '../release-notes.ps1'
$folder = Join-Path ([IO.Path]::GetTempPath()) "release-notes-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $folder | Out-Null
$failures = 0

function Check([bool] $ok, [string] $what) {
    if ($ok) { Write-Host "ok    $what" } else { Write-Host "FAIL  $what"; $script:failures++ }
}

try {
    $setup = Join-Path $folder 'setup.exe'
    $output = Join-Path $folder 'update.json'
    [IO.File]::WriteAllText($setup, 'abc')
    & $script -Setup $setup -Version '1.1.0.210' -Output $output
    $bytes = [IO.File]::ReadAllBytes($output)
    $update = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json

    Check ($bytes[0] -eq [byte][char]'{') 'the file starts with the text itself, not with a byte order mark'
    Check ($update.version -eq '1.1.0.210') 'the version is the release'
    Check ($update.size -eq 3) 'the size is the setup'
    Check ($update.sha256 -ceq 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad') 'the hash is the setup, in lower case'
    Check ($update.notes.Count -ge 1 -and $update.notes[0] -match 'ı|ş|ğ|ü|ö|ç') 'the notes are there with their letters'
    Check (@(& $script -Section 'Neler yapar').Count -gt 3) 'the release page has its longer list'

    function Refuses([string] $body, [string] $version, [string] $what) {
        $notes = Join-Path $folder 'notes.md'
        [IO.File]::WriteAllText($notes, $body)
        $refused = $false
        try { & $script -Notes $notes -Setup $setup -Version $version -Output (Join-Path $folder 'bad.json') } catch { $refused = $true }
        Check ($refused -and -not (Test-Path (Join-Path $folder 'bad.json'))) $what
    }

    $head = "## Bu sürümde`n"
    Refuses "# Boş" '1.1.0.1' 'no notes at all are refused'
    Refuses "$head`n## Neler yapar`n- bir" '1.1.0.1' 'another section does not stand in'
    Refuses ($head + ("- x`n" * 9)) '1.1.0.1' 'more than the window shows is refused'
    Refuses ($head + '- ' + ('x' * 201)) '1.1.0.1' 'a line that is too long is refused'
    Refuses ($head + '- `kod`') '1.1.0.1' 'markdown is refused'
    Refuses ($head + '- x') '1.1.0' 'a version without a build number is refused'
}
finally {
    Remove-Item $folder -Recurse -Force
}

if ($failures -gt 0) { Write-Host "$failures failed"; exit 1 }
exit 0
