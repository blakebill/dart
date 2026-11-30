param(
    [string]$Version = "",
    [switch]$NativeAot,
    [switch]$CoreClr,
    [switch]$SkipTests,
    [switch]$SkipFetchCore,
    [switch]$IncludeMihomo,
    [switch]$PortableOnly,
    [switch]$SkipDeltaDownload,
    [string]$PreviousReleaseRepo = "https://github.com/blakebill/dart",
    [string]$GitHubToken = ""
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$useNativeAot = -not $CoreClr
$RepoRoot = Split-Path -Parent $PSScriptRoot
$PublishDir = Join-Path $RepoRoot "publish\Dart"
$ReleaseDir = Join-Path $RepoRoot "release"
$BinDir = Join-Path $RepoRoot "bin"
$MihomoExe = Join-Path $BinDir "mihomo\mihomo.exe"
$FletchExe = Join-Path $BinDir "fletch\fletch.exe"
$FletchFgd = Join-Path $BinDir "fletch\fletch.fgd"
$IconPath = Join-Path $RepoRoot "build\icon.ico"

# Resolve version from Directory.Build.props when not explicitly provided
if ([string]::IsNullOrWhiteSpace($Version)) {
    $propsPath = Join-Path $RepoRoot "Directory.Build.props"
    [xml]$propsXml = Get-Content -Path $propsPath -Raw -Encoding UTF8
    $Version = $propsXml.Project.PropertyGroup.Version.Trim()
}
$Version = $Version.TrimStart('v')
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw "Unable to resolve application version."
}

$bundleModeLabel = if ($IncludeMihomo) { "Fletch + Mihomo" } else { "Fletch slim (Mihomo on-demand)" }
Write-Host "=== Building Dart Network Control v$Version [$bundleModeLabel] ===" -ForegroundColor Cyan

if ($IncludeMihomo) {
    $requiredCoreFiles = @(
        $MihomoExe,
        (Join-Path $BinDir "mihomo\geoip.dat"),
        (Join-Path $BinDir "mihomo\geosite.dat"),
        (Join-Path $BinDir "mihomo\country.mmdb")
    )
    $missingCoreFiles = @($requiredCoreFiles | Where-Object { -not (Test-Path $_) })

    if (-not $SkipFetchCore -and $missingCoreFiles.Count -gt 0) {
        Write-Host "[1/6] Fetching Mihomo core and GeoData..." -ForegroundColor Yellow
        & (Join-Path $PSScriptRoot "fetch-core.ps1")
    } elseif ($missingCoreFiles.Count -gt 0) {
        Write-Warning "Bundled Mihomo/GeoData missing ($($missingCoreFiles.Count) file(s)); continuing without pre-bundled Mihomo."
    }
}

# Ensure pre-compiled Fletch fast rule index (bin\fletch\fletch.fgd) is ready and up to date
if (Test-Path $FletchExe) {
    $srcGeoIp = Join-Path $BinDir "mihomo\geoip.dat"
    $srcGeoSite = Join-Path $BinDir "mihomo\geosite.dat"
    $hasLocalDats = (Test-Path $srcGeoIp) -and (Test-Path $srcGeoSite)
    $needBuildFgd = -not (Test-Path $FletchFgd)
    if (-not $needBuildFgd -and $hasLocalDats) {
        $fgdTime = (Get-Item $FletchFgd).LastWriteTimeUtc
        if (((Get-Item $srcGeoIp).LastWriteTimeUtc -gt $fgdTime.AddSeconds(2)) -or
            ((Get-Item $srcGeoSite).LastWriteTimeUtc -gt $fgdTime.AddSeconds(2))) {
            $needBuildFgd = $true
        }
    }

    if ($needBuildFgd) {
        if ($hasLocalDats) {
            Write-Host "[1/6] Pre-compiling fletch.fgd from local GeoData..." -ForegroundColor Yellow
            & (Join-Path $PSScriptRoot "build-fgd.ps1")
        } elseif (-not $SkipFetchCore) {
            Write-Host "[1/6] Downloading GeoData and pre-compiling fletch.fgd..." -ForegroundColor Yellow
            & (Join-Path $PSScriptRoot "build-fgd.ps1") -Download
        } else {
            Write-Warning "Pre-compiled bin\fletch\fletch.fgd is missing and -SkipFetchCore was specified."
        }
    }
} else {
    Write-Warning "Bundled Fletch core (bin\fletch\fletch.exe) not found."
}

if (-not $SkipTests) {
    Write-Host "[2/6] Running unit tests..." -ForegroundColor Yellow
    dotnet test (Join-Path $RepoRoot "tests\Dart.Tests\Dart.Tests.csproj") -c Release -p:Platform=x64
    if ($LASTEXITCODE -ne 0) { throw "Unit tests failed with exit code $LASTEXITCODE." }
}

$publishModeLabel = if ($useNativeAot) { "NativeAOT" } else { "CoreCLR" }
Write-Host "[3/6] Publishing self-contained WinUI 3 x64 app ($publishModeLabel)..." -ForegroundColor Yellow
if (Test-Path $PublishDir) { Remove-Item -Recurse -Force $PublishDir }
New-Item -ItemType Directory -Force -Path $PublishDir | Out-Null

$publishArgs = @(
    "publish", (Join-Path $RepoRoot "src\Dart.App\Dart.App.csproj"),
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:Platform=x64",
    "-p:Version=$Version",
    "-o", $PublishDir
)
if ($useNativeAot) {
    $publishArgs += "-p:EnableNativeAot=true"
}
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

# Strip debug symbol files from release publish directory to prevent ~100 MB PDB bloat in installers/ZIPs
Get-ChildItem -Path $PublishDir -Filter "*.pdb" -Recurse -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Host "[4/6] Creating portable archives (no-core & bundled)..." -ForegroundColor Yellow
if (Test-Path $ReleaseDir) { Remove-Item -Recurse -Force $ReleaseDir }
New-Item -ItemType Directory -Force -Path $ReleaseDir | Out-Null

# Use .NET ZipFile directly instead of Compress-Archive (avoids Microsoft.PowerShell.Archive's
# module-scoped Write-Progress IndexOutOfRangeException crash and is faster)
Add-Type -AssemblyName System.IO.Compression.FileSystem
function New-ZipArchive {
    param([string]$SourceDir, [string]$DestinationPath)
    if (Test-Path $DestinationPath) { Remove-Item -Force $DestinationPath }
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $SourceDir,
        $DestinationPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false
    )
}

# 4a. Clean portable archive without pre-bundled Mihomo core or GeoData
$portableNoCoreZip = Join-Path $ReleaseDir "Dart.Portable.$Version.win-x64-nocore.zip"
New-ZipArchive -SourceDir $PublishDir -DestinationPath $portableNoCoreZip

# 4b. Bundle bin/ (default: Fletch core + pre-compiled fletch.fgd only; pass -IncludeMihomo to also bundle Mihomo + .dat/.mmdb)
if (Test-Path $BinDir) {
    $destBin = Join-Path $PublishDir "bin"
    New-Item -ItemType Directory -Force -Path $destBin | Out-Null

    if ((Test-Path $FletchExe) -or (Test-Path $FletchFgd)) {
        $destFletch = Join-Path $destBin "fletch"
        New-Item -ItemType Directory -Force -Path $destFletch | Out-Null
        if (Test-Path $FletchExe) {
            Copy-Item -Path $FletchExe -Destination (Join-Path $destFletch "fletch.exe") -Force
        }
        if (Test-Path $FletchFgd) {
            Copy-Item -Path $FletchFgd -Destination (Join-Path $destFletch "fletch.fgd") -Force
        }
    }

    if ($IncludeMihomo) {
        $destMihomo = Join-Path $destBin "mihomo"
        New-Item -ItemType Directory -Force -Path $destMihomo | Out-Null

        $manifestSrc = Join-Path $BinDir "manifest.json"
        if (Test-Path $manifestSrc) {
            Copy-Item -Path $manifestSrc -Destination (Join-Path $destBin "manifest.json") -Force
        }

        $srcMihomoDir = Join-Path $BinDir "mihomo"
        if (Test-Path $srcMihomoDir) {
            foreach ($allowedName in @("mihomo.exe", "geoip.dat", "geosite.dat", "country.mmdb", "ASN.mmdb", "geodata-meta.json")) {
                $srcFile = Join-Path $srcMihomoDir $allowedName
                if (Test-Path $srcFile) {
                    Copy-Item -Path $srcFile -Destination (Join-Path $destMihomo $allowedName) -Force
                }
            }
        }
    }
}

# 4c. Full portable archive with bundled core
$portableZip = Join-Path $ReleaseDir "Dart.Portable.$Version.win-x64.zip"
New-ZipArchive -SourceDir $PublishDir -DestinationPath $portableZip

if (-not $PortableOnly) {
    Write-Host "[5/6] Building Velopack installer and delta packages..." -ForegroundColor Yellow

    $useLocalTool = $false
    $globalVpk = Get-Command "vpk" -ErrorAction SilentlyContinue
    if (Test-Path (Join-Path $RepoRoot "dotnet-tools.json")) {
        Push-Location $RepoRoot
        try {
            & dotnet tool restore | Out-Null
            if ($LASTEXITCODE -eq 0) {
                $useLocalTool = $true
            }
        } finally {
            Pop-Location
        }
    }
    if (-not $useLocalTool -and -not $globalVpk) {
        throw "Velopack CLI (vpk) not found. Run 'dotnet tool restore' or 'dotnet tool install -g vpk'."
    }

    function Invoke-Vpk {
        param([string[]]$VpkArgs)
        if ($useLocalTool) {
            Push-Location $RepoRoot
            try {
                & dotnet tool run vpk -- @VpkArgs
            } finally {
                Pop-Location
            }
        } else {
            & $globalVpk.Source @VpkArgs
        }
    }

    # Download previous Velopack release (if one exists) so vpk pack can compute delta patches
    $preExistingNupkgs = @()
    if (-not $SkipDeltaDownload -and -not [string]::IsNullOrWhiteSpace($PreviousReleaseRepo)) {
        Write-Host "  Checking previous Velopack release from $PreviousReleaseRepo for delta generation..." -ForegroundColor DarkGray
        $dlArgs = @("download", "github", "--repoUrl", $PreviousReleaseRepo, "--channel", "win", "--outputDir", $ReleaseDir)
        if (-not [string]::IsNullOrWhiteSpace($GitHubToken)) {
            $dlArgs += @("--token", $GitHubToken)
        }
        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        Invoke-Vpk -VpkArgs $dlArgs
        $dlCode = $LASTEXITCODE
        $ErrorActionPreference = $prevEap

        if ($dlCode -eq 0) {
            $preExistingNupkgs = @(Get-ChildItem -Path $ReleaseDir -Filter "*.nupkg" -File | Select-Object -ExpandProperty Name)
            Write-Host ("  Fetched prior release packages ({0} file(s)); delta patch will be generated." -f $preExistingNupkgs.Count) -ForegroundColor DarkGray
        } else {
            Write-Host "  No prior Velopack release found (expected for first Velopack release); building full package only." -ForegroundColor DarkGray
        }
    }

    $packArgs = @(
        "pack",
        "--packId", "Dart",
        "--packVersion", $Version,
        "--packDir", $PublishDir,
        "--packTitle", "Dart Network Control",
        "--packAuthors", "blakebill",
        "--mainExe", "Dart.exe",
        "--icon", $IconPath,
        "--channel", "win",
        "--runtime", "win-x64",
        "--shortcuts", "Desktop,StartMenuRoot",
        "--noPortable",
        "--outputDir", $ReleaseDir
    )
    Invoke-Vpk -VpkArgs $packArgs
    if ($LASTEXITCODE -ne 0) { throw "vpk pack failed with exit code $LASTEXITCODE." }

    # Remove downloaded prior-version .nupkg files so release/ only contains artifacts for $Version
    foreach ($oldPkg in $preExistingNupkgs) {
        if ($oldPkg -notlike "Dart-$Version-*.nupkg") {
            $oldPath = Join-Path $ReleaseDir $oldPkg
            if (Test-Path $oldPath) {
                Remove-Item -Force $oldPath
            }
        }
    }

    # Remove Velopack's duplicate portable zip and internal CLI upload state file
    foreach ($extraFile in @("Dart-win-Portable.zip", "assets.win.json")) {
        $extraPath = Join-Path $ReleaseDir $extraFile
        if (Test-Path $extraPath) {
            Remove-Item -Force $extraPath
        }
    }
}

Write-Host "[6/6] Generating SHA256SUMS.txt and SBOM..." -ForegroundColor Yellow
& (Join-Path $PSScriptRoot "release-metadata.ps1") -ReleaseDir $ReleaseDir -Version $Version -IncludeMihomo:$IncludeMihomo

Write-Host "`nRelease artifacts ready in ${ReleaseDir}:" -ForegroundColor Green
Get-ChildItem -Path $ReleaseDir -File | Sort-Object Name | ForEach-Object {
    $mb = [Math]::Round($_.Length / 1MB, 2)
    Write-Host ("  - {0} ({1} MB)" -f $_.Name, $mb)
}
