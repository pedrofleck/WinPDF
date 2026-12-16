<#
.SYNOPSIS
    Builds and bundles WinPDF as an MSIX / .msixbundle package for local sideload testing or Microsoft Store upload.
.DESCRIPTION
    Reads <Version> from Directory.Build.props (when -Version is not passed), converts SemVer
    (e.g. 0.6.4-beta) to the 4-part Microsoft Store MSIX format (0.6.4.0), validates Package.appxmanifest
    and required Store visual assets under src\WinPDF\Assets\Store\, publishes x64 and ARM64 .msix
    packages via -p:BuildMsix=true, and bundles them into artifacts\msix\WinPDF-<version>.msixbundle
    using makeappx.exe.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Version = '',
    [string[]]$Platforms = @('x64', 'ARM64'),
    [switch]$DevSign,
    [switch]$ForStore
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path "$PSScriptRoot\..").Path

if ($DevSign -and $ForStore) {
    throw "Cannot combine -DevSign and -ForStore. Microsoft Store packages must be uploaded unsigned."
}

# 1. Resolve version from Directory.Build.props and convert to 4-part MSIX version (Major.Minor.Patch.0)
if ([string]::IsNullOrWhiteSpace($Version)) {
    $propsPath = Join-Path $repoRoot 'Directory.Build.props'
    if (Test-Path $propsPath) {
        [xml]$propsXml = Get-Content $propsPath -Raw
        $Version = ($propsXml.Project.PropertyGroup.Version | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -First 1).Trim()
    }
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw "Could not resolve <Version> from Directory.Build.props. Pass -Version explicitly."
    }
}

$cleanVersion = $Version.TrimStart('v')
if ($cleanVersion -notmatch '^(\d+)\.(\d+)\.(\d+)(?:-[0-9A-Za-z.-]+)?$') {
    throw "Version '$cleanVersion' is not valid SemVer (expected Major.Minor.Patch[-prerelease])."
}
$msixVersion = "$($Matches[1]).$($Matches[2]).$($Matches[3]).0"
Write-Host "Preparing MSIX bundle for WinPDF $cleanVersion -> MSIX version $msixVersion ($Configuration)..." -ForegroundColor Cyan

# 2. Validate Package.appxmanifest and Store visual assets
$projectDir = Join-Path $repoRoot 'src\WinPDF'
$projectPath = Join-Path $projectDir 'WinPDF.csproj'
$manifestPath = Join-Path $projectDir 'Package.appxmanifest'
if (-not (Test-Path $manifestPath)) {
    throw "Package.appxmanifest not found at $manifestPath"
}

[xml]$manifestXml = Get-Content $manifestPath -Raw
$identityName = $manifestXml.Package.Identity.Name
$identityPublisher = $manifestXml.Package.Identity.Publisher
$publisherDisplayName = $manifestXml.Package.Properties.PublisherDisplayName

if ($ForStore) {
    if ($identityName -match 'TODO' -or $identityPublisher -match 'TODO' -or $publisherDisplayName -match 'TODO') {
        throw "Package.appxmanifest still contains TODO Partner Center placeholders. Update Identity/@Name, Identity/@Publisher, and Properties/PublisherDisplayName before building with -ForStore."
    }
}

$requiredAssets = @(
    'Assets\Store\StoreLogo.png',
    'Assets\Store\Square44x44Logo.png',
    'Assets\Store\Square150x150Logo.png',
    'Assets\Store\SplashScreen.png',
    'Assets\Store\PdfFileLogo.png'
)
$missingAssets = @()
foreach ($relAsset in $requiredAssets) {
    $assetFullPath = Join-Path $projectDir $relAsset
    if (-not (Test-Path $assetFullPath)) {
        $missingAssets += $relAsset
    }
}

if ($missingAssets.Count -gt 0) {
    Write-Host "Missing Store visual assets in src\WinPDF\:" -ForegroundColor Yellow
    foreach ($m in $missingAssets) {
        Write-Host "  - $m" -ForegroundColor Yellow
    }
    throw "Create the Store iconography/assets listed above before running Package-Msix.ps1."
}

# 3. Locate Windows SDK tools (makeappx.exe and optionally signtool.exe)
$kitsBinRoot = "${env:ProgramFiles(x86)}\Windows Kits\10\bin"
$makeAppxExe = Get-ChildItem $kitsBinRoot -Filter 'makeappx.exe' -Recurse -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -match '\\x64\\' } |
    Sort-Object FullName -Descending |
    Select-Object -First 1 -ExpandProperty FullName
if (-not $makeAppxExe) {
    throw "makeappx.exe not found under '$kitsBinRoot'. Install the Windows 10/11 SDK."
}

$signToolExe = $null
if ($DevSign) {
    $signToolExe = Get-ChildItem $kitsBinRoot -Filter 'signtool.exe' -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } |
        Sort-Object FullName -Descending |
        Select-Object -First 1 -ExpandProperty FullName
    if (-not $signToolExe) {
        throw "signtool.exe not found under '$kitsBinRoot'. Install the Windows 10/11 SDK."
    }
}

# 4. Sync Package.appxmanifest Identity/@Version temporarily or persistently to $msixVersion
$originalManifestText = Get-Content $manifestPath -Raw
$manifestXml.Package.Identity.Version = $msixVersion
$manifestXml.Save($manifestPath)

$msixRootDir = Join-Path $repoRoot 'artifacts\msix'
$stagingDir = Join-Path $msixRootDir 'staging'
if (Test-Path $stagingDir) {
    Remove-Item -Recurse -Force $stagingDir
}
New-Item -ItemType Directory -Force -Path $stagingDir | Out-Null

try {
    foreach ($plat in $Platforms) {
        Write-Host "Publishing MSIX package for $plat ($Configuration)..." -ForegroundColor Cyan
        $platOutDir = Join-Path $msixRootDir "out-$plat"
        if (Test-Path $platOutDir) {
            Remove-Item -Recurse -Force $platOutDir
        }

        & dotnet publish $projectPath `
            -c $Configuration `
            -p:Platform=$plat `
            -p:BuildMsix=true `
            -p:AppxBundle=Never `
            -p:UapAppxPackageBuildMode=StoreUpload `
            -p:AppxPackageDir="$platOutDir\" `
            --self-contained true

        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish (MSIX, $plat) failed with exit code $LASTEXITCODE"
        }

        $generatedMsix = Get-ChildItem $platOutDir -Filter '*.msix' -Recurse | Select-Object -First 1
        if (-not $generatedMsix) {
            throw "No .msix file was produced for $plat under $platOutDir"
        }

        $destMsix = Join-Path $stagingDir "WinPDF-$msixVersion-$plat.msix"
        Copy-Item $generatedMsix.FullName $destMsix -Force
        Write-Host "  Staged: $destMsix" -ForegroundColor Green
    }

    # 5. Bundle x64 + ARM64 .msix files into a single .msixbundle
    $bundlePath = Join-Path $msixRootDir "WinPDF-$msixVersion.msixbundle"
    if (Test-Path $bundlePath) {
        Remove-Item -Force $bundlePath
    }

    Write-Host "Creating .msixbundle at $bundlePath..." -ForegroundColor Cyan
    & $makeAppxExe bundle /d $stagingDir /p $bundlePath /o
    if ($LASTEXITCODE -ne 0) {
        throw "makeappx.exe bundle failed with exit code $LASTEXITCODE"
    }

    # 6. Optional local self-signing for sideload testing (-DevSign)
    if ($DevSign) {
        $certSubject = $identityPublisher
        $cert = Get-ChildItem Cert:\CurrentUser\My |
            Where-Object { $_.Subject -eq $certSubject -and $_.EnhancedKeyUsageList.ObjectId -contains '1.3.6.1.5.5.7.3.3' } |
            Sort-Object NotAfter -Descending |
            Select-Object -First 1

        if (-not $cert) {
            Write-Host "Creating local self-signed Code Signing certificate for '$certSubject'..." -ForegroundColor Cyan
            $cert = New-SelfSignedCertificate `
                -Type Custom `
                -Subject $certSubject `
                -KeyUsage DigitalSignature `
                -FriendlyName "WinPDF Dev Sideload" `
                -CertStoreLocation "Cert:\CurrentUser\My" `
                -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")
        }

        Write-Host "Signing $bundlePath with thumbprint $($cert.Thumbprint)..." -ForegroundColor Cyan
        & $signToolExe sign /fd SHA256 /sha1 $cert.Thumbprint $bundlePath
        if ($LASTEXITCODE -ne 0) {
            throw "signtool.exe failed with exit code $LASTEXITCODE"
        }
        Write-Host "Signed .msixbundle ready for local sideload testing." -ForegroundColor Green
        Write-Host "Tip: Trust the dev certificate in Cert:\CurrentUser\Root if Windows prompts during sideload." -ForegroundColor Gray
    }
    else {
        Write-Host "Unsigned .msixbundle ready for Microsoft Store upload: $bundlePath" -ForegroundColor Green
    }
}
catch {
    # Restore original manifest on failure so dirty edits aren't left behind
    Set-Content -Path $manifestPath -Value $originalManifestText -Encoding UTF8 -NoNewline
    throw
}
