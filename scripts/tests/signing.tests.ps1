# What comes back from the signing service: a release must never go out with a signature
# Windows does not trust, while a trial run has to accept exactly that.
$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot '../signing.ps1'
$folder = Join-Path ([IO.Path]::GetTempPath()) "signing-$([guid]::NewGuid().ToString('N'))"
$source = Join-Path $folder 'source'
$signing = Join-Path $folder 'signing'
New-Item -ItemType Directory -Path $source, $signing | Out-Null
$returned = Join-Path $signing 'DpiBypass-Setup.exe'
$placed = Join-Path $source 'DpiBypass-Setup-1.2.3.4.exe'
$certificate = $null
$failures = 0

function Check([bool] $ok, [string] $what) {
    if ($ok) { Write-Host "ok    $what" } else { Write-Host "FAIL  $what"; $script:failures++ }
}

function PutBack([bool] $trusted) {
    Remove-Item $placed -ErrorAction SilentlyContinue
    try {
        & $script -Direction Back -Configuration setup -Source $source -Signing $signing `
                  -Version '1.2.3.4' -RequireTrusted:$trusted | Out-Null
    }
    catch { Write-Host "      $($_.Exception.Message)" }
    Test-Path $placed
}

try {
    # Signed by Microsoft inside the file itself, so a copy of it is still trusted.
    Copy-Item (Get-Process -Id $PID).Path $returned
    Check ((Get-AuthenticodeSignature $returned).Status -eq 'Valid') 'the trusted sample is trusted'
    Check (PutBack $true) 'a trusted signature is accepted for a release'

    Remove-Item $returned
    Add-Type -TypeDefinition 'public class SigningSample { }' -OutputAssembly $returned -OutputType Library
    Check (-not (PutBack $false)) 'an unsigned file is refused in a trial run'
    Check (-not (PutBack $true)) 'an unsigned file is refused for a release'

    $certificate = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=DPI Bypass signing test' `
                                             -CertStoreLocation Cert:\CurrentUser\My
    Set-AuthenticodeSignature -FilePath $returned -Certificate $certificate -HashAlgorithm SHA256 | Out-Null
    Check ($null -ne (Get-AuthenticodeSignature $returned).SignerCertificate) 'the untrusted sample is signed'
    Check (PutBack $false) 'an untrusted signature is accepted in a trial run'
    Check (-not (PutBack $true)) 'an untrusted signature is refused for a release'
}
finally {
    if ($certificate) { Remove-Item "Cert:\CurrentUser\My\$($certificate.Thumbprint)" }
    Remove-Item $folder -Recurse -Force
}

if ($failures -gt 0) { Write-Host "$failures failed"; exit 1 }
exit 0
