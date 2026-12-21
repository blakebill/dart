param(
    [string]$FletchVersion = $env:FLETCH_VERSION,
    [string]$FletchRepo = $(if ($env:FLETCH_REPO) { $env:FLETCH_REPO } else { "blakebill/fletch" }),
    [string]$FletchRulesRepo = $(if ($env:FLETCH_RULES_REPO) { $env:FLETCH_RULES_REPO } else { "blakebill/fletch-rules" }),
    [string]$Arch = $env:CORE_ARCH,
    [string]$GitHubToken = "",
    [switch]$AllowMissingFgd
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch { }

$hostIsArm64 = ($env:PROCESSOR_ARCHITECTURE -ieq "ARM64") -or ($env:PROCESSOR_ARCHITEW6432 -ieq "ARM64")
$hostArch = if ($hostIsArm64) { "arm64" } else { "x64" }
$rawArch = if (-not [string]::IsNullOrWhiteSpace($Arch)) { $Arch.Trim().ToLowerInvariant() } else { $hostArch }
switch ($rawArch) {
    { $_ -in @("x64", "amd64", "x86_64", "win-x64") } {
        $archNorm = "x64"
        $fletchArch = "amd64"
        $expectedPeMachine = [uint16]0x8664
    }
    { $_ -in @("arm64", "aarch64", "win-arm64") } {
        $archNorm = "arm64"
        $fletchArch = "arm64"
        $expectedPeMachine = [uint16]0xAA64
    }
    default {
        throw "Unsupported architecture '$Arch'. Supported values: x64 (amd64) or arm64 (aarch64)."
    }
}
$canExecTarget = ($archNorm -eq $hostArch) -or ($hostArch -eq "arm64")
$RepoRoot = Split-Path -Parent $PSScriptRoot
$BinDir = Join-Path $RepoRoot "bin"
$FletchDir = Join-Path $BinDir "fletch"
New-Item -ItemType Directory -Force -Path $BinDir | Out-Null

$effectiveToken = if (-not [string]::IsNullOrWhiteSpace($GitHubToken)) { $GitHubToken } else { $env:GITHUB_TOKEN }
$Headers = @{ "User-Agent" = "dart-build" }
if (-not [string]::IsNullOrWhiteSpace($effectiveToken)) { $Headers["Authorization"] = "Bearer $effectiveToken" }

function Get-Sha256FromSumsAsset($release, $assetName) {
    if (-not $release -or -not $release.assets) { return $null }
    $sumsAsset = $release.assets | Where-Object { $_.name -eq "SHA256SUMS.txt" -or $_.name -eq "SHA256SUMS" } | Select-Object -First 1
    if (-not $sumsAsset) { return $null }
    try {
        $resp = Invoke-WebRequest -Uri $sumsAsset.browser_download_url -UseBasicParsing -Headers @{ "User-Agent" = "dart-build" }
        foreach ($line in ([string]$resp.Content -split "`r?`n")) {
            $trimmed = $line.Trim()
            if ($trimmed -match '^([0-9a-fA-F]{64})\s+\*?(.+)$') {
                $name = $Matches[2].Trim()
                if ($name -eq $assetName -or (Split-Path -Leaf $name) -eq $assetName) {
                    return $Matches[1].ToLowerInvariant()
                }
            }
        }
    } catch { }
    return $null
}

function Get-AssetSha256($asset, $release = $null) {
    if ($asset.digest -and $asset.digest -match '^sha256:([0-9a-fA-F]{64})$') {
        return $Matches[1].ToLowerInvariant()
    }
    $fromSums = Get-Sha256FromSumsAsset $release $asset.name
    if (-not [string]::IsNullOrWhiteSpace($fromSums)) {
        return $fromSums
    }
    throw "Release asset $($asset.name) has no trusted SHA-256 digest."
}

function Assert-Sha256($path, $expected) {
    $actual = (Get-FileHash -Path $path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $expected.ToLowerInvariant()) {
        throw "SHA-256 mismatch for $(Split-Path -Leaf $path): expected $expected, got $actual"
    }
}

function Assert-PeMachine([string]$Path, [uint16]$ExpectedMachine, [string]$Label) {
    $fs = [System.IO.File]::OpenRead($Path)
    try {
        if ($fs.Length -lt 64) { throw "$Label is too small to be a valid PE executable." }
        $hdr = New-Object byte[] 64
        $read = $fs.Read($hdr, 0, 64)
        if ($read -lt 64 -or $hdr[0] -ne 0x4D -or $hdr[1] -ne 0x5A) {
            throw "$Label does not have a valid MZ executable header."
        }
        $peOff = [BitConverter]::ToInt32($hdr, 0x3C)
        if ($peOff -lt 64 -or $peOff -gt ($fs.Length - 6)) {
            throw "$Label has an invalid PE header offset ($peOff)."
        }
        [void]$fs.Seek($peOff, [System.IO.SeekOrigin]::Begin)
        $pe = New-Object byte[] 6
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

function Test-FgdHeaderHasAsn([string]$Path) {
    if (-not (Test-Path $Path)) { return $false }
    $fs = [System.IO.File]::OpenRead($Path)
    try {
        if ($fs.Length -lt 64) { return $false }
        $h = New-Object byte[] 64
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

function Get-ManifestComponent($manifest, [string]$Name) {
    if (-not $manifest -or -not $manifest.components) { return $null }
    return ($manifest.components | Where-Object { $_ -and $_.name -eq $Name } | Select-Object -First 1)
}

function Get-ManifestFileEntry($manifest, [string]$RelPath) {
    if (-not $manifest -or -not $manifest.files) { return $null }
    return ($manifest.files | Where-Object { $_ -and $_.path -eq $RelPath } | Select-Object -First 1)
}

function Invoke-GitHubJson([string]$Uri) {
    try {
        return Invoke-RestMethod -Uri $Uri -Headers $Headers
    } catch {
        $statusCode = $null
        if ($_.Exception.Response) {
            try { $statusCode = [int]$_.Exception.Response.StatusCode } catch { }
        }
        $isAuthScopeErr = ($statusCode -in @(401, 403, 404)) -or ($_.Exception.Message -match '\b(401|403|404)\b')
        if ($Headers.ContainsKey("Authorization") -and $isAuthScopeErr) {
            Write-Warning "Authenticated GitHub API call to $Uri returned HTTP $statusCode; retrying unauthenticated for public repository..."
            return Invoke-RestMethod -Uri $Uri -Headers @{ "User-Agent" = "dart-build" }
        }
        throw
    }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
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
            $latestRel = Invoke-GitHubJson "https://api.github.com/repos/$FletchRepo/releases/latest"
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
        $fletchReleases = Invoke-GitHubJson "https://api.github.com/repos/$FletchRepo/releases?per_page=50"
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

    $fletchSha = Get-AssetSha256 $fletchZipAsset $selectedFletch
    $fletchStage = Join-Path $stageDir "fletch"
    $fletchTarget = Join-Path $FletchDir "fletch.exe"
    $fletchExecForGeo = $fletchTarget
    $fletchVerLine = ""
    $fletchExeSha = ""
    $fletchCacheHit = $false

    if (Test-Path $fletchTarget) {
        $prevFletchComp = Get-ManifestComponent $existingManifest "fletch"
        $prevFletchFile = Get-ManifestFileEntry $existingManifest "fletch/fletch.exe"
        if ($prevFletchComp -and $prevFletchFile -and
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
                        Assert-PeMachine -Path $fletchTarget -ExpectedMachine $expectedPeMachine -Label "Cached fletch.exe ($fletchArch)"
                        if ($canExecTarget) {
                            $prevEap = $ErrorActionPreference
                            $ErrorActionPreference = "Continue"
                            $fletchVerOut = @(& $fletchTarget --version 2>&1)
                            $fletchVerCode = $LASTEXITCODE
                            $ErrorActionPreference = $prevEap
                            $fletchVerLine = [string]($fletchVerOut | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) } | Select-Object -First 1)
                            if ($fletchVerCode -eq 0 -and (-not [string]::IsNullOrWhiteSpace($fletchVerLine))) {
                                $fletchExeSha = $candExeSha
                                $fletchCacheHit = $true
                            }
                        } else {
                            $fletchVerLine = "Fletch v$fletchVer ($fletchArch cross-fetch; PE 0x$($expectedPeMachine.ToString('X4')) verified)"
                            $fletchExeSha = $candExeSha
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
        Assert-Sha256 $fletchZipPath $fletchSha

        [System.IO.Compression.ZipFile]::ExtractToDirectory($fletchZipPath, $fletchStage)
        $fletchExeFile = Get-ChildItem -Path $fletchStage -Filter "fletch*.exe" -Recurse | Select-Object -First 1
        if (-not $fletchExeFile) {
            throw "fletch.exe not found after extracting $fletchZipName"
        }

        Copy-Item $fletchExeFile.FullName $fletchTarget -Force
        Assert-PeMachine -Path $fletchTarget -ExpectedMachine $expectedPeMachine -Label "Extracted fletch.exe ($fletchArch)"

        if ($canExecTarget) {
            $prevEap = $ErrorActionPreference
            $ErrorActionPreference = "Continue"
            $fletchVerOut = @(& $fletchTarget --version 2>&1)
            $fletchVerCode = $LASTEXITCODE
            $ErrorActionPreference = $prevEap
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
        binaryPath = "fletch/fletch.exe"
    }

    # Fetch prebuilt unified 4-in-1 fletch.fgd.zst from blakebill/fletch-rules
    try {
        Write-Host "Resolving $FletchRulesRepo release for Fletch GeoData..."
        $rulesRel = Invoke-GitHubJson "https://api.github.com/repos/$FletchRulesRepo/releases/latest"
        $zstAsset = $rulesRel.assets | Where-Object { $_.name -eq "fletch.fgd.zst" } | Select-Object -First 1
        if (-not $zstAsset) {
            throw "Release $($rulesRel.tag_name) in $FletchRulesRepo is missing fletch.fgd.zst."
        }
        $zstSha = Get-AssetSha256 $zstAsset $rulesRel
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
                            $prevEap = $ErrorActionPreference
                            $ErrorActionPreference = "Continue"
                            $cachedInspectLines = @(& $fletchExecForGeo geodata inspect $fgdOut 2>&1)
                            $cachedInspectCode = $LASTEXITCODE
                            $ErrorActionPreference = $prevEap
                            $cachedInspectText = ($cachedInspectLines | ForEach-Object { [string]$_ }) -join "`n"
                            if ($cachedInspectCode -eq 0 -and ($cachedInspectText -match '"has_asn"\s*:\s*true')) {
                                $fgdFileSha = $candFgdSha
                                $fgdCacheHit = $true
                            }
                        } else {
                            if (Test-FgdHeaderHasAsn -Path $fgdOut) {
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
                $hostSha = Get-AssetSha256 $hostZipAsset $selectedFletch
                $hostStage = Join-Path $stageDir "host-fletch"
                New-Item -ItemType Directory -Force -Path $hostStage | Out-Null
                $hostZipPath = Join-Path $hostStage $hostZipName
                Write-Host "Downloading host helper $hostZipName for cross-arch GeoData unpack..."
                Invoke-WebRequest -Uri $hostZipAsset.browser_download_url -OutFile $hostZipPath -Headers @{ "User-Agent" = "dart-build" }
                Assert-Sha256 $hostZipPath $hostSha
                [System.IO.Compression.ZipFile]::ExtractToDirectory($hostZipPath, $hostStage)
                $hostExeFile = Get-ChildItem -Path $hostStage -Filter "fletch*.exe" -Recurse | Select-Object -First 1
                if (-not $hostExeFile) { throw "Host helper fletch.exe not found inside $hostZipName." }
                Assert-PeMachine -Path $hostExeFile.FullName -ExpectedMachine $hostPeMachine -Label "Host helper fletch.exe"
                $fletchExecForGeo = $hostExeFile.FullName
            }

            New-Item -ItemType Directory -Force -Path $fletchStage | Out-Null
            $zstPath = Join-Path $fletchStage "fletch.fgd.zst"
            Write-Host "Downloading fletch.fgd.zst ($($rulesRel.tag_name))..."
            Invoke-WebRequest -Uri $zstAsset.browser_download_url -OutFile $zstPath -Headers @{ "User-Agent" = "dart-build" }
            Assert-Sha256 $zstPath $zstSha
            $prevEap = $ErrorActionPreference
            $ErrorActionPreference = "Continue"
            $unpackLines = @(& $fletchExecForGeo geodata unpack $zstPath -o $fgdOut 2>&1)
            $unpackCode = $LASTEXITCODE
            $ErrorActionPreference = $prevEap
            if ($unpackLines) { Write-Host ($unpackLines -join "`n") }
            if ($unpackCode -ne 0) { throw "fletch geodata unpack failed (exit code $unpackCode)." }

            $prevEap = $ErrorActionPreference
            $ErrorActionPreference = "Continue"
            $inspectLines = @(& $fletchExecForGeo geodata inspect $fgdOut 2>&1)
            $inspectCode = $LASTEXITCODE
            $ErrorActionPreference = $prevEap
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
        $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
        $updatedNames = @{}
        foreach ($c in $components) {
            $updatedNames[$c.name] = $true
        }

        $mergedComponents = @()
        foreach ($c in $components) {
            $mergedComponents += $c
        }

        if ($existingManifest) {
            try {
                foreach ($oldComp in @($existingManifest.components)) {
                    if (-not $oldComp -or -not $oldComp.name -or $updatedNames.ContainsKey($oldComp.name)) {
                        continue
                    }
                    $isLegacyMihomo = ($oldComp.name -eq "mihomo") -or
                                      ($oldComp.name -like "meta-rules-dat*") -or
                                      ($oldComp.PSObject.Properties["binaryPath"] -and ([string]$oldComp.binaryPath).StartsWith("mihomo/", [StringComparison]::OrdinalIgnoreCase))
                    if ($isLegacyMihomo) {
                        continue
                    }
                    $relBin = if ($oldComp.PSObject.Properties["binaryPath"]) { [string]$oldComp.binaryPath } else { "" }
                    if (-not [string]::IsNullOrWhiteSpace($relBin)) {
                        $absBin = Join-Path $BinDir ($relBin -replace '/', '\')
                        if (-not (Test-Path $absBin)) { continue }
                    }
                    $mergedComponents += $oldComp
                }
            } catch {
                Write-Warning "Failed to merge existing manifest.json; regenerating fresh manifest."
            }
        }

        $fileEntries = @()
        if (Test-Path $FletchDir) {
            Get-ChildItem -Path $FletchDir -File | Sort-Object Name | ForEach-Object {
                $relPath = "fletch/$($_.Name)"
                $entrySha = if ($knownFileShas.ContainsKey($relPath) -and (-not [string]::IsNullOrWhiteSpace($knownFileShas[$relPath]))) {
                    $knownFileShas[$relPath]
                } else {
                    (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
                }
                $fileEntries += [ordered]@{
                    path = $relPath
                    size = $_.Length
                    sha256 = $entrySha
                }
            }
        }

        $manifestJson = (([ordered]@{
            schemaVersion = 1
            components = $mergedComponents
            files = $fileEntries
        } | ConvertTo-Json -Depth 6) -replace "`r`n", "`n") + "`n"
        [System.IO.File]::WriteAllText($manifestPath, $manifestJson, $utf8NoBom)
    }
} finally {
    if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir -ErrorAction SilentlyContinue }
}
