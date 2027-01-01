<#
.SYNOPSIS
    Runs the Windows App Certification Kit on the package and lists what it says.
#>
param([Parameter(Mandatory)] [string] $Package)
$ErrorActionPreference = 'Stop'
$kit = "${env:ProgramFiles(x86)}\Windows Kits\10\App Certification Kit\appcert.exe"
if (-not (Test-Path $kit)) { throw 'The Windows App Certification Kit is not on this machine.' }
$signtool = (Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\signtool.exe" | Sort-Object { [version]$_.Directory.Parent.Name } | Select-Object -Last 1).FullName
$identity = Get-Content "$PSScriptRoot\identity.json" -Raw -Encoding utf8 | ConvertFrom-Json

# What is really inside, against what Partner Center shows.
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($Package)
$reader = New-Object IO.StreamReader ($archive.GetEntry('AppxManifest.xml').Open())
[xml] $manifest = $reader.ReadToEnd(); $reader.Dispose()
if ($archive.GetEntry('AppxSignature.p7x')) { throw 'The package is signed; the Store signs it itself.' }
$archive.Dispose()
foreach ($pair in @(
        @('Identity/Name', $manifest.Package.Identity.Name, $identity.IdentityName),
        @('Identity/Publisher', $manifest.Package.Identity.Publisher, $identity.Publisher),
        @('Properties/PublisherDisplayName', $manifest.Package.Properties.PublisherDisplayName, $identity.PublisherDisplayName),
        @('Properties/DisplayName', $manifest.Package.Properties.DisplayName, $identity.DisplayName))) {
    Write-Host "manifest $($pair[0]) = $($pair[1])"
    if ($pair[1] -cne $pair[2]) { throw "$($pair[0]) is not what Partner Center shows: $($pair[2])" }
}
Write-Host "manifest version = $($manifest.Package.Identity.Version), $($manifest.Package.Identity.ProcessorArchitecture), sha256 $((Get-FileHash $Package).Hash.ToLower()), $((Get-Item $Package).Length) bytes"

$certificate = New-SelfSignedCertificate -Type Custom -Subject $identity.Publisher -KeyUsage DigitalSignature -CertStoreLocation Cert:\CurrentUser\My -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
Export-Certificate -Cert $certificate -FilePath "$env:RUNNER_TEMP\trial.cer" | Out-Null
certutil.exe -f -addstore Root "$env:RUNNER_TEMP\trial.cer" | Out-Null
$signed = "$env:RUNNER_TEMP\trial.msix"; $report = "$env:RUNNER_TEMP\report.xml"
Copy-Item $Package $signed
& $signtool sign /fd SHA256 /sha1 $certificate.Thumbprint $signed | Select-Object -Last 2
& $kit reset | Out-Null
& $kit test -appxpackagepath $signed -reportoutputpath $report | Select-Object -Last 5
if (-not (Test-Path $report)) { throw 'The kit made no report.' }
[xml] $told = Get-Content $report
Write-Host "overall: $($told.REPORT.OVERALL_RESULT)"
foreach ($test in $told.SelectNodes('//TEST')) {
    $result = $test.RESULT.InnerText.Trim()
    Write-Host ('{0,-8} {1} {2}' -f $result, $test.NAME, $(if ($test.OPTIONAL -eq 'TRUE') { '(optional)' }))
    if ($result -ne 'PASS') { foreach ($message in $test.SelectNodes('MESSAGES/MESSAGE')) { Write-Host "         $($message.TEXT)" } }
}
