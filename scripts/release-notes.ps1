<#
.SYNOPSIS
    Reads YENILIKLER.md, and writes the update.json the app looks for.

.DESCRIPTION
    Without -Setup it returns the lines of one section, for the release page. With it, it
    writes the description of the release: the version, what is new, and the size and
    hash the app checks the setup against before running it.
#>
param(
    [string] $Notes = (Join-Path $PSScriptRoot '../YENILIKLER.md'),
    [string] $Section = 'Bu sürümde',
    [string] $Setup,
    [string] $Version,
    [string] $Output
)

$ErrorActionPreference = 'Stop'

$inside = $false
$lines = @(foreach ($line in Get-Content -LiteralPath $Notes -Encoding utf8) {
    if ($line -match '^##\s+(.+?)\s*$') { $inside = $Matches[1] -eq $Section }
    elseif ($inside -and $line -match '^-\s+(.+?)\s*$') { $Matches[1] }
})

if ($lines.Count -eq 0) { throw "$Notes has nothing under '$Section'." }
if (-not $Setup) { return $lines }

# The app shows no more than this, and a user who is asked a question reads less.
if ($lines.Count -gt 8) { throw "'$Section' has $($lines.Count) lines; the app shows 8." }
foreach ($line in $lines) {
    if ($line.Length -gt 200) { throw "Too long for the update window: $line" }
    if ($line -match '`|\*\*|\]\(') { throw "The update window shows plain text, not markdown: $line" }
}
if ($Version -notmatch '^\d+\.\d+\.\d+\.\d+$') { throw "Not a release version: '$Version'" }

$json = [ordered]@{
    version = $Version
    size    = (Get-Item -LiteralPath $Setup).Length
    sha256  = (Get-FileHash -LiteralPath $Setup -Algorithm SHA256).Hash.ToLowerInvariant()
    notes   = $lines
} | ConvertTo-Json
[IO.File]::WriteAllText($Output, $json)
