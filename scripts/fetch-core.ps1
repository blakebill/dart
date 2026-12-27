#Requires -Version 7.0
param(
    [string]$FletchVersion = $env:FLETCH_VERSION,
    [string]$FletchRepo = ($env:FLETCH_REPO ? $env:FLETCH_REPO : "blakebill/fletch"),
    [string]$FletchRulesRepo = ($env:FLETCH_RULES_REPO ? $env:FLETCH_RULES_REPO : "blakebill/fletch-rules"),
    [string]$Arch = $env:CORE_ARCH,
    [string]$GitHubToken = "",
    [ValidateSet("auto", "require", "skip")]
    [string]$AttestationPolicy = ($env:FLETCH_ATTESTATION_POLICY ? $env:FLETCH_ATTESTATION_POLICY : "auto"),
    [switch]$RequireAttestation,
    [switch]$AllowMissingFgd
)

$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false
$ProgressPreference = "SilentlyContinue"
. (Join-Path $PSScriptRoot "_common.ps1")

$effectiveAttestationPolicy = $AttestationPolicy.ToLowerInvariant()
if ($RequireAttestation) {
    if ($PSBoundParameters.ContainsKey("AttestationPolicy") -and $effectiveAttestationPolicy -eq "skip") {
        throw "Cannot combine -RequireAttestation with -AttestationPolicy skip."
    }
    $effectiveAttestationPolicy = "require"
}

$archInfo = Resolve-DartTargetArch -Arch $Arch
$hostArch = $archInfo.HostArch
$fletchArch = $archInfo.FletchArch
$expectedPeMachine = $archInfo.ExpectedPeMachine
$canExecTarget = $archInfo.CanExecTarget
$RepoRoot = Split-Path -Parent $PSScriptRoot
$BinDir = Join-Path $RepoRoot "bin"
$FletchDir = Join-Path $BinDir "fletch"
New-Item -ItemType Directory -Force -Path $BinDir | Out-Null

$effectiveToken = -not [string]::IsNullOrWhiteSpace($GitHubToken) ? $GitHubToken : $env:GITHUB_TOKEN
$Headers = @{ "User-Agent" = "dart-build" }
if (-not [string]::IsNullOrWhiteSpace($effectiveToken)) { $Headers["Authorization"] = "Bearer $effectiveToken" }

function Get-ManifestComponent($manifest, [string]$Name) {
    if (-not $manifest -or -not $manifest.components) { return $null }
    return ($manifest.components | Where-Object { $_ -and $_.name -eq $Name } | Select-Object -First 1)
}

function Get-ManifestFileEntry($manifest, [string]$RelPath) {
    if (-not $manifest -or -not $manifest.files) { return $null }
    return ($manifest.files | Where-Object { $_ -and $_.path -eq $RelPath } | Select-Object -First 1)
}

$stageDir = Join-Path $BinDir ".stage-$([Guid]::NewGuid().ToString('N').Substring(0,8))"
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

$manifestPath = Join-Path $BinDir "manifest.json"
$existingManifest = $null
if (Test-Path $manifestPath) {
    try {
        $existingManifest = Get-Content -Path $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    } catch {
        $existingManifest = $null
    }
}

$components = @()
$knownFileShas = @{}

try {
    New-Item -ItemType Directory -Force -Path $FletchDir | Out-Null
    Write-Host "Resolving $FletchRepo release..."
    $reqFletch = if (-not [string]::IsNullOrWhiteSpace($FletchVersion)) { $FletchVersion.TrimStart('v') } else { "" }
    $selectedFletch = $null
    if ([string]::IsNullOrWhiteSpace($reqFletch)) {
        try {
            $latestRel = Invoke-DartGitHubJson -Uri "https://api.github.com/repos/$FletchRepo/releases/latest" -Headers $Headers
            if ($latestRel -and (-not $latestRel.draft) -and (-not $latestRel.prerelease) -and ($latestRel.tag_name -match '^v?\d+\.\d+\.\d+$')) {
                $candVer = $latestRel.tag_name.TrimStart('v')
                $candZip = "fletch-windows-$fletchArch-v$candVer.zip"
                $candAsset = $latestRel.assets | Where-Object { $_.name -eq $candZip } | Select-Object -First 1
                if ($candAsset) {
                    $selectedFletch = $latestRel
                }
            }
        } catch {
            $selectedFletch = $null
        }
    }
    if (-not $selectedFletch) {
        $fletchReleases = Invoke-DartGitHubJson -Uri "https://api.github.com/repos/$FletchRepo/releases?per_page=50" -Headers $Headers
        $selectedFletch = $fletchReleases | Where-Object {
            if ($_.draft -or $_.prerelease -or ($_.tag_name -notmatch '^v?\d+\.\d+\.\d+$')) { return $false }
            if ([string]::IsNullOrWhiteSpace($reqFletch)) { return $true }
            $ver = $_.tag_name.TrimStart('v')
            return ($ver -ieq $reqFletch) -or
                   $ver.StartsWith("$reqFletch.", [StringComparison]::OrdinalIgnoreCase) -or
                   $ver.StartsWith("$reqFletch-", [StringComparison]::OrdinalIgnoreCase)
        } | Select-Object -First 1
    }

    if (-not $selectedFletch) {
        throw "No matching stable $FletchRepo release found (expected tag vX.Y.Z with asset fletch-windows-$fletchArch-vX.Y.Z.zip)."
    }

    $fletchVer = $selectedFletch.tag_name.TrimStart('v')
    $fletchZipName = "fletch-windows-$fletchArch-v$fletchVer.zip"
    $fletchZipAsset = $selectedFletch.assets | Where-Object { $_.name -eq $fletchZipName } | Select-Object -First 1
    if (-not $fletchZipAsset) {
        throw "Asset $fletchZipName not found in $FletchRepo release $($selectedFletch.tag_name)."
    }

    $fletchSha = Get-DartReleaseAssetSha256 -Asset $fletchZipAsset -Release $selectedFletch
    $fletchStage = Join-Path $stageDir "fletch"
    $fletchTarget = Join-Path $FletchDir "fletch.exe"
    $fletchExecForGeo = $fletchTarget
    $fletchVerLine = ""
    $fletchExeSha = ""
    $fletchCacheHit = $false
    $fletchAttestationVerified = $false

    if (Test-Path $fletchTarget) {
        $prevFletchComp = Get-ManifestComponent $existingManifest "fletch"
        $prevFletchFile = Get-ManifestFileEntry $existingManifest "fletch/fletch.exe"
        $prevAttestationVerified = ($null -ne $prevFletchComp) -and
            $prevFletchComp.PSObject.Properties["attestationVerified"] -and
            ([bool]$prevFletchComp.attestationVerified)
        $attestationCacheOk = ($effectiveAttestationPolicy -ne "require") -or $prevAttestationVerified
        if ($prevFletchComp -and $prevFletchFile -and $attestationCacheOk -and
            $prevFletchComp.PSObject.Properties["arch"] -and ($prevFletchComp.arch -eq $fletchArch) -and
            $prevFletchComp.PSObject.Properties["asset"] -and ($prevFletchComp.asset -eq $fletchZipName) -and
            $prevFletchComp.PSObject.Properties["assetSha256"] -and ($prevFletchComp.assetSha256 -ieq $fletchSha) -and
            $prevFletchFile.PSObject.Properties["sha256"] -and ([string]$prevFletchFile.sha256 -match '^[0-9a-fA-F]{64}$')) {
            $localFletchItem = Get-Item $fletchTarget
            $sizeOk = (-not $prevFletchFile.PSObject.Properties["size"]) -or ([int64]$prevFletchFile.size -eq $localFletchItem.Length)
            if ($sizeOk) {
                $candExeSha = (Get-FileHash -Path $fletchTarget -Algorithm SHA256).Hash.ToLowerInvariant()
                if ($candExeSha -ieq [string]$prevFletchFile.sha256) {
                    try {
                        Assert-DartPeMachine -Path $fletchTarget -ExpectedMachine $expectedPeMachine -Label "Cached fletch.exe ($fletchArch)"
                        if ($canExecTarget) {
                            $fletchVerOut = @(& $fletchTarget --version 2>&1)
                            $fletchVerCode = $LASTEXITCODE
                            $fletchVerLine = [string]($fletchVerOut | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) } | Select-Object -First 1)
                            if ($fletchVerCode -eq 0 -and (-not [string]::IsNullOrWhiteSpace($fletchVerLine))) {
                                $fletchExeSha = $candExeSha
                                $fletchAttestationVerified = $prevAttestationVerified
                                $fletchCacheHit = $true
                            }
                        } else {
                            $fletchVerLine = "Fletch v$fletchVer ($fletchArch cross-fetch; PE 0x$($expectedPeMachine.ToString('X4')) verified)"
                            $fletchExeSha = $candExeSha
                            $fletchAttestationVerified = $prevAttestationVerified
                            $fletchCacheHit = $true
                        }
                    } catch {
                        $fletchCacheHit = $false
                    }
                }
            }
        }
    }

    if ($fletchCacheHit) {
        Write-Host "Cached Fletch v$fletchVer ($fletchArch) matches remote SHA-256 ($fletchSha); skipping download ($fletchVerLine | sha256=$fletchExeSha)"
    } else {
        New-Item -ItemType Directory -Force -Path $fletchStage | Out-Null
        $fletchZipPath = Join-Path $fletchStage $fletchZipName

        Write-Host "Downloading $fletchZipName..."
        Invoke-WebRequest -Uri $fletchZipAsset.browser_download_url -OutFile $fletchZipPath -Headers @{ "User-Agent" = "dart-build" }
        Assert-DartFileSha256 -Path $fletchZipPath -Expected $fletchSha
        $fletchAttestationVerified = Test-DartGitHubAttestation -Path $fletchZipPath -Repo $FletchRepo -Policy $effectiveAttestationPolicy -GitHubToken $effectiveToken

        [System.IO.Compression.ZipFile]::ExtractToDirectory($fletchZipPath, $fletchStage)
        $fletchExeFile = Get-ChildItem -Path $fletchStage -Filter "fletch*.exe" -Recurse | Select-Object -First 1
        if (-not $fletchExeFile) {
            throw "fletch.exe not found after extracting $fletchZipName"
        }

        Copy-Item $fletchExeFile.FullName $fletchTarget -Force
        Assert-DartPeMachine -Path $fletchTarget -ExpectedMachine $expectedPeMachine -Label "Extracted fletch.exe ($fletchArch)"

        if ($canExecTarget) {
            $fletchVerOut = @(& $fletchTarget --version 2>&1)
            $fletchVerCode = $LASTEXITCODE
            $fletchVerLine = [string]($fletchVerOut | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) } | Select-Object -First 1)
            if ($fletchVerCode -ne 0 -or [string]::IsNullOrWhiteSpace($fletchVerLine)) {
                throw "Extracted fletch.exe failed self-check (--version exit code $fletchVerCode)."
            }
        } else {
            $fletchVerLine = "Fletch v$fletchVer ($fletchArch cross-fetch; PE 0x$($expectedPeMachine.ToString('X4')) verified)"
        }
        $fletchExeSha = (Get-FileHash -Path $fletchTarget -Algorithm SHA256).Hash.ToLowerInvariant()
        Write-Host "Bundled Fletch v$fletchVer ($fletchArch) in $FletchDir ($fletchVerLine | sha256=$fletchExeSha)"
    }
    $knownFileShas["fletch/fletch.exe"] = $fletchExeSha

    $components += [ordered]@{
        type = "application"
        name = "fletch"
        version = $fletchVer
        arch = $fletchArch
        repository = "https://github.com/$FletchRepo"
        asset = $fletchZipName
        assetSha256 = $fletchSha
        attestationVerified = $fletchAttestationVerified
        binaryPath = "fletch/fletch.exe"
    }

    # Fetch prebuilt unified 4-in-1 fletch.fgd.zst from blakebill/fletch-rules
    try {
        Write-Host "Resolving $FletchRulesRepo release for Fletch GeoData..."
        $rulesRel = Invoke-DartGitHubJson -Uri "https://api.github.com/repos/$FletchRulesRepo/releases/latest" -Headers $Headers
        $zstAsset = $rulesRel.assets | Where-Object { $_.name -eq "fletch.fgd.zst" } | Select-Object -First 1
        if (-not $zstAsset) {
            throw "Release $($rulesRel.tag_name) in $FletchRulesRepo is missing fletch.fgd.zst."
        }
        $zstSha = Get-DartReleaseAssetSha256 -Asset $zstAsset -Release $rulesRel
        $fgdOut = Join-Path $FletchDir "fletch.fgd"
        $fgdFileSha = ""
        $fgdCacheHit = $false

        if (Test-Path $fgdOut) {
            $prevFgdComp = Get-ManifestComponent $existingManifest "fletch-rules-fgd"
            $prevFgdFile = Get-ManifestFileEntry $existingManifest "fletch/fletch.fgd"
            if ($prevFgdComp -and $prevFgdFile -and
                $prevFgdComp.PSObject.Properties["assetSha256"] -and ($prevFgdComp.assetSha256 -ieq $zstSha) -and
                $prevFgdFile.PSObject.Properties["sha256"] -and ([string]$prevFgdFile.sha256 -match '^[0-9a-fA-F]{64}$')) {
                $localFgdItem = Get-Item $fgdOut
                $fgdSizeOk = (-not $prevFgdFile.PSObject.Properties["size"]) -or ([int64]$prevFgdFile.size -eq $localFgdItem.Length)
                if ($fgdSizeOk) {
                    $candFgdSha = (Get-FileHash -Path $fgdOut -Algorithm SHA256).Hash.ToLowerInvariant()
                    if ($candFgdSha -ieq [string]$prevFgdFile.sha256) {
                        if ($canExecTarget) {
                            $cachedInspectLines = @(& $fletchExecForGeo geodata inspect $fgdOut 2>&1)
                            $cachedInspectCode = $LASTEXITCODE
                            $cachedInspectText = ($cachedInspectLines | ForEach-Object { [string]$_ }) -join "`n"
                            if ($cachedInspectCode -eq 0 -and ($cachedInspectText -match '"has_asn"\s*:\s*true')) {
                                $fgdFileSha = $candFgdSha
                                $fgdCacheHit = $true
                            }
                        } else {
                            if (Test-DartFgdHeaderHasAsn -Path $fgdOut) {
                                $fgdFileSha = $candFgdSha
                                $fgdCacheHit = $true
                            }
                        }
                    }
                }
            }
        }

        if ($fgdCacheHit) {
            Write-Host "Cached fletch.fgd ($($rulesRel.tag_name)) matches remote SHA-256 ($zstSha); skipping download and unpack."
        } else {
            if (-not $canExecTarget) {
                $hostFletchArch = if ($hostArch -eq "arm64") { "arm64" } else { "amd64" }
                $hostPeMachine = if ($hostArch -eq "arm64") { [uint16]0xAA64 } else { [uint16]0x8664 }
                $hostZipName = "fletch-windows-$hostFletchArch-v$fletchVer.zip"
                $hostZipAsset = $selectedFletch.assets | Where-Object { $_.name -eq $hostZipName } | Select-Object -First 1
                if (-not $hostZipAsset) {
                    throw "Host helper asset $hostZipName not found in $FletchRepo release $($selectedFletch.tag_name) for cross-arch fletch.fgd unpack."
                }
                $hostSha = Get-DartReleaseAssetSha256 -Asset $hostZipAsset -Release $selectedFletch
                $hostStage = Join-Path $stageDir "host-fletch"
                New-Item -ItemType Directory -Force -Path $hostStage | Out-Null
                $hostZipPath = Join-Path $hostStage $hostZipName
                Write-Host "Downloading host helper $hostZipName for cross-arch GeoData unpack..."
                Invoke-WebRequest -Uri $hostZipAsset.browser_download_url -OutFile $hostZipPath -Headers @{ "User-Agent" = "dart-build" }
                Assert-DartFileSha256 -Path $hostZipPath -Expected $hostSha
                $null = Test-DartGitHubAttestation -Path $hostZipPath -Repo $FletchRepo -Policy $effectiveAttestationPolicy -GitHubToken $effectiveToken
                [System.IO.Compression.ZipFile]::ExtractToDirectory($hostZipPath, $hostStage)
                $hostExeFile = Get-ChildItem -Path $hostStage -Filter "fletch*.exe" -Recurse | Select-Object -First 1
                if (-not $hostExeFile) { throw "Host helper fletch.exe not found inside $hostZipName." }
                Assert-DartPeMachine -Path $hostExeFile.FullName -ExpectedMachine $hostPeMachine -Label "Host helper fletch.exe"
                $fletchExecForGeo = $hostExeFile.FullName
            }

            New-Item -ItemType Directory -Force -Path $fletchStage | Out-Null
            $zstPath = Join-Path $fletchStage "fletch.fgd.zst"
            Write-Host "Downloading fletch.fgd.zst ($($rulesRel.tag_name))..."
            Invoke-WebRequest -Uri $zstAsset.browser_download_url -OutFile $zstPath -Headers @{ "User-Agent" = "dart-build" }
            Assert-DartFileSha256 -Path $zstPath -Expected $zstSha
            $unpackLines = @(& $fletchExecForGeo geodata unpack $zstPath -o $fgdOut 2>&1)
            $unpackCode = $LASTEXITCODE
            if ($unpackLines) { Write-Host ($unpackLines -join "`n") }
            if ($unpackCode -ne 0) { throw "fletch geodata unpack failed (exit code $unpackCode)." }

            $inspectLines = @(& $fletchExecForGeo geodata inspect $fgdOut 2>&1)
            $inspectCode = $LASTEXITCODE
            $inspectText = ($inspectLines | ForEach-Object { [string]$_ }) -join "`n"
            if ($inspectCode -ne 0 -or ($inspectText -notmatch '"has_asn"\s*:\s*true')) {
                throw "Unpacked fletch.fgd failed geodata inspect verification (exit code $inspectCode, requires has_asn=true)."
            }
            $fgdFileSha = (Get-FileHash -Path $fgdOut -Algorithm SHA256).Hash.ToLowerInvariant()
        }
        $knownFileShas["fletch/fletch.fgd"] = $fgdFileSha

        $components += [ordered]@{
            type = "data"
            name = "fletch-rules-fgd"
            version = $rulesRel.tag_name.TrimStart('v')
            repository = "https://github.com/$FletchRulesRepo"
            asset = "fletch.fgd.zst"
            assetSha256 = $zstSha
            binaryPath = "fletch/fletch.fgd"
        }
    } catch {
        if ($AllowMissingFgd) {
            Write-Warning "Skipping prebuilt $FletchRulesRepo fetch ($($_.Exception.Message)); run build-fgd.ps1 to download or compile fletch.fgd."
        } else {
            throw "Failed to fetch and verify prebuilt unified fletch.fgd from ${FletchRulesRepo}: $($_.Exception.Message)"
        }
    }

    if ($components.Count -gt 0) {
        Update-DartBinManifest -BinDir $BinDir -NewComponents $components -KnownFileShas $knownFileShas -ExistingManifest $existingManifest
    }
} finally {
    if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir -ErrorAction SilentlyContinue }
}
