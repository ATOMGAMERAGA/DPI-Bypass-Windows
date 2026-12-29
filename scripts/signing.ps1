<#
    Takes this project's own files out for signing, and puts them back signed.

    Which files those are is said once, in the .signpath configuration that the signing
    service uses too. Taking them out runs in every build, signed or not, so a new file or a
    missing version is found long before a release waits for it.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Out', 'Back')][string]$Direction,
    [Parameter(Mandatory)][ValidateSet('app-files', 'setup')][string]$Configuration,
    # Where the files live, and the folder they are signed in.
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][string]$Signing,
    [Parameter(Mandatory)][string]$Version,
    # For a release: Windows has to trust the signature, not only find one.
    [switch]$RequireTrusted
)

$ErrorActionPreference = 'Stop'

[xml]$xml = Get-Content (Join-Path $PSScriptRoot "../.signpath/$Configuration.xml") -Raw
$names = @($xml.'artifact-configuration'.'zip-file'.'pe-file' | ForEach-Object { $_.path })
if ($names.Count -eq 0) { throw "$Configuration.xml names no files." }

function Get-SourceName([string]$Name) {
    if ($Name -eq 'DpiBypass-Setup.exe') { "DpiBypass-Setup-$Version.exe" } else { $Name }
}

if ($Direction -eq 'Out') {
    $root = (Resolve-Path $Source).Path
    $ours = @(Get-ChildItem $root -Recurse -File -Include 'DpiBypass*.exe', 'DpiBypass*.dll' |
        ForEach-Object { [IO.Path]::GetRelativePath($root, $_.FullName).Replace('\', '/') })
    $difference = Compare-Object @($names | ForEach-Object { Get-SourceName $_ }) $ours
    if ($difference) {
        throw "$Configuration.xml and the build disagree about: $($difference.InputObject -join ', ')"
    }

    foreach ($name in $names) {
        $file = Join-Path $root (Get-SourceName $name)
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($file)
        if ("$($info.ProductName)".Trim() -ne 'DPI Bypass' -or "$($info.ProductVersion)".Trim() -ne $Version) {
            throw "$name calls itself '$($info.ProductName)' '$($info.ProductVersion)', not 'DPI Bypass' '$Version'."
        }

        $target = Join-Path $Signing $name
        New-Item -ItemType Directory -Path (Split-Path $target) -Force | Out-Null
        Copy-Item $file $target -Force
        Write-Host "$name · $($info.FileDescription.Trim()) · $($info.CompanyName.Trim())"
    }
    return
}

foreach ($name in $names) {
    $signed = Join-Path $Signing $name
    $signature = Get-AuthenticodeSignature $signed
    # A trial run uses a certificate no computer trusts, so only a release asks for trust. A
    # file that is unsigned, or was changed after it was signed, is never put back.
    if (-not $signature.SignerCertificate -or $signature.Status -in 'NotSigned', 'HashMismatch') {
        throw "$name came back without a usable signature: $($signature.Status)"
    }
    if ($RequireTrusted -and $signature.Status -ne 'Valid') {
        throw "$name is signed, but Windows does not trust it: $($signature.Status) · $($signature.SignerCertificate.Subject)"
    }

    Copy-Item $signed (Join-Path $Source (Get-SourceName $name)) -Force
    Write-Host "$name · $($signature.Status) · $($signature.SignerCertificate.Subject)"
}
