param(
    [string]$Version = "",
    [switch]$NativeAot,
    [switch]$CoreClr,
    [switch]$SkipTests,
    [switch]$SkipFetchCore,
    [switch]$BuildFletch,
    [string]$FletchSourceDir = "",
    [string]$FletchVersion = "",
    [string]$ExpectedFletchVersion = "",
    [switch]$NoBundleCore,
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
$FletchDir = Join-Path $BinDir "fletch"
$FletchExe = Join-Path $FletchDir "fletch.exe"
$FletchFgd = Join-Path $FletchDir "fletch.fgd"
$IconPath = Join-Path $RepoRoot "build\icon.ico"

function Resolve-LocalFletchSourceDir {
    param([string]$ExplicitDir)
    $candidates = @()
    if (-not [string]::IsNullOrWhiteSpace($ExplicitDir)) {
        $candidates += $ExplicitDir
    } elseif (-not [string]::IsNullOrWhiteSpace($env:FLETCH_SOURCE_DIR)) {
        $candidates += $env:FLETCH_SOURCE_DIR
    } else {
        $parentDir = Split-Path -Parent $RepoRoot
        $candidates += @(
            (Join-Path $parentDir "Kernel\fletch"),
            (Join-Path $parentDir "fletch"),
            (Join-Path $RepoRoot "fletch")
        )
    }

    foreach ($cand in $candidates) {
        if (-not [string]::IsNullOrWhiteSpace($cand) -and (Test-Path (Join-Path $cand "Cargo.toml"))) {
            return (Resolve-Path $cand).Path
        }
    }

    $checked = $candidates -join ", "
    throw "Unable to locate local Fletch Rust repository (checked: $checked). Pass -FletchSourceDir <path> or set FLETCH_SOURCE_DIR."
}

function Update-BinManifestFletchEntry {
    param(
        [string]$FletchVersionStr,
        [string]$FletchSha256,
        [string]$SourceLabel
    )
    $manifestPath = Join-Path $BinDir "manifest.json"
    $fletchComp = [ordered]@{
        type = "application"
        name = "fletch"
        version = $FletchVersionStr
        repository = "https://github.com/blakebill/fletch"
        asset = $SourceLabel
        assetSha256 = $FletchSha256
        binaryPath = "fletch/fletch.exe"
    }

    $mergedComponents = @($fletchComp)
    if (Test-Path $manifestPath) {
        try {
            $existing = Get-Content -Path $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($oldComp in @($existing.components)) {
                if (-not $oldComp -or -not $oldComp.name -or $oldComp.name -eq "fletch") { continue }
                $isLegacyMihomo = ($oldComp.name -eq "mihomo") -or
                                  ($oldComp.name -like "meta-rules-dat*") -or
                                  ($oldComp.PSObject.Properties["binaryPath"] -and ([string]$oldComp.binaryPath).StartsWith("mihomo/", [StringComparison]::OrdinalIgnoreCase))
                if ($isLegacyMihomo) { continue }
                $relBin = if ($oldComp.PSObject.Properties["binaryPath"]) { [string]$oldComp.binaryPath } else { "" }
                if (-not [string]::IsNullOrWhiteSpace($relBin)) {
                    $absBin = Join-Path $BinDir ($relBin -replace '/', '\')
                    if (-not (Test-Path $absBin)) { continue }
                }
                $mergedComponents += $oldComp
            }
        } catch { }
    }

    $fileEntries = @()
    if (Test-Path $FletchDir) {
        Get-ChildItem -Path $FletchDir -File | Sort-Object Name | ForEach-Object {
            $fileEntries += [ordered]@{
                path = "fletch/$($_.Name)"
                size = $_.Length
                sha256 = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            }
        }
    }

    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    $manifestJson = (([ordered]@{
        schemaVersion = 1
        components = $mergedComponents
        files = $fileEntries
    } | ConvertTo-Json -Depth 6) -replace "`r`n", "`n") + "`n"
    [System.IO.File]::WriteAllText($manifestPath, $manifestJson, $utf8NoBom)
}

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

$bundleModeLabel = if ($NoBundleCore) { "No bundled core (online on-demand)" } else { "Fletch bundled" }
Write-Host "=== Building Dart Network Control v$Version [$bundleModeLabel] ===" -ForegroundColor Cyan

# [1/6] Synchronize bundled Fletch core & GeoData (GitHub Release first; -BuildFletch overrides with local Cargo build; -SkipFetchCore reuses local bin/; -NoBundleCore skips bundling core)
$fletchSourceLabel = ""
$fletchVersionLine = ""
$fletchSha256 = ""

if ($NoBundleCore) {
    Write-Host "[1/6] Skipping bundled core synchronization (-NoBundleCore); Fletch core will be downloaded on-demand in Dart..." -ForegroundColor DarkGray
} else {
if ($BuildFletch) {
    $resolvedFletchSrc = Resolve-LocalFletchSourceDir -ExplicitDir $FletchSourceDir
    $cargoCmd = Get-Command "cargo" -ErrorAction SilentlyContinue
    if (-not $cargoCmd) {
        throw "Rust toolchain (cargo) not found on PATH; cannot run -BuildFletch."
    }

    Write-Host "[1/6] Building Fletch core from local source ($resolvedFletchSrc)..." -ForegroundColor Yellow
    Push-Location $resolvedFletchSrc
    try {
        & cargo build --release
        if ($LASTEXITCODE -ne 0) {
            throw "cargo build --release failed with exit code $LASTEXITCODE."
        }
        $localGitRev = ""
        $gitCmd = Get-Command "git" -ErrorAction SilentlyContinue
        if ($gitCmd) {
            $prevEap = $ErrorActionPreference
            $ErrorActionPreference = "Continue"
            $revLines = @(& git rev-parse --short HEAD 2>$null)
            $revCode = $LASTEXITCODE
            $ErrorActionPreference = $prevEap
            $revOut = [string]($revLines | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) } | Select-Object -First 1)
            if ($revCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($revOut)) {
                $localGitRev = $revOut.Trim()
            }
        }
    } finally {
        Pop-Location
    }

    $builtFletchExe = Join-Path $resolvedFletchSrc "target\release\fletch.exe"
    if (-not (Test-Path $builtFletchExe)) {
        throw "Expected compiled binary not found: $builtFletchExe"
    }

    New-Item -ItemType Directory -Force -Path $FletchDir | Out-Null
    Copy-Item -Path $builtFletchExe -Destination $FletchExe -Force
    $fletchSourceLabel = if ($localGitRev) { "Local Cargo Build ($resolvedFletchSrc @ $localGitRev)" } else { "Local Cargo Build ($resolvedFletchSrc)" }
} elseif (-not $SkipFetchCore) {
    $fetchParams = @{}
    if (-not [string]::IsNullOrWhiteSpace($FletchVersion)) { $fetchParams["FletchVersion"] = $FletchVersion }
    if (-not [string]::IsNullOrWhiteSpace($GitHubToken)) { $fetchParams["GitHubToken"] = $GitHubToken }

    Write-Host "[1/6] Fetching latest Fletch core and GeoData from GitHub Releases..." -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot "fetch-core.ps1") @fetchParams
    $fletchSourceLabel = if (-not [string]::IsNullOrWhiteSpace($FletchVersion)) {
        "GitHub Release (blakebill/fletch $FletchVersion)"
    } else {
        "GitHub Release (blakebill/fletch latest)"
    }
} else {
    Write-Host "[1/6] Reusing local cached Fletch core binary (-SkipFetchCore)..." -ForegroundColor DarkGray
    $fletchSourceLabel = "Local Cached (-SkipFetchCore)"
}

# Verify bundled Fletch binary, print exact version & SHA-256 fingerprint, and enforce optional version check
if (-not (Test-Path $FletchExe)) {
    throw "Bundled Fletch core not found: $FletchExe. Omit -SkipFetchCore to download latest GitHub Release, or pass -BuildFletch to compile locally."
}

$prevEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"
$fletchVerLines = @(& $FletchExe --version 2>&1)
$fletchVerCode = $LASTEXITCODE
$ErrorActionPreference = $prevEap
$fletchVerRaw = [string]($fletchVerLines | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) } | Select-Object -First 1)
if ($fletchVerCode -ne 0 -or [string]::IsNullOrWhiteSpace($fletchVerRaw)) {
    throw "Bundled fletch.exe failed self-check (--version exit code $fletchVerCode)."
}
$fletchVersionLine = ([string]$fletchVerRaw).Trim()
$parsedFletchVer = if ($fletchVersionLine -match 'Fletch\s+v?([0-9]+\.[0-9]+\.[0-9]+[^\s]*)') { $Matches[1] } else { $fletchVersionLine }
$fletchInfo = Get-Item $FletchExe
$fletchSha256 = (Get-FileHash -Path $FletchExe -Algorithm SHA256).Hash.ToLowerInvariant()
$fletchSizeMb = [Math]::Round($fletchInfo.Length / 1MB, 2)

$requiredFletchVer = if (-not [string]::IsNullOrWhiteSpace($ExpectedFletchVersion)) {
    $ExpectedFletchVersion.TrimStart('v')
} elseif (-not $BuildFletch -and -not [string]::IsNullOrWhiteSpace($FletchVersion)) {
    $FletchVersion.TrimStart('v')
} else {
    ""
}
if (-not [string]::IsNullOrWhiteSpace($requiredFletchVer)) {
    $verMatches = ($parsedFletchVer -ieq $requiredFletchVer) -or
                  $parsedFletchVer.StartsWith("$requiredFletchVer.", [StringComparison]::OrdinalIgnoreCase) -or
                  $parsedFletchVer.StartsWith("$requiredFletchVer-", [StringComparison]::OrdinalIgnoreCase)
    if (-not $verMatches) {
        throw "Bundled Fletch version mismatch: expected '$requiredFletchVer', got '$parsedFletchVer' ($fletchVersionLine)."
    }
}

Write-Host "[1/6] Bundled Fletch core verified:" -ForegroundColor Green
Write-Host ("  Version : {0}" -f $fletchVersionLine) -ForegroundColor Cyan
Write-Host ("  Source  : {0}" -f $fletchSourceLabel) -ForegroundColor DarkGray
Write-Host ("  Updated : {0} ({1} MB)" -f $fletchInfo.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"), $fletchSizeMb) -ForegroundColor DarkGray
Write-Host ("  SHA256  : {0}" -f $fletchSha256) -ForegroundColor DarkGray

# Ensure pre-compiled Fletch fast rule index (bin\fletch\fletch.fgd) is present, compatible with this fletch.exe, and preserves unified 4-in-1 ASN coverage
$needBuildFgd = -not (Test-Path $FletchFgd)
$fgdReason = if ($needBuildFgd) { "missing" } else { "" }
$fgdHasAsn = $false

if (-not $needBuildFgd) {
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    $inspectLines = @(& $FletchExe geodata inspect $FletchFgd 2>&1)
    $inspectCode = $LASTEXITCODE
    $ErrorActionPreference = $prevEap
    $inspectText = ($inspectLines | ForEach-Object { [string]$_ }) -join "`n"
    if ($inspectCode -ne 0) {
        $needBuildFgd = $true
        $fgdReason = "incompatible with current fletch.exe"
    } else {
        $fgdHasAsn = $inspectText -match '"has_asn"\s*:\s*true'
        if ((-not $fgdHasAsn) -and (-not $SkipFetchCore)) {
            $needBuildFgd = $true
            $fgdReason = "missing ASN table in fletch.fgd"
        }
    }
}

if ($needBuildFgd) {
    if (-not $SkipFetchCore) {
        Write-Host "[1/6] Downloading unified 4-in-1 fletch.fgd ($fgdReason)..." -ForegroundColor Yellow
        $fgdArgs = @{ Download = $true }
        if (-not [string]::IsNullOrWhiteSpace($GitHubToken)) { $fgdArgs["GitHubToken"] = $GitHubToken }
        & (Join-Path $PSScriptRoot "build-fgd.ps1") @fgdArgs
    } else {
        Write-Warning "Pre-compiled bin\fletch\fletch.fgd needs refresh ($fgdReason), but -SkipFetchCore was specified."
    }
}

if (-not (Test-Path $FletchFgd)) {
    throw "Bundled unified GeoData missing: $FletchFgd. Run scripts/build-fgd.ps1 -Download or omit -SkipFetchCore (or pass -NoBundleCore)."
}
$prevEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"
$finalInspectLines = @(& $FletchExe geodata inspect $FletchFgd 2>&1)
$finalInspectCode = $LASTEXITCODE
$ErrorActionPreference = $prevEap
$finalInspectText = ($finalInspectLines | ForEach-Object { [string]$_ }) -join "`n"
if ($finalInspectCode -ne 0 -or ($finalInspectText -notmatch '"has_asn"\s*:\s*true')) {
    throw "Bundled fletch.fgd failed integrity check (exit=$finalInspectCode, requires has_asn=true). Run scripts/build-fgd.ps1 -Download to refresh."
}

if ($BuildFletch) {
    $manifestVer = if ($localGitRev) { "$parsedFletchVer-local+$localGitRev" } else { "$parsedFletchVer-local" }
    Update-BinManifestFletchEntry -FletchVersionStr $manifestVer -FletchSha256 $fletchSha256 -SourceLabel "local-cargo-build"
}
}

if (-not $SkipTests) {
    Write-Host "[2/6] Running unit tests..." -ForegroundColor Yellow
    dotnet test --project (Join-Path $RepoRoot "tests\Dart.Tests\Dart.Tests.csproj") -c Release -p:Platform=x64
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

# 4a. Clean portable archive without pre-bundled Fletch core or GeoData
$portableNoCoreZip = Join-Path $ReleaseDir "Dart.Portable.$Version.win-x64-nocore.zip"
New-ZipArchive -SourceDir $PublishDir -DestinationPath $portableNoCoreZip

# 4b. Bundle bin/ (Fletch core + pre-compiled unified 4-in-1 fletch.fgd; pass -NoBundleCore to omit bundled core)
if ((-not $NoBundleCore) -and (Test-Path $BinDir)) {
    $destBin = Join-Path $PublishDir "bin"
    New-Item -ItemType Directory -Force -Path $destBin | Out-Null

    $manifestSrc = Join-Path $BinDir "manifest.json"
    if (Test-Path $manifestSrc) {
        $manifestDest = Join-Path $destBin "manifest.json"
        try {
            $parsedManifest = Get-Content -Path $manifestSrc -Raw -Encoding UTF8 | ConvertFrom-Json
            $filteredComponents = @()
            foreach ($comp in @($parsedManifest.components)) {
                if (-not $comp) { continue }
                $isMihomoComp = ($comp.name -eq "mihomo") -or
                                ($comp.name -like "meta-rules-dat*") -or
                                ($comp.PSObject.Properties["binaryPath"] -and ([string]$comp.binaryPath).StartsWith("mihomo/", [StringComparison]::OrdinalIgnoreCase))
                if (-not $isMihomoComp) {
                    $filteredComponents += $comp
                }
            }
            $filteredFiles = @()
            foreach ($fe in @($parsedManifest.files)) {
                if (-not $fe) { continue }
                if (-not ([string]$fe.path).StartsWith("mihomo/", [StringComparison]::OrdinalIgnoreCase)) {
                    $filteredFiles += $fe
                }
            }
            $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
            $filteredJson = (([ordered]@{
                schemaVersion = 1
                components = $filteredComponents
                files = $filteredFiles
            } | ConvertTo-Json -Depth 6) -replace "`r`n", "`n") + "`n"
            [System.IO.File]::WriteAllText($manifestDest, $filteredJson, $utf8NoBom)
        } catch {
            Copy-Item -Path $manifestSrc -Destination $manifestDest -Force
        }
    }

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
}

# 4c. Full portable archive (with bundled core unless -NoBundleCore was specified)
if (-not $NoBundleCore) {
    $portableZip = Join-Path $ReleaseDir "Dart.Portable.$Version.win-x64.zip"
    New-ZipArchive -SourceDir $PublishDir -DestinationPath $portableZip
}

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
& (Join-Path $PSScriptRoot "release-metadata.ps1") -ReleaseDir $ReleaseDir -Version $Version -NoBundleCore:$NoBundleCore

Write-Host "`nRelease artifacts ready in ${ReleaseDir}:" -ForegroundColor Green
if (-not $NoBundleCore) {
    Write-Host ("  Bundled Fletch : {0} [{1}] (sha256={2})" -f $fletchVersionLine, $fletchSourceLabel, $fletchSha256) -ForegroundColor Cyan
} else {
    Write-Host "  Bundled Core   : None (-NoBundleCore)" -ForegroundColor DarkGray
}
Get-ChildItem -Path $ReleaseDir -File | Sort-Object Name | ForEach-Object {
    $mb = [Math]::Round($_.Length / 1MB, 2)
    Write-Host ("  - {0} ({1} MB)" -f $_.Name, $mb)
}
