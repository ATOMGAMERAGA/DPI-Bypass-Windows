<#
.SYNOPSIS
    Puts a published build of the app into the package the Microsoft Store takes.

.DESCRIPTION
    The Store signs an MSIX itself, so the package made here is not signed. The three
    identity values are the ones Partner Center shows under Product identity; without them
    the package is a trial that installs on a test machine and that the Store refuses.

    What the package leaves out, on purpose:
      * DpiBypass.Updater.exe - a Store app is updated by the Store and by nothing else.
      * browser-companion     - it installs a browser add-on by hand, outside the package.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Publish,
    [Parameter(Mandatory)] [string] $Out,
    # major.minor.build of the release. The Store keeps the fourth number for itself.
    [Parameter(Mandatory)] [string] $Version,
    [string] $IdentityName = 'Atom.DPIBypass.Trial',
    [string] $Publisher = 'CN=DPI Bypass store trial',
    [string] $PublisherDisplayName = 'Atom',
    [string] $DisplayName = 'DPI Bypass',
    [string] $Description = "Derin paket denetimi yüzünden açılmayan sitelere bağlanmak için. WinDivert ağ sürücüsünü kullanır."
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$parts = $Version.Split('.')
if ($parts.Count -lt 3) { throw "The version needs three numbers: $Version" }
$packageVersion = '{0}.{1}.{2}.0' -f $parts[0], $parts[1], $parts[2]

function Find-Tool([string] $Name) {
    $found = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\$Name" -ErrorAction SilentlyContinue |
        Sort-Object { [version]$_.Directory.Parent.Name } | Select-Object -Last 1
    if (-not $found) { throw "$Name was not found; the Windows SDK has to be installed." }
    $found.FullName
}

New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path
$layout = Join-Path $Out 'layout'
if (Test-Path $layout) { throw "$layout is already there; use an empty folder." }
New-Item -ItemType Directory $layout | Out-Null
Copy-Item (Join-Path $Publish '*') $layout -Recurse

foreach ($left in 'DpiBypass.Updater.exe', 'browser-companion') {
    $path = Join-Path $layout $left
    if (Test-Path $path) { Remove-Item $path -Recurse -Force }
}

foreach ($name in 'DpiBypass.exe', 'DpiBypass.Recovery.exe', 'DpiBypass.Native.dll', 'WinDivert.dll', 'WinDivert64.sys') {
    if (-not (Test-Path (Join-Path $layout $name))) { throw "The build has no $name." }
}

# --- pictures -------------------------------------------------------------------------
Add-Type -AssemblyName System.Drawing
$images = Join-Path $layout 'Images'
New-Item -ItemType Directory $images | Out-Null
$source = [System.Drawing.Image]::FromFile((Resolve-Path (Join-Path $PSScriptRoot '..\assets\logo\dpibypass-1024.png')).Path)

function Save-Picture([string] $Name, [int] $Width, [int] $Height, [double] $Fill) {
    $bitmap = New-Object System.Drawing.Bitmap $Width, $Height, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $canvas = [System.Drawing.Graphics]::FromImage($bitmap)
    $canvas.InterpolationMode = 'HighQualityBicubic'
    $canvas.PixelOffsetMode = 'HighQuality'
    $canvas.Clear([System.Drawing.Color]::Transparent)
    $side = [int]([Math]::Min($Width, $Height) * $Fill)
    $canvas.DrawImage($source, [int](($Width - $side) / 2), [int](($Height - $side) / 2), $side, $side)
    $canvas.Dispose()
    $bitmap.Save((Join-Path $images $Name), [System.Drawing.Imaging.ImageFormat]::Png)
    $bitmap.Dispose()
}

foreach ($scale in 100, 200, 400) {
    $by = $scale / 100
    Save-Picture "StoreLogo.scale-$scale.png" (50 * $by) (50 * $by) 1
    Save-Picture "Square44x44Logo.scale-$scale.png" (44 * $by) (44 * $by) 1
    Save-Picture "Square71x71Logo.scale-$scale.png" (71 * $by) (71 * $by) 0.72
    Save-Picture "Square150x150Logo.scale-$scale.png" (150 * $by) (150 * $by) 0.6
    Save-Picture "Wide310x150Logo.scale-$scale.png" (310 * $by) (150 * $by) 0.6
}
# The taskbar and the Start list, without a coloured plate behind them.
foreach ($size in 16, 24, 32, 48, 256) {
    Save-Picture "Square44x44Logo.targetsize-$size.png" $size $size 1
    Save-Picture "Square44x44Logo.targetsize-${size}_altform-unplated.png" $size $size 1
}
$source.Dispose()

# --- manifest -------------------------------------------------------------------------
$manifest = Get-Content (Join-Path $PSScriptRoot 'AppxManifest.template.xml') -Raw -Encoding utf8
foreach ($pair in @{
        IdentityName = $IdentityName; Publisher = $Publisher; Version = $packageVersion
        DisplayName = $DisplayName; PublisherDisplayName = $PublisherDisplayName; Description = $Description
    }.GetEnumerator()) {
    $manifest = $manifest.Replace("{{$($pair.Key)}}", [Security.SecurityElement]::Escape($pair.Value))
}
if ($manifest -match '\{\{') { throw 'Something in the manifest was not filled in.' }
[IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $manifest, (New-Object Text.UTF8Encoding $false))

# --- package --------------------------------------------------------------------------
$makepri = Find-Tool 'makepri.exe'
$makeappx = Find-Tool 'makeappx.exe'
$config = Join-Path $Out 'priconfig.xml'
& $makepri createconfig /cf $config /dq tr-TR /pv 10.0.0 /o | Out-Null
if ($LASTEXITCODE) { throw 'makepri createconfig failed' }
# One file for every size, or makepri splits them into packs that only a bundle uses.
[xml] $settings = Get-Content $config
$packaging = $settings.SelectSingleNode('/resources/packaging')
if ($packaging) { [void] $packaging.ParentNode.RemoveChild($packaging) }
$settings.Save($config)
& $makepri new /pr $layout /cf $config /mn (Join-Path $layout 'AppxManifest.xml') /of (Join-Path $layout 'resources.pri') /o | Out-Null
if ($LASTEXITCODE) { throw 'makepri new failed' }

$package = Join-Path $Out "DpiBypass-Store-$packageVersion.msix"
& $makeappx pack /d $layout /p $package /o | Select-Object -Last 3
if ($LASTEXITCODE) { throw 'makeappx pack failed' }

$sum = (Get-FileHash $package -Algorithm SHA256).Hash.ToLower()
Write-Host "$package"
Write-Host "sha256 $sum"
