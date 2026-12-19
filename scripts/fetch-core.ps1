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

$components = @()

try {
    New-Item -ItemType Directory -Force -Path $FletchDir | Out-Null
    Write-Host "Resolving $FletchRepo release..."
    $fletchReleases = Invoke-GitHubJson "https://api.github.com/repos/$FletchRepo/releases?per_page=50"
    $reqFletch = if (-not [string]::IsNullOrWhiteSpace($FletchVersion)) { $FletchVersion.TrimStart('v') } else { "" }
    $selectedFletch = $fletchReleases | Where-Object {
        if ($_.draft -or $_.prerelease -or ($_.tag_name -notmatch '^v?\d+\.\d+\.\d+$')) { return $false }
        if ([string]::IsNullOrWhiteSpace($reqFletch)) { return $true }
        $ver = $_.tag_name.TrimStart('v')
        return ($ver -ieq $reqFletch) -or
               $ver.StartsWith("$reqFletch.", [StringComparison]::OrdinalIgnoreCase) -or
               $ver.StartsWith("$reqFletch-", [StringComparison]::OrdinalIgnoreCase)
    } | Select-Object -First 1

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

    $fletchTarget = Join-Path $FletchDir "fletch.exe"
    Copy-Item $fletchExeFile.FullName $fletchTarget -Force
    Assert-PeMachine -Path $fletchTarget -ExpectedMachine $expectedPeMachine -Label "Extracted fletch.exe ($fletchArch)"

    $fletchExecForGeo = $fletchTarget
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

        Write-Host "Resolving $FletchRulesRepo release for Fletch GeoData..."
        $rulesRel = Invoke-GitHubJson "https://api.github.com/repos/$FletchRulesRepo/releases/latest"
        $zstAsset = $rulesRel.assets | Where-Object { $_.name -eq "fletch.fgd.zst" } | Select-Object -First 1
        if (-not $zstAsset) {
            throw "Release $($rulesRel.tag_name) in $FletchRulesRepo is missing fletch.fgd.zst."
        }
        $zstSha = Get-AssetSha256 $zstAsset $rulesRel
        $zstPath = Join-Path $fletchStage "fletch.fgd.zst"
        Write-Host "Downloading fletch.fgd.zst ($($rulesRel.tag_name))..."
        Invoke-WebRequest -Uri $zstAsset.browser_download_url -OutFile $zstPath -Headers @{ "User-Agent" = "dart-build" }
        Assert-Sha256 $zstPath $zstSha
        $fgdOut = Join-Path $FletchDir "fletch.fgd"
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
        $manifestPath = Join-Path $BinDir "manifest.json"
        $updatedNames = @{}
        foreach ($c in $components) {
            $updatedNames[$c.name] = $true
        }

        $mergedComponents = @()
        foreach ($c in $components) {
            $mergedComponents += $c
        }

        if (Test-Path $manifestPath) {
            try {
                $existingManifest = Get-Content -Path $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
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
                $fileEntries += [ordered]@{
                    path = "fletch/$($_.Name)"
                    size = $_.Length
                    sha256 = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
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
