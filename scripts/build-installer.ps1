#Requires -Version 7.0
param(
    [string]$Version = "",
    [string]$Arch = "",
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
    [string]$GitHubToken = "",
    [string]$SignCertBase64 = "",
    [string]$SignCertPassword = "",
    [string]$SignTimestampUrl = "",
    [switch]$RequireSigning
)

$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false
$ProgressPreference = "SilentlyContinue"
$useNativeAot = -not $CoreClr

if ([string]::IsNullOrWhiteSpace($SignCertBase64) -and -not [string]::IsNullOrWhiteSpace($env:SIGN_CERT_BASE64)) {
    $SignCertBase64 = $env:SIGN_CERT_BASE64
}
if ([string]::IsNullOrWhiteSpace($SignCertPassword) -and -not [string]::IsNullOrWhiteSpace($env:SIGN_CERT_PASSWORD)) {
    $SignCertPassword = $env:SIGN_CERT_PASSWORD
}
if ([string]::IsNullOrWhiteSpace($SignTimestampUrl)) {
    $SignTimestampUrl = if (-not [string]::IsNullOrWhiteSpace($env:SIGN_TIMESTAMP_URL)) {
        $env:SIGN_TIMESTAMP_URL.Trim()
    } else {
        "http://timestamp.digicert.com"
    }
}

$hostIsArm64 = ($env:PROCESSOR_ARCHITECTURE -ieq "ARM64") -or ($env:PROCESSOR_ARCHITEW6432 -ieq "ARM64")
$hostArch = $hostIsArm64 ? "arm64" : "x64"
$rawArch = -not [string]::IsNullOrWhiteSpace($Arch) ? $Arch.Trim().ToLowerInvariant() : $hostArch
switch ($rawArch) {
    { $_ -in @("x64", "amd64", "x86_64", "win-x64") } {
        $archNorm = "x64"
        $fletchArch = "amd64"
        $rid = "win-x64"
        $msbuildPlatform = "x64"
        $rustTarget = "x86_64-pc-windows-msvc"
        $velopackChannel = "win-x64"
        $velopackNoCoreChannel = "win-x64-nocore"
        $expectedPeMachine = [uint16]0x8664
    }
    { $_ -in @("arm64", "aarch64", "win-arm64") } {
        $archNorm = "arm64"
        $fletchArch = "arm64"
        $rid = "win-arm64"
        $msbuildPlatform = "ARM64"
        $rustTarget = "aarch64-pc-windows-msvc"
        $velopackChannel = "win-arm64"
        $velopackNoCoreChannel = "win-arm64-nocore"
        $expectedPeMachine = [uint16]0xAA64
    }
    default {
        throw "Unsupported architecture '$Arch'. Supported values: x64 (amd64) or arm64 (aarch64)."
    }
}
$canExecTarget = ($archNorm -eq $hostArch) -or ($hostArch -eq "arm64")

$RepoRoot = Split-Path -Parent $PSScriptRoot
$PublishDir = Join-Path $RepoRoot "publish\Dart"
$ReleaseDir = Join-Path $RepoRoot "release"
$BinDir = Join-Path $RepoRoot "bin"
$FletchDir = Join-Path $BinDir "fletch"
$FletchExe = Join-Path $FletchDir "fletch.exe"
$FletchFgd = Join-Path $FletchDir "fletch.fgd"
$IconPath = Join-Path $RepoRoot "build\icon.ico"

function Assert-PeMachine {
    param([string]$Path, [uint16]$ExpectedMachine, [string]$Label)
    $fs = [System.IO.File]::OpenRead($Path)
    try {
        if ($fs.Length -lt 64) { throw "$Label is too small to be a valid PE executable." }
        $hdr = [byte[]]::new(64)
        $read = $fs.Read($hdr, 0, 64)
        if ($read -lt 64 -or $hdr[0] -ne 0x4D -or $hdr[1] -ne 0x5A) {
            throw "$Label does not have a valid MZ executable header."
        }
        $peOff = [BitConverter]::ToInt32($hdr, 0x3C)
        if ($peOff -lt 64 -or $peOff -gt ($fs.Length - 6)) {
            throw "$Label has an invalid PE header offset ($peOff)."
        }
        [void]$fs.Seek($peOff, [System.IO.SeekOrigin]::Begin)
        $pe = [byte[]]::new(6)
        $peRead = $fs.Read($pe, 0, 6)
        if ($peRead -lt 6 -or $pe[0] -ne 0x50 -or $pe[1] -ne 0x45 -or $pe[2] -ne 0 -or $pe[3] -ne 0) {
            throw "$Label does not have a valid PE signature."
        }
        $machine = [BitConverter]::ToUInt16($pe, 4)
        if ($machine -ne $ExpectedMachine) {
            throw ("{0} architecture mismatch: expected PE machine 0x{1:X4}, got 0x{2:X4}." -f $Label, $ExpectedMachine, $machine)
        }
    } finally {
        $fs.Dispose()
    }
}

function Test-FgdHeaderHasAsn {
    param([string]$Path)
    if (-not (Test-Path $Path)) { return $false }
    $fs = [System.IO.File]::OpenRead($Path)
    try {
        if ($fs.Length -lt 64) { return $false }
        $h = [byte[]]::new(64)
        if ($fs.Read($h, 0, 64) -lt 64) { return $false }
        if ($h[0] -ne 0x46 -or $h[1] -ne 0x47 -or $h[2] -ne 0x44) { return $false }
        if ($h[3] -lt 2) { return $false }
        $flags = [BitConverter]::ToUInt32($h, 4)
        $decl = [BitConverter]::ToUInt64($h, 32)
        $asnOff = [BitConverter]::ToUInt64($h, 52)
        $asnLen = [BitConverter]::ToUInt32($h, 60)
        if ($decl -ne [uint64]$fs.Length) { return $false }
        if (($flags -band [uint32]1) -eq 0) { return $false }
        return ($asnOff -ge 64) -and ($asnLen -ge 32) -and ($asnOff -le $decl) -and ($asnLen -le ($decl - $asnOff))
    } finally {
        $fs.Dispose()
    }
}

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
        [string]$FletchArchStr,
        [string]$FletchSha256,
        [string]$SourceLabel
    )
    $manifestPath = Join-Path $BinDir "manifest.json"
    $fletchComp = [ordered]@{
        type = "application"
        name = "fletch"
        version = $FletchVersionStr
        arch = $FletchArchStr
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
Write-Host "=== Building Dart Network Control v$Version ($rid) [$bundleModeLabel] ===" -ForegroundColor Cyan

# [1/6] Synchronize bundled Fletch core & GeoData (GitHub Release first; -BuildFletch overrides with local Cargo build; -SkipFetchCore reuses local bin/; -NoBundleCore skips bundling core)
$fletchSourceLabel = ""
$fletchVersionLine = ""
$fletchSha256 = ""
$fetchedViaScript = $false

if ($NoBundleCore) {
    Write-Host "[1/6] Skipping bundled core synchronization (-NoBundleCore); Fletch core will be downloaded on-demand in Dart..." -ForegroundColor DarkGray
} else {
if ($BuildFletch) {
    $resolvedFletchSrc = Resolve-LocalFletchSourceDir -ExplicitDir $FletchSourceDir
    $cargoCmd = Get-Command "cargo" -ErrorAction SilentlyContinue
    if (-not $cargoCmd) {
        throw "Rust toolchain (cargo) not found on PATH; cannot run -BuildFletch."
    }

    $cargoArgs = @("build", "--release")
    $useExplicitRustTarget = ($archNorm -ne $hostArch)
    if ($useExplicitRustTarget) {
        $cargoArgs += @("--target", $rustTarget)
    }

    Write-Host "[1/6] Building Fletch core ($fletchArch) from local source ($resolvedFletchSrc)..." -ForegroundColor Yellow
    Push-Location $resolvedFletchSrc
    try {
        & cargo @cargoArgs
        if ($LASTEXITCODE -ne 0) {
            throw "cargo $($cargoArgs -join ' ') failed with exit code $LASTEXITCODE."
        }
        $localGitRev = ""
        $gitCmd = Get-Command "git" -ErrorAction SilentlyContinue
        if ($gitCmd) {
            $revLines = @(& git rev-parse --short HEAD 2>$null)
            $revCode = $LASTEXITCODE
            $revOut = [string]($revLines | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) } | Select-Object -First 1)
            if ($revCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($revOut)) {
                $localGitRev = $revOut.Trim()
            }
        }
    } finally {
        Pop-Location
    }

    $builtFletchExe = if ($useExplicitRustTarget) {
        Join-Path $resolvedFletchSrc "target\$rustTarget\release\fletch.exe"
    } else {
        Join-Path $resolvedFletchSrc "target\release\fletch.exe"
    }
    if (-not (Test-Path $builtFletchExe)) {
        throw "Expected compiled binary not found: $builtFletchExe"
    }

    New-Item -ItemType Directory -Force -Path $FletchDir | Out-Null
    Copy-Item -Path $builtFletchExe -Destination $FletchExe -Force
    $fletchSourceLabel = if ($localGitRev) { "Local Cargo Build ($resolvedFletchSrc @ $localGitRev)" } else { "Local Cargo Build ($resolvedFletchSrc)" }
} elseif (-not $SkipFetchCore) {
    $fetchParams = @{ Arch = $fletchArch }
    if (-not [string]::IsNullOrWhiteSpace($FletchVersion)) { $fetchParams["FletchVersion"] = $FletchVersion }
    if (-not [string]::IsNullOrWhiteSpace($GitHubToken)) { $fetchParams["GitHubToken"] = $GitHubToken }

    Write-Host "[1/6] Fetching latest Fletch core ($fletchArch) and GeoData from GitHub Releases..." -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot "fetch-core.ps1") @fetchParams
    $fetchedViaScript = $true
    $fletchSourceLabel = if (-not [string]::IsNullOrWhiteSpace($FletchVersion)) {
        "GitHub Release (blakebill/fletch $FletchVersion, $fletchArch)"
    } else {
        "GitHub Release (blakebill/fletch latest, $fletchArch)"
    }
} else {
    Write-Host "[1/6] Reusing local cached Fletch core binary (-SkipFetchCore)..." -ForegroundColor DarkGray
    $fletchSourceLabel = "Local Cached (-SkipFetchCore)"
}

# Verify bundled Fletch binary architecture, print exact version & SHA-256 fingerprint, and enforce optional version check
if (-not (Test-Path $FletchExe)) {
    throw "Bundled Fletch core not found: $FletchExe. Omit -SkipFetchCore to download latest GitHub Release, or pass -BuildFletch to compile locally."
}
Assert-PeMachine -Path $FletchExe -ExpectedMachine $expectedPeMachine -Label "Bundled fletch.exe ($fletchArch)"

if ($canExecTarget) {
    $fletchVerLines = @(& $FletchExe --version 2>&1)
    $fletchVerCode = $LASTEXITCODE
    $fletchVerRaw = [string]($fletchVerLines | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) } | Select-Object -First 1)
    if ($fletchVerCode -ne 0 -or [string]::IsNullOrWhiteSpace($fletchVerRaw)) {
        throw "Bundled fletch.exe failed self-check (--version exit code $fletchVerCode)."
    }
    $fletchVersionLine = ([string]$fletchVerRaw).Trim()
    $parsedFletchVer = if ($fletchVersionLine -match 'Fletch\s+v?([0-9]+\.[0-9]+\.[0-9]+[^\s]*)') { $Matches[1] } else { $fletchVersionLine }
} else {
    $parsedFletchVer = ""
    $manifestPathCheck = Join-Path $BinDir "manifest.json"
    if (Test-Path $manifestPathCheck) {
        try {
            $mDoc = Get-Content -Path $manifestPathCheck -Raw -Encoding UTF8 | ConvertFrom-Json
            $fc = $mDoc.components | Where-Object { $_ -and $_.name -eq "fletch" } | Select-Object -First 1
            if ($fc -and -not [string]::IsNullOrWhiteSpace([string]$fc.version)) {
                $parsedFletchVer = ([string]$fc.version).TrimStart('v')
            }
        } catch { }
    }
    $verDisplay = if (-not [string]::IsNullOrWhiteSpace($parsedFletchVer)) { "v$parsedFletchVer" } else { "cross-build" }
    $fletchVersionLine = "Fletch $verDisplay ($fletchArch; PE 0x$($expectedPeMachine.ToString('X4')) verified)"
}
$fletchInfo = Get-Item $FletchExe
$fletchSha256 = ""
if ($fetchedViaScript) {
    $manifestPathSha = Join-Path $BinDir "manifest.json"
    if (Test-Path $manifestPathSha) {
        try {
            $mShaDoc = Get-Content -Path $manifestPathSha -Raw -Encoding UTF8 | ConvertFrom-Json
            $fShaEntry = $mShaDoc.files | Where-Object { $_ -and $_.path -eq "fletch/fletch.exe" } | Select-Object -First 1
            if ($fShaEntry -and ([int64]$fShaEntry.size -eq $fletchInfo.Length) -and ([string]$fShaEntry.sha256 -match '^[0-9a-fA-F]{64}$')) {
                $fletchSha256 = ([string]$fShaEntry.sha256).ToLowerInvariant()
            }
        } catch { }
    }
}
if ([string]::IsNullOrWhiteSpace($fletchSha256)) {
    $fletchSha256 = (Get-FileHash -Path $FletchExe -Algorithm SHA256).Hash.ToLowerInvariant()
}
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
$fgdVerified = $false

if ($fetchedViaScript -and (-not $needBuildFgd)) {
    # fetch-core.ps1 already verified fletch.fgd compatibility and has_asn=true against the bundled fletch binary
    $fgdHasAsn = $true
    $fgdVerified = $true
} elseif (-not $needBuildFgd) {
    if ($canExecTarget) {
        $inspectLines = @(& $FletchExe geodata inspect $FletchFgd 2>&1)
        $inspectCode = $LASTEXITCODE
        $inspectText = ($inspectLines | ForEach-Object { [string]$_ }) -join "`n"
        if ($inspectCode -ne 0) {
            $needBuildFgd = $true
            $fgdReason = "incompatible with current fletch.exe"
        } else {
            $fgdHasAsn = $inspectText -match '"has_asn"\s*:\s*true'
            if ($fgdHasAsn) {
                $fgdVerified = $true
            } elseif (-not $SkipFetchCore) {
                $needBuildFgd = $true
                $fgdReason = "missing ASN table in fletch.fgd"
            }
        }
    } else {
        $fgdHasAsn = Test-FgdHeaderHasAsn -Path $FletchFgd
        if ($fgdHasAsn) {
            $fgdVerified = $true
        } else {
            $needBuildFgd = $true
            $fgdReason = "invalid header or missing ASN table in fletch.fgd"
        }
    }
}

if ($needBuildFgd) {
    if (-not $SkipFetchCore) {
        if ($canExecTarget) {
            Write-Host "[1/6] Downloading unified 4-in-1 fletch.fgd ($fgdReason)..." -ForegroundColor Yellow
            $fgdArgs = @{ Download = $true }
            if (-not [string]::IsNullOrWhiteSpace($GitHubToken)) { $fgdArgs["GitHubToken"] = $GitHubToken }
            & (Join-Path $PSScriptRoot "build-fgd.ps1") @fgdArgs
        } else {
            throw "Pre-compiled bin\fletch\fletch.fgd needs refresh ($fgdReason), and cannot run target $fletchArch fletch.exe on $hostArch host. Run fetch-core.ps1 -Arch $fletchArch first."
        }
    } else {
        Write-Warning "Pre-compiled bin\fletch\fletch.fgd needs refresh ($fgdReason), but -SkipFetchCore was specified."
    }
}

if (-not (Test-Path $FletchFgd)) {
    throw "Bundled unified GeoData missing: $FletchFgd. Run scripts/build-fgd.ps1 -Download or omit -SkipFetchCore (or pass -NoBundleCore)."
}
if (-not $fgdVerified) {
    if ($canExecTarget) {
        $finalInspectLines = @(& $FletchExe geodata inspect $FletchFgd 2>&1)
        $finalInspectCode = $LASTEXITCODE
        $finalInspectText = ($finalInspectLines | ForEach-Object { [string]$_ }) -join "`n"
        if ($finalInspectCode -ne 0 -or ($finalInspectText -notmatch '"has_asn"\s*:\s*true')) {
            throw "Bundled fletch.fgd failed integrity check (exit=$finalInspectCode, requires has_asn=true). Run scripts/build-fgd.ps1 -Download to refresh."
        }
    } else {
        if (-not (Test-FgdHeaderHasAsn -Path $FletchFgd)) {
            throw "Bundled fletch.fgd failed binary header check (requires FGD v2+ with has_asn=true)."
        }
    }
}

if ($BuildFletch) {
    $manifestVerBase = if (-not [string]::IsNullOrWhiteSpace($parsedFletchVer)) { $parsedFletchVer } else { "0.0.0" }
    $manifestVer = if ($localGitRev) { "$manifestVerBase-local+$localGitRev" } else { "$manifestVerBase-local" }
    Update-BinManifestFletchEntry -FletchVersionStr $manifestVer -FletchArchStr $fletchArch -FletchSha256 $fletchSha256 -SourceLabel "local-cargo-build"
}
}

if (-not $SkipTests) {
    if ($canExecTarget) {
        Write-Host "[2/6] Running unit tests ($msbuildPlatform)..." -ForegroundColor Yellow
        dotnet test --project (Join-Path $RepoRoot "tests\Dart.Tests\Dart.Tests.csproj") -c Release
        if ($LASTEXITCODE -ne 0) { throw "Unit tests failed with exit code $LASTEXITCODE." }
    } else {
        Write-Warning "[2/6] Skipping unit tests during cross-architecture ($hostArch -> $archNorm) build; run tests on a native $archNorm host."
    }
}

$publishModeLabel = if ($useNativeAot) { "NativeAOT" } else { "CoreCLR" }
Write-Host "[3/6] Publishing self-contained WinUI 3 $archNorm app ($publishModeLabel)..." -ForegroundColor Yellow
if (Test-Path $PublishDir) { Remove-Item -Recurse -Force $PublishDir }
New-Item -ItemType Directory -Force -Path $PublishDir | Out-Null

$publishArgs = @(
    "publish", (Join-Path $RepoRoot "src\Dart.App\Dart.App.csproj"),
    "-c", "Release",
    "-r", $rid,
    "--self-contained", "true",
    "-p:Platform=$msbuildPlatform",
    "-p:Version=$Version",
    "-o", $PublishDir
)
if ($useNativeAot) {
    $publishArgs += "-p:EnableNativeAot=true"
}
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

# Publish thin standalone CLI & MCP binary (dartctl.exe) alongside Dart.exe
$cliPublishDir = Join-Path $PublishDir ".dartctl-stage"
if (Test-Path $cliPublishDir) { Remove-Item -Recurse -Force $cliPublishDir }
$cliPublishArgs = @(
    "publish", (Join-Path $RepoRoot "src\Dart.Cli\Dart.Cli.csproj"),
    "-c", "Release",
    "-r", $rid,
    "--self-contained", "true",
    "-p:Platform=$msbuildPlatform",
    "-p:Version=$Version",
    "-o", $cliPublishDir
)
if ($useNativeAot) {
    $cliPublishArgs += "-p:EnableNativeAot=true"
} else {
    $cliPublishArgs += "-p:PublishSingleFile=true"
}
& dotnet @cliPublishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish Dart.Cli failed with exit code $LASTEXITCODE." }
$stagedCliExe = Join-Path $cliPublishDir "dartctl.exe"
if (-not (Test-Path $stagedCliExe)) { throw "Published dartctl.exe missing at $stagedCliExe." }
Copy-Item -Path $stagedCliExe -Destination (Join-Path $PublishDir "dartctl.exe") -Force
Remove-Item -Recurse -Force $cliPublishDir -ErrorAction SilentlyContinue

# Strip debug symbol files from release publish directory to prevent ~100 MB PDB bloat in installers/ZIPs
Get-ChildItem -Path $PublishDir -Filter "*.pdb" -Recurse -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Host "[4/6] Creating portable archives ($rid, no-core & bundled)..." -ForegroundColor Yellow
if (Test-Path $ReleaseDir) { Remove-Item -Recurse -Force $ReleaseDir }
New-Item -ItemType Directory -Force -Path $ReleaseDir | Out-Null

# Resolve Velopack CLI early and prefetch previous releases in parallel with portable ZIP compression
$useLocalTool = $false
$globalVpk = $null
$deltaJob = $null
$deltaResults = @{}
$deltaStageDir = Join-Path $ReleaseDir ".delta-stage"
$channelsToPack = if ($NoBundleCore) { @($velopackNoCoreChannel) } else { @($velopackNoCoreChannel, $velopackChannel) }
if (-not $PortableOnly) {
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
    if (-not $SkipDeltaDownload -and -not [string]::IsNullOrWhiteSpace($PreviousReleaseRepo)) {
        New-Item -ItemType Directory -Force -Path $deltaStageDir | Out-Null
        Write-Host ("  Prefetching previous Velopack releases from {0} (channels={1}) in parallel..." -f $PreviousReleaseRepo, ($channelsToPack -join ", ")) -ForegroundColor DarkGray
        $vpkSource = $globalVpk ? $globalVpk.Source : ""
        $deltaJob = Start-ThreadJob -ScriptBlock {
            param([bool]$UseLocal, [string]$VpkExe, [string]$RootDir, [string]$RepoUrl, [string]$Token, [string]$StageRoot, [string[]]$Channels)
            $ErrorActionPreference = "Continue"
            $PSNativeCommandUseErrorActionPreference = $false
            $results = @()
            foreach ($ch in $Channels) {
                $chDir = Join-Path $StageRoot $ch
                New-Item -ItemType Directory -Force -Path $chDir | Out-Null
                $dlArgs = @("download", "github", "--repoUrl", $RepoUrl, "--channel", $ch, "--outputDir", $chDir)
                if (-not [string]::IsNullOrWhiteSpace($Token)) {
                    $dlArgs += @("--token", $Token)
                }
                if ($UseLocal) {
                    Push-Location $RootDir
                    try {
                        $out = @(& dotnet tool run vpk -- @dlArgs 2>&1)
                        $code = $LASTEXITCODE
                    } finally {
                        Pop-Location
                    }
                } else {
                    $out = @(& $VpkExe @dlArgs 2>&1)
                    $code = $LASTEXITCODE
                }
                $results += [pscustomobject]@{ Channel = $ch; ExitCode = $code; Output = $out; StageDir = $chDir }
            }
            return $results
        } -ArgumentList @($useLocalTool, $vpkSource, $RepoRoot, $PreviousReleaseRepo, $GitHubToken, $deltaStageDir, $channelsToPack)
    }
}

# Use .NET ZipFile directly instead of Compress-Archive (avoids Microsoft.PowerShell.Archive's
# module-scoped Write-Progress IndexOutOfRangeException crash and is faster)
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

function Add-DirectoryToZipArchive {
    param([string]$ZipPath, [string]$BaseDir, [string]$SubDir)
    if (-not (Test-Path $SubDir)) { return }
    $zip = [System.IO.Compression.ZipFile]::Open($ZipPath, [System.IO.Compression.ZipArchiveMode]::Update)
    try {
        foreach ($file in (Get-ChildItem -Path $SubDir -Recurse -File | Sort-Object FullName)) {
            $entryName = [System.IO.Path]::GetRelativePath($BaseDir, $file.FullName) -replace '\\', '/'
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zip,
                $file.FullName,
                $entryName,
                [System.IO.Compression.CompressionLevel]::Optimal
            )
        }
    } finally {
        $zip.Dispose()
    }
}

function Resolve-SignToolPath {
    $cmd = Get-Command "signtool.exe" -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $kitRoot = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
    if (-not (Test-Path $kitRoot)) { return $null }
    $archOrder = if ($hostArch -eq "arm64") { @("arm64", "x64", "x86") } else { @("x64", "x86", "arm64") }
    $verDirs = Get-ChildItem -Path $kitRoot -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending
    foreach ($vd in $verDirs) {
        foreach ($a in $archOrder) {
            $cand = Join-Path $vd.FullName "$a\signtool.exe"
            if (Test-Path $cand) { return $cand }
        }
    }
    return $null
}

$signingEnabled = -not [string]::IsNullOrWhiteSpace($SignCertBase64)
$signToolPath = $null
$tempSignPfx = $null
if ($signingEnabled) {
    $signToolPath = Resolve-SignToolPath
    if (-not $signToolPath) {
        throw "SIGN_CERT_BASE64 was provided, but signtool.exe could not be found in PATH or Windows 10/11 SDK."
    }
    $tempSignPfx = Join-Path ([System.IO.Path]::GetTempPath()) ("dart-sign-" + [Guid]::NewGuid().ToString("N") + ".pfx")
    [System.IO.File]::WriteAllBytes($tempSignPfx, [Convert]::FromBase64String($SignCertBase64.Trim()))
    Write-Host "  Authenticode signing enabled via $signToolPath (RFC 3161 timestamp: $SignTimestampUrl)" -ForegroundColor Cyan
} elseif ($RequireSigning) {
    throw "Code signing is required (-RequireSigning), but SIGN_CERT_BASE64 is not configured."
} else {
    Write-Warning "Authenticode signing skipped (SIGN_CERT_BASE64 secret not set). Set SIGN_CERT_BASE64 and SIGN_CERT_PASSWORD for signed releases."
}

function Invoke-AuthenticodeSign {
    param([string]$TargetPath, [string]$Label)
    if (-not $signingEnabled -or -not (Test-Path $TargetPath)) { return $false }
    Write-Host "  Signing $Label ($TargetPath)..." -ForegroundColor DarkCyan
    $signArgs = @("sign", "/fd", "SHA256", "/tr", $SignTimestampUrl, "/td", "SHA256", "/f", $tempSignPfx)
    if (-not [string]::IsNullOrEmpty($SignCertPassword)) {
        $signArgs += @("/p", $SignCertPassword)
    }
    $signArgs += $TargetPath
    & $signToolPath @signArgs
    if ($LASTEXITCODE -ne 0) {
        throw "signtool sign failed for $Label ($TargetPath) with exit code $LASTEXITCODE."
    }
    & $signToolPath verify /pa /q $TargetPath
    if ($LASTEXITCODE -ne 0) {
        throw "signtool verify failed for $Label ($TargetPath) with exit code $LASTEXITCODE."
    }
    return $true
}

try {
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

    function Complete-DeltaPrefetch {
        if (-not $deltaJob) { return }
        $rawResults = @(Receive-Job -Job $deltaJob -Wait -AutoRemoveJob)
        $script:deltaJob = $null
        foreach ($r in $rawResults) {
            if ($r -and -not [string]::IsNullOrWhiteSpace($r.Channel)) {
                $deltaResults[$r.Channel] = $r
            }
        }
    }

    function Invoke-VelopackChannelPack {
        param([string]$Channel, [string]$Label)
        Complete-DeltaPrefetch
        Write-Host "[5/6] Building Velopack $Label installer & delta packages (channel=$Channel, runtime=$rid)..." -ForegroundColor Yellow

        $vpkOutDir = Join-Path $ReleaseDir ".vpk-$Channel"
        if (Test-Path $vpkOutDir) { Remove-Item -Recurse -Force $vpkOutDir }
        New-Item -ItemType Directory -Force -Path $vpkOutDir | Out-Null

        try {
            $preExistingNupkgs = @()
            if ($deltaResults.ContainsKey($Channel)) {
                $dlResult = $deltaResults[$Channel]
                if ($dlResult.Output) {
                    $dlResult.Output | ForEach-Object { Write-Host $_ }
                }
                if ($dlResult.ExitCode -eq 0 -and (Test-Path $dlResult.StageDir)) {
                    $preExistingNupkgs = @(Get-ChildItem -Path $dlResult.StageDir -Filter "*.nupkg" -File | Select-Object -ExpandProperty Name)
                    foreach ($stagedItem in (Get-ChildItem -Path $dlResult.StageDir -File)) {
                        Move-Item -Path $stagedItem.FullName -Destination (Join-Path $vpkOutDir $stagedItem.Name) -Force
                    }
                    Write-Host ("  Fetched prior '{0}' release packages ({1} file(s)); delta patch will be generated." -f $Channel, $preExistingNupkgs.Count) -ForegroundColor DarkGray
                } else {
                    Write-Host ("  No prior Velopack release found for channel '{0}'; building full package only." -f $Channel) -ForegroundColor DarkGray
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
                "--channel", $Channel,
                "--runtime", $rid,
                "--shortcuts", "Desktop,StartMenuRoot",
                "--noPortable",
                "--outputDir", $vpkOutDir
            )
            Invoke-Vpk -VpkArgs $packArgs
            if ($LASTEXITCODE -ne 0) { throw "vpk pack ($Channel) failed with exit code $LASTEXITCODE." }

            foreach ($oldPkg in $preExistingNupkgs) {
                if ($oldPkg -notlike "Dart-$Version-*.nupkg") {
                    $oldPath = Join-Path $vpkOutDir $oldPkg
                    if (Test-Path $oldPath) { Remove-Item -Force $oldPath }
                }
            }

            foreach ($extraFile in @("Dart-$Channel-Portable.zip", "assets.$Channel.json")) {
                $extraPath = Join-Path $vpkOutDir $extraFile
                if (Test-Path $extraPath) { Remove-Item -Force $extraPath }
            }

            foreach ($outFile in (Get-ChildItem -Path $vpkOutDir -File)) {
                Move-Item -Path $outFile.FullName -Destination (Join-Path $ReleaseDir $outFile.Name) -Force
            }
        } finally {
            if (Test-Path $vpkOutDir) { Remove-Item -Recurse -Force $vpkOutDir -ErrorAction SilentlyContinue }
        }
    }

    # 4a. Sign main executable and dartctl CLI before creating clean no-core portable archive & no-core Velopack installer
    $publishedDartExe = Join-Path $PublishDir "Dart.exe"
    [void](Invoke-AuthenticodeSign -TargetPath $publishedDartExe -Label "Dart.exe")
    $publishedCliExe = Join-Path $PublishDir "dartctl.exe"
    [void](Invoke-AuthenticodeSign -TargetPath $publishedCliExe -Label "dartctl.exe")
    $portableNoCoreZip = Join-Path $ReleaseDir "Dart.Portable.$Version.$rid-nocore.zip"
    New-ZipArchive -SourceDir $PublishDir -DestinationPath $portableNoCoreZip
    if (-not $PortableOnly) {
        Invoke-VelopackChannelPack -Channel $velopackNoCoreChannel -Label "no-core"
    }

    # 4b. Bundle bin/ (Fletch core + pre-compiled unified 4-in-1 fletch.fgd; pass -NoBundleCore to omit bundled core)
    if ((-not $NoBundleCore) -and (Test-Path $BinDir)) {
        $destBin = Join-Path $PublishDir "bin"
        New-Item -ItemType Directory -Force -Path $destBin | Out-Null

        $bundledFletchDest = $null
        if ((Test-Path $FletchExe) -or (Test-Path $FletchFgd)) {
            $destFletch = Join-Path $destBin "fletch"
            New-Item -ItemType Directory -Force -Path $destFletch | Out-Null
            if (Test-Path $FletchExe) {
                $bundledFletchDest = Join-Path $destFletch "fletch.exe"
                Copy-Item -Path $FletchExe -Destination $bundledFletchDest -Force
                if (Invoke-AuthenticodeSign -TargetPath $bundledFletchDest -Label "bundled fletch.exe") {
                    $fletchSha256 = (Get-FileHash -Path $bundledFletchDest -Algorithm SHA256).Hash.ToLowerInvariant()
                }
            }
            if (Test-Path $FletchFgd) {
                Copy-Item -Path $FletchFgd -Destination (Join-Path $destFletch "fletch.fgd") -Force
            }
        }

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
                        if ($signingEnabled -and $comp.name -eq "fletch" -and -not [string]::IsNullOrWhiteSpace($fletchSha256)) {
                            $comp.assetSha256 = $fletchSha256
                        }
                        $filteredComponents += $comp
                    }
                }
                $filteredFiles = @()
                foreach ($fe in @($parsedManifest.files)) {
                    if (-not $fe) { continue }
                    if (-not ([string]$fe.path).StartsWith("mihomo/", [StringComparison]::OrdinalIgnoreCase)) {
                        if ($signingEnabled -and ([string]$fe.path) -ieq "fletch/fletch.exe" -and $bundledFletchDest -and (Test-Path $bundledFletchDest)) {
                            $fe.size = (Get-Item -Path $bundledFletchDest).Length
                            $fe.sha256 = $fletchSha256
                        }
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
    }

    # 4c. Full portable archive & bundled Velopack installer
    if (-not $NoBundleCore) {
        $portableZip = Join-Path $ReleaseDir "Dart.Portable.$Version.$rid.zip"
        Copy-Item -Path $portableNoCoreZip -Destination $portableZip -Force
        Add-DirectoryToZipArchive -ZipPath $portableZip -BaseDir $PublishDir -SubDir (Join-Path $PublishDir "bin")
        if (-not $PortableOnly) {
            Invoke-VelopackChannelPack -Channel $velopackChannel -Label "bundled"
        }
    }

    # Sign generated Velopack Setup.exe installers before SHA256SUMS.txt generation
    if ((-not $PortableOnly) -and $signingEnabled) {
        foreach ($setupExe in (Get-ChildItem -Path $ReleaseDir -Filter "*Setup.exe" -File -ErrorAction SilentlyContinue)) {
            [void](Invoke-AuthenticodeSign -TargetPath $setupExe.FullName -Label $setupExe.Name)
        }
    }
} finally {
    if ($tempSignPfx -and (Test-Path $tempSignPfx)) {
        Remove-Item -Force $tempSignPfx -ErrorAction SilentlyContinue
    }
    if ($deltaJob) {
        Stop-Job -Job $deltaJob -ErrorAction SilentlyContinue
        Remove-Job -Job $deltaJob -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path $deltaStageDir) {
        Remove-Item -Recurse -Force $deltaStageDir -ErrorAction SilentlyContinue
    }
    Get-ChildItem -Path $ReleaseDir -Directory -Filter ".vpk-*" -ErrorAction SilentlyContinue |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "[6/6] Generating SHA256SUMS.txt and SBOM..." -ForegroundColor Yellow
& (Join-Path $PSScriptRoot "release-metadata.ps1") -ReleaseDir $ReleaseDir -Version $Version -Arch $archNorm -NoBundleCore:$NoBundleCore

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
